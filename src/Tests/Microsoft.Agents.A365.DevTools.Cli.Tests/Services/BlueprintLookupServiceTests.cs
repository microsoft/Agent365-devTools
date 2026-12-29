// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;
using System.Text.Json;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Services;

public class BlueprintLookupServiceTests
{
    private readonly ILogger<BlueprintLookupService> _logger;
    private readonly GraphApiService _graphApiService;
    private readonly BlueprintLookupService _service;
    private const string TestTenantId = "12345678-1234-1234-1234-123456789012";
    private const string TestObjectId = "87654321-4321-4321-4321-210987654321";
    private const string TestAppId = "11111111-1111-1111-1111-111111111111";
    private const string TestDisplayName = "Test Blueprint";

    public BlueprintLookupServiceTests()
    {
        _logger = Substitute.For<ILogger<BlueprintLookupService>>();
        _graphApiService = Substitute.For<GraphApiService>();
        _service = new BlueprintLookupService(_logger, _graphApiService);
    }

    [Fact]
    public async Task GetApplicationByObjectIdAsync_WhenBlueprintExists_ReturnsFoundWithDetails()
    {
        // Arrange
        var jsonResponse = $@"{{
            ""id"": ""{TestObjectId}"",
            ""appId"": ""{TestAppId}"",
            ""displayName"": ""{TestDisplayName}""
        }}";
        var jsonDoc = JsonDocument.Parse(jsonResponse);

        _graphApiService.GraphGetAsync(
            TestTenantId,
            $"/beta/applications/{TestObjectId}",
            Arg.Any<CancellationToken>(),
            null)
            .Returns(jsonDoc);

        // Act
        var result = await _service.GetApplicationByObjectIdAsync(TestTenantId, TestObjectId);

        // Assert
        result.Should().NotBeNull();
        result.Found.Should().BeTrue();
        result.ObjectId.Should().Be(TestObjectId);
        result.AppId.Should().Be(TestAppId);
        result.DisplayName.Should().Be(TestDisplayName);
        result.LookupMethod.Should().Be("objectId");
        result.RequiresPersistence.Should().BeFalse(); // objectId lookup doesn't require persistence
    }

    [Fact]
    public async Task GetApplicationByObjectIdAsync_WhenBlueprintNotFound_ReturnsNotFound()
    {
        // Arrange
        _graphApiService.GraphGetAsync(
            TestTenantId,
            $"/beta/applications/{TestObjectId}",
            Arg.Any<CancellationToken>())
            .Returns((JsonDocument?)null);

        // Act
        var result = await _service.GetApplicationByObjectIdAsync(TestTenantId, TestObjectId);

        // Assert
        result.Should().NotBeNull();
        result.Found.Should().BeFalse();
        result.LookupMethod.Should().Be("objectId");
    }

    [Fact]
    public async Task GetApplicationByDisplayNameAsync_WhenBlueprintExists_ReturnsFoundWithRequiresPersistence()
    {
        // Arrange
        var jsonResponse = $@"{{
            ""value"": [
                {{
                    ""id"": ""{TestObjectId}"",
                    ""appId"": ""{TestAppId}"",
                    ""displayName"": ""{TestDisplayName}""
                }}
            ]
        }}";
        var jsonDoc = JsonDocument.Parse(jsonResponse);

        _graphApiService.GraphGetWithResponseAsync(
            TestTenantId,
            Arg.Is<string>(s => s.Contains("/beta/applications/microsoft.graph.agentIdentityBlueprint?$filter=")),
            false,
            Arg.Is<IEnumerable<string>?>(scopes => scopes != null && scopes.Contains("AgentIdentityBlueprint.ReadWrite.All")),
            Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.GraphResponse { IsSuccess = true, StatusCode = 200, Json = jsonDoc });

        // Act
        var result = await _service.GetApplicationByDisplayNameAsync(TestTenantId, TestDisplayName);

        // Assert
        result.Should().NotBeNull();
        result.Found.Should().BeTrue();
        result.ObjectId.Should().Be(TestObjectId);
        result.AppId.Should().Be(TestAppId);
        result.DisplayName.Should().Be(TestDisplayName);
        result.LookupMethod.Should().Be("displayName");
        result.RequiresPersistence.Should().BeTrue(); // displayName lookup requires persistence for migration
    }

    [Fact]
    public async Task GetApplicationByDisplayNameAsync_WhenNoBlueprintsFound_ReturnsNotFound()
    {
        // Arrange
        var jsonResponse = @"{""value"": []}";
        var jsonDoc = JsonDocument.Parse(jsonResponse);

        _graphApiService.GraphGetWithResponseAsync(
            TestTenantId,
            Arg.Is<string>(s => s.Contains("/beta/applications/microsoft.graph.agentIdentityBlueprint?$filter=")),
            false,
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.GraphResponse { IsSuccess = true, StatusCode = 200, Json = jsonDoc });

        // Act
        var result = await _service.GetApplicationByDisplayNameAsync(TestTenantId, TestDisplayName);

        // Assert
        result.Should().NotBeNull();
        result.Found.Should().BeFalse();
        result.LookupMethod.Should().Be("displayName");
        result.RequiresPersistence.Should().BeFalse();
    }

    [Fact]
    public async Task GetApplicationByDisplayNameAsync_EscapesSingleQuotes()
    {
        // Arrange
        var displayNameWithQuotes = "Test'Blueprint'Name";
        var jsonResponse = @"{""value"": []}";
        var jsonDoc = JsonDocument.Parse(jsonResponse);

        _graphApiService.GraphGetWithResponseAsync(
            TestTenantId,
            Arg.Is<string>(s => s.Contains("Test%27%27Blueprint%27%27Name")), // URL encoded double single quotes
            false,
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.GraphResponse { IsSuccess = true, StatusCode = 200, Json = jsonDoc });

        // Act
        await _service.GetApplicationByDisplayNameAsync(TestTenantId, displayNameWithQuotes);

        // Assert
        await _graphApiService.Received(1).GraphGetWithResponseAsync(
            TestTenantId,
            Arg.Is<string>(s => s.Contains("Test%27%27Blueprint%27%27Name")),
            false,
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetApplicationByDisplayNameAsync_QueriesBlueprintTypeCastWithoutAudienceFilter()
    {
        var jsonDoc = JsonDocument.Parse(@"{""value"": [{""id"": """ + TestObjectId + @""", ""appId"": """ + TestAppId + @""", ""displayName"": """ + TestDisplayName + @""", ""signInAudience"": ""AzureADMyOrg""}]}");
        string? capturedPath = null;
        _graphApiService.GraphGetWithResponseAsync(
            TestTenantId,
            Arg.Do<string>(s => capturedPath = s),
            false,
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.GraphResponse { IsSuccess = true, StatusCode = 200, Json = jsonDoc });

        var result = await _service.GetApplicationByDisplayNameAsync(TestTenantId, TestDisplayName);

        capturedPath.Should().StartWith("/beta/applications/microsoft.graph.agentIdentityBlueprint?$filter=",
            because: "the lookup must only match agent identity blueprints, not other apps sharing the display name");
        Uri.UnescapeDataString(capturedPath!).Should().NotContain("signInAudience",
            because: "an existing single- or multi-tenant blueprint must be reused regardless of the requested audience");
        result.Found.Should().BeTrue();
        result.SignInAudience.Should().Be("AzureADMyOrg",
            because: "the existing audience is surfaced so setup can warn about a mismatch");
    }

    [Fact]
    public async Task GetServicePrincipalByAppIdAsync_WhenSPExists_ReturnsFoundWithDetails()
    {
        // Arrange
        var spObjectId = "22222222-2222-2222-2222-222222222222";

        // LookupServicePrincipalByAppIdAsync handles ConsistencyLevel header internally
        _graphApiService.LookupServicePrincipalByAppIdAsync(
            TestTenantId,
            TestAppId,
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(spObjectId);

        // Act
        var result = await _service.GetServicePrincipalByAppIdAsync(TestTenantId, TestAppId);

        // Assert
        result.Should().NotBeNull();
        result.Found.Should().BeTrue();
        result.ObjectId.Should().Be(spObjectId);
        result.AppId.Should().Be(TestAppId);
        result.LookupMethod.Should().Be("appId");
    }

    [Fact]
    public async Task GetServicePrincipalByObjectIdAsync_WhenSPExists_ReturnsFoundWithDetails()
    {
        // Arrange
        var spObjectId = "33333333-3333-3333-3333-333333333333";
        var jsonResponse = $@"{{
            ""id"": ""{spObjectId}"",
            ""appId"": ""{TestAppId}"",
            ""displayName"": ""Test SP""
        }}";
        var jsonDoc = JsonDocument.Parse(jsonResponse);

        _graphApiService.GraphGetAsync(
            TestTenantId,
            $"/v1.0/servicePrincipals/{spObjectId}",
            Arg.Any<CancellationToken>(),
            null)
            .Returns(jsonDoc);

        // Act
        var result = await _service.GetServicePrincipalByObjectIdAsync(TestTenantId, spObjectId);

        // Assert
        result.Should().NotBeNull();
        result.Found.Should().BeTrue();
        result.ObjectId.Should().Be(spObjectId);
        result.AppId.Should().Be(TestAppId);
        result.LookupMethod.Should().Be("objectId");
    }

    [Fact]
    public async Task GetApplicationByObjectIdAsync_OnException_ReturnsNotFoundWithError()
    {
        // Arrange
        _graphApiService.GraphGetAsync(
            TestTenantId,
            $"/beta/applications/{TestObjectId}",
            Arg.Any<CancellationToken>())
            .Returns(Task.FromException<JsonDocument?>(new Exception("Graph API error")));

        // Act
        var result = await _service.GetApplicationByObjectIdAsync(TestTenantId, TestObjectId);

        // Assert
        result.Should().NotBeNull();
        result.Found.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Graph API error");
    }

    [Fact]
    public async Task GetApplicationByDisplayNameAsync_WhenMultipleBlueprintsFoundWithoutPreferredId_ReturnsInconclusiveError()
    {
        // Arrange - Simulate multiple results (shouldn't happen with proper naming, but test resilience)
        var objectId1 = "44444444-4444-4444-4444-444444444444";
        var objectId2 = "55555555-5555-5555-5555-555555555555";
        var jsonResponse = $@"{{
            ""value"": [
                {{
                    ""id"": ""{objectId1}"",
                    ""appId"": ""{TestAppId}"",
                    ""displayName"": ""{TestDisplayName}""
                }},
                {{
                    ""id"": ""{objectId2}"",
                    ""appId"": ""66666666-6666-6666-6666-666666666666"",
                    ""displayName"": ""{TestDisplayName}""
                }}
            ]
        }}";
        var jsonDoc = JsonDocument.Parse(jsonResponse);

        _graphApiService.GraphGetWithResponseAsync(
            TestTenantId,
            Arg.Is<string>(s => s.Contains("/beta/applications/microsoft.graph.agentIdentityBlueprint?$filter=")),
            false,
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.GraphResponse { IsSuccess = true, StatusCode = 200, Json = jsonDoc });

        // Act
        var result = await _service.GetApplicationByDisplayNameAsync(TestTenantId, TestDisplayName);

        // Assert
        result.Found.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Multiple blueprints",
            because: "setup must not select an arbitrary application when display names are ambiguous");
    }

    [Fact]
    public async Task GetApplicationByDisplayNameAsync_WhenMultipleBlueprintsFound_PrefersCachedObjectId()
    {
        // Arrange
        var objectId1 = "44444444-4444-4444-4444-444444444444";
        var objectId2 = "55555555-5555-5555-5555-555555555555";
        var jsonDoc = JsonDocument.Parse($$"""
            {
              "value": [
                { "id": "{{objectId1}}", "appId": "{{TestAppId}}", "displayName": "{{TestDisplayName}}" },
                { "id": "{{objectId2}}", "appId": "66666666-6666-6666-6666-666666666666", "displayName": "{{TestDisplayName}}" }
              ]
            }
            """);

        _graphApiService.GraphGetWithResponseAsync(
            TestTenantId,
            Arg.Any<string>(),
            false,
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.GraphResponse { IsSuccess = true, StatusCode = 200, Json = jsonDoc });

        // Act
        var result = await _service.GetApplicationByDisplayNameAsync(
            TestTenantId,
            TestDisplayName,
            preferredObjectId: objectId2);

        // Assert
        result.ObjectId.Should().Be(objectId2,
            because: "a cached blueprint object ID must win when duplicate display names exist");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(TestObjectId, false)]
    [InlineData("44444444-4444-4444-4444-444444444444", true)]
    public async Task GetApplicationByDisplayNameAsync_WithSingleMatch_WarnsOnlyWhenStoredIdDiffers(
        string? preferredObjectId, bool expectsWarning)
    {
        using var doc = JsonDocument.Parse($$"""
            {"value":[{"id":"{{TestObjectId}}","appId":"{{TestAppId}}","displayName":"{{TestDisplayName}}"}]}
            """);
        _graphApiService.GraphGetWithResponseAsync(
            TestTenantId, Arg.Any<string>(), false, Arg.Any<IEnumerable<string>?>(), Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.GraphResponse { IsSuccess = true, StatusCode = 200, Json = doc });

        var result = await _service.GetApplicationByDisplayNameAsync(
            TestTenantId, TestDisplayName, preferredObjectId: preferredObjectId);

        result.Found.Should().BeTrue(
            because: "display-name-first recovery must continue with a sole valid match even when stored state is stale");
        result.ObjectId.Should().Be(TestObjectId,
            because: "the sole display-name match remains the selected blueprint");
        result.RequiresPersistence.Should().BeTrue(
            because: "setup must persist the selected blueprint identifiers during stale-state recovery");
        result.ErrorMessage.Should().BeNullOrEmpty();

        var warnings = _logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log) &&
                call.GetArguments()[0] is LogLevel.Warning)
            .Select(call => call.GetArguments()[2]?.ToString())
            .ToList();
        warnings.Should().HaveCount(expectsWarning ? 1 : 0,
            because: "only a stored-ID mismatch requires a warning before continuing with a valid single result");
        if (expectsWarning)
        {
            warnings[0].Should().Contain(preferredObjectId!)
                .And.Contain(TestObjectId)
                .And.Contain("Continuing")
                .And.Contain("update the stored blueprint identifiers",
                    because: "the warning must disclose both identities and the impending state change");
        }
    }

    [Fact]
    public async Task GetApplicationByDisplayNameAsync_WithMultipleUnmatchedResults_DoesNotRecover()
    {
        using var doc = JsonDocument.Parse($$"""
            {"value":[
              {"id":"{{TestObjectId}}","appId":"{{TestAppId}}","displayName":"{{TestDisplayName}}"},
              {"id":"55555555-5555-5555-5555-555555555555","appId":"{{TestAppId}}","displayName":"{{TestDisplayName}}"}]}
            """);
        _graphApiService.GraphGetWithResponseAsync(
            TestTenantId, Arg.Any<string>(), false, Arg.Any<IEnumerable<string>?>(), Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.GraphResponse { IsSuccess = true, StatusCode = 200, Json = doc });

        var result = await _service.GetApplicationByDisplayNameAsync(
            TestTenantId, TestDisplayName, preferredObjectId: "44444444-4444-4444-4444-444444444444");

        result.Found.Should().BeFalse(
            because: "warning-and-continue recovery applies only to a sole valid result, never ambiguous applications");
        result.ErrorMessage.Should().Contain("none matched",
            because: "unmatched ambiguous results must remain an explicit discovery failure");
        result.RequiresPersistence.Should().BeFalse();
    }

    [Fact]
    public async Task GetApplicationByDisplayNameAsync_WhenGraphRequestFails_ReturnsInconclusiveError()
    {
        // Arrange
        _graphApiService.GraphGetWithResponseAsync(
            TestTenantId,
            Arg.Any<string>(),
            false,
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.GraphResponse
            {
                IsSuccess = false,
                StatusCode = 403,
                ReasonPhrase = "Forbidden",
                Body = """{"error":{"code":"Authorization_RequestDenied"}}"""
            });

        // Act
        var result = await _service.GetApplicationByDisplayNameAsync(TestTenantId, TestDisplayName);

        // Assert
        result.Found.Should().BeFalse();
        result.ErrorMessage.Should().Contain("HTTP 403 Forbidden",
            because: "authorization failures must remain distinguishable from a successful empty lookup");
    }

    [Fact]
    public async Task GetApplicationByObjectIdAsync_WithNonGuidId_ReturnsNotFoundWithoutCallingGraph()
    {
        var result = await _service.GetApplicationByObjectIdAsync(TestTenantId, "../other-app");

        result.Found.Should().BeFalse(
            because: "objectId must be validated as a GUID before Graph URL construction");
        result.ErrorMessage.Should().Contain("GUID");
        await _graphApiService.DidNotReceiveWithAnyArgs().GraphGetAsync(default!, default!, default);
    }

    [Fact]
    public async Task GetApplicationByDisplayNameAsync_WhenMultipleBlueprintsFound_ErrorListsConflictingIds()
    {
        const string oid1 = "44444444-4444-4444-4444-444444444444";
        const string oid2 = "55555555-5555-5555-5555-555555555555";
        const string appId2 = "66666666-6666-6666-6666-666666666666";
        using var doc = JsonDocument.Parse($$"""
            {
              "value": [
                { "id": "{{oid1}}", "appId": "{{TestAppId}}", "displayName": "{{TestDisplayName}}" },
                { "id": "{{oid2}}", "appId": "{{appId2}}", "displayName": "{{TestDisplayName}}" }
              ]
            }
            """);

        _graphApiService.GraphGetWithResponseAsync(
                TestTenantId, Arg.Any<string>(), false, Arg.Any<IEnumerable<string>?>(), Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.GraphResponse { IsSuccess = true, StatusCode = 200, Json = doc });

        var result = await _service.GetApplicationByDisplayNameAsync(TestTenantId, TestDisplayName);

        result.Found.Should().BeFalse();
        result.ErrorMessage.Should().Contain(TestAppId)
            .And.Contain(appId2,
                because: "ambiguous blueprint errors must list the conflicting IDs");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"id":null}""")]
    [InlineData("""{"id":42}""")]
    [InlineData("""{"id":{}}""")]
    public async Task GetApplicationByDisplayNameAsync_WhenAnotherRowIsMalformed_PreservesPreferredBlueprint(
        string malformedRow)
    {
        using var doc = JsonDocument.Parse($$"""
            {"value":[{{malformedRow}},
              {"id":"{{TestObjectId}}","appId":"{{TestAppId}}","displayName":"{{TestDisplayName}}"}]}
            """);
        _graphApiService.GraphGetWithResponseAsync(
            TestTenantId, Arg.Any<string>(), false, Arg.Any<IEnumerable<string>?>(), Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.GraphResponse { IsSuccess = true, StatusCode = 200, Json = doc });

        var result = await _service.GetApplicationByDisplayNameAsync(
            TestTenantId, TestDisplayName, preferredObjectId: TestObjectId);

        result.Found.Should().BeTrue(
            because: "a malformed unrelated row must not prevent selecting the stored blueprint");
        result.ObjectId.Should().Be(TestObjectId,
            because: "discovery must preserve the blueprint identified by generated state");
        result.AppId.Should().Be(TestAppId);
        result.ErrorMessage.Should().BeNullOrEmpty();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"value":null}""")]
    [InlineData("""{"value":{}}""")]
    [InlineData("""{"value":[null]}""")]
    [InlineData("""{"value":[{}]}""")]
    [InlineData("""{"value":[{"id":null,"appId":"app","displayName":"name"}]}""")]
    [InlineData("""{"value":[{"id":"id","appId":null,"displayName":"name"}]}""")]
    [InlineData("""{"value":[{"id":"id","appId":"app","displayName":42}]}""")]
    [InlineData("""{"value":[{"id":" ","appId":"app","displayName":"name"}]}""")]
    [InlineData("""{"value":[{"id":"id","appId":"","displayName":"name"}]}""")]
    public async Task GetApplicationByDisplayNameAsync_WhenResponseIsMalformed_ReturnsInconclusiveError(
        string responseBody)
    {
        using var doc = JsonDocument.Parse(responseBody);
        _graphApiService.GraphGetWithResponseAsync(
            TestTenantId, Arg.Any<string>(), false, Arg.Any<IEnumerable<string>?>(), Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.GraphResponse { IsSuccess = true, StatusCode = 200, Json = doc });

        var result = await _service.GetApplicationByDisplayNameAsync(TestTenantId, TestDisplayName);

        result.Found.Should().BeFalse(
            because: "malformed discovery data cannot establish an existing blueprint");
        result.ErrorMessage.Should().NotBeNullOrWhiteSpace(
            because: "an inconclusive lookup must not be treated as absence and create a duplicate blueprint");
        result.RequiresPersistence.Should().BeFalse();
    }

    [Fact]
    public async Task GetApplicationByDisplayNameAsync_WhenCanceled_PropagatesCancellation()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        _graphApiService.GraphGetWithResponseAsync(
            TestTenantId,
            Arg.Any<string>(),
            false,
            Arg.Any<IEnumerable<string>?>(),
            cts.Token)
            .Returns<Task<GraphApiService.GraphResponse>>(_ => throw new OperationCanceledException(cts.Token));

        // Act
        var act = () => _service.GetApplicationByDisplayNameAsync(
            TestTenantId,
            TestDisplayName,
            cancellationToken: cts.Token);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>(
            because: "Ctrl+C must remain cancellation rather than being reported as a permission failure");
    }

    [Fact]
    public async Task GetApplicationByDisplayNameAsync_WhenDisplayNameMismatch_ReturnsNotFound()
    {
        // Arrange - Regression test for idempotency bug
        // Scenario: User changes displayName in a365.config.json but cached objectId points to old name
        // Expected: Search by new displayName should return NotFound (not the cached blueprint)
        //
        // Bug History:
        // - Step 1: 'a365 setup all' creates "MyAgent Blueprint" -> saves objectId to config
        // - Step 2: User edits a365.config.json -> changes displayName to "NewAgent Blueprint"
        // - Step 3: 'a365 setup all' searches by new displayName -> should NOT find old blueprint
        //
        // Fix: BlueprintSubcommand now always uses displayName-first discovery (lines 547-578)
        // This test verifies the lookup service correctly returns NotFound when displayName doesn't match

        var newDisplayName = "NewAgent Blueprint";
        var jsonResponse = @"{""value"": []}"; // No blueprints match the new displayName
        var jsonDoc = JsonDocument.Parse(jsonResponse);

        _graphApiService.GraphGetWithResponseAsync(
            TestTenantId,
            Arg.Is<string>(s => s.Contains("/beta/applications/microsoft.graph.agentIdentityBlueprint?$filter=") && s.Contains("NewAgent")),
            false,
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.GraphResponse { IsSuccess = true, StatusCode = 200, Json = jsonDoc });

        // Act
        var result = await _service.GetApplicationByDisplayNameAsync(TestTenantId, newDisplayName);

        // Assert
        result.Should().NotBeNull();
        result.Found.Should().BeFalse("searching by new displayName should not find old cached blueprint");
        result.LookupMethod.Should().Be("displayName");
        result.RequiresPersistence.Should().BeFalse("no blueprint found means nothing to persist");
    }
}
