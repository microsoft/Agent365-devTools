// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using System.Text.Json;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Services;

public class FederatedCredentialServiceTests
{
    private readonly ILogger<FederatedCredentialService> _logger;
    private readonly GraphApiService _graphApiService;
    private readonly FederatedCredentialService _service;
    private const string TestTenantId = "12345678-1234-1234-1234-123456789012";
    private const string TestBlueprintObjectId = "87654321-4321-4321-4321-210987654321";
    private const string TestMsiPrincipalId = "11111111-1111-1111-1111-111111111111";
    private const string TestIssuer = "https://login.microsoftonline.com/12345678-1234-1234-1234-123456789012/v2.0";
    private const string TestCredentialName = "TestCredential-MSI";

    public FederatedCredentialServiceTests()
    {
        _logger = Substitute.For<ILogger<FederatedCredentialService>>();
        
        // Use ForPartsOf to create a partial mock of the concrete GraphApiService class
        // This allows mocking of virtual methods (GraphGetAsync, GraphPostWithResponseAsync)
        var mockLogger = Substitute.For<ILogger<GraphApiService>>();
        var mockExecutor = Substitute.ForPartsOf<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        _graphApiService = Substitute.ForPartsOf<GraphApiService>(mockLogger, mockExecutor);
        
        _service = new FederatedCredentialService(_logger, _graphApiService);
    }

    [Fact]
    public async Task GetFederatedCredentialsAsync_WhenCredentialsExist_ReturnsListOfCredentials()
    {
        // Arrange
        var jsonResponse = $@"{{
            ""value"": [
                {{
                    ""id"": ""cred-id-1"",
                    ""name"": ""Credential1"",
                    ""issuer"": ""{TestIssuer}"",
                    ""subject"": ""{TestMsiPrincipalId}"",
                    ""audiences"": [""api://AzureADTokenExchange""]
                }},
                {{
                    ""id"": ""cred-id-2"",
                    ""name"": ""Credential2"",
                    ""issuer"": ""{TestIssuer}"",
                    ""subject"": ""different-principal"",
                    ""audiences"": [""api://AzureADTokenExchange""]
                }}
            ]
        }}";
        var jsonDoc = JsonDocument.Parse(jsonResponse);

        _graphApiService.GraphGetAsync(
            TestTenantId,
            $"/beta/applications/{TestBlueprintObjectId}/federatedIdentityCredentials",
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(jsonDoc);

        // Act
        var result = await _service.GetFederatedCredentialsAsync(TestTenantId, TestBlueprintObjectId);

        // Assert
        result.Should().NotBeNull();
        result.Should().HaveCount(2);
        result[0].Name.Should().Be("Credential1");
        result[0].Subject.Should().Be(TestMsiPrincipalId);
        result[1].Name.Should().Be("Credential2");
    }

    [Fact]
    public async Task GetFederatedCredentialsAsync_WhenNoCredentials_ReturnsEmptyList()
    {
        // Arrange
        var jsonResponse = @"{""value"": []}";
        var jsonDoc = JsonDocument.Parse(jsonResponse);

        _graphApiService.GraphGetAsync(
            TestTenantId,
            $"/beta/applications/{TestBlueprintObjectId}/federatedIdentityCredentials",
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(jsonDoc);

        // Act
        var result = await _service.GetFederatedCredentialsAsync(TestTenantId, TestBlueprintObjectId);

        // Assert
        result.Should().NotBeNull();
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task CheckFederatedCredentialExistsAsync_WhenMatchingCredentialExists_ReturnsTrue()
    {
        // Arrange
        var jsonResponse = $@"{{
            ""value"": [
                {{
                    ""id"": ""cred-id-1"",
                    ""name"": ""Credential1"",
                    ""issuer"": ""{TestIssuer}"",
                    ""subject"": ""{TestMsiPrincipalId}"",
                    ""audiences"": [""api://AzureADTokenExchange""]
                }}
            ]
        }}";
        var jsonDoc = JsonDocument.Parse(jsonResponse);

        _graphApiService.GraphGetAsync(
            TestTenantId,
            $"/beta/applications/{TestBlueprintObjectId}/federatedIdentityCredentials",
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(jsonDoc);

        // Act
        var result = await _service.CheckFederatedCredentialExistsAsync(
            TestTenantId,
            TestBlueprintObjectId,
            TestMsiPrincipalId,
            TestIssuer);

        // Assert
        result.Should().NotBeNull();
        result.Exists.Should().BeTrue();
        result.ExistingCredential.Should().NotBeNull();
        result.ExistingCredential!.Name.Should().Be("Credential1");
        result.ExistingCredential.Subject.Should().Be(TestMsiPrincipalId);
    }

    [Fact]
    public async Task CheckFederatedCredentialExistsAsync_WhenNoMatchingCredential_ReturnsFalse()
    {
        // Arrange
        var jsonResponse = $@"{{
            ""value"": [
                {{
                    ""id"": ""cred-id-1"",
                    ""name"": ""Credential1"",
                    ""issuer"": ""{TestIssuer}"",
                    ""subject"": ""different-principal"",
                    ""audiences"": [""api://AzureADTokenExchange""]
                }}
            ]
        }}";
        var jsonDoc = JsonDocument.Parse(jsonResponse);

        _graphApiService.GraphGetAsync(
            TestTenantId,
            $"/beta/applications/{TestBlueprintObjectId}/federatedIdentityCredentials",
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(jsonDoc);

        // Act
        var result = await _service.CheckFederatedCredentialExistsAsync(
            TestTenantId,
            TestBlueprintObjectId,
            TestMsiPrincipalId,
            TestIssuer);

        // Assert
        result.Should().NotBeNull();
        result.Exists.Should().BeFalse();
        result.ExistingCredential.Should().BeNull();
    }

    [Fact]
    public async Task CheckFederatedCredentialExistsAsync_IsCaseInsensitive()
    {
        // Arrange
        var jsonResponse = $@"{{
            ""value"": [
                {{
                    ""id"": ""cred-id-1"",
                    ""name"": ""Credential1"",
                    ""issuer"": ""{TestIssuer.ToLower()}"",
                    ""subject"": ""{TestMsiPrincipalId.ToUpper()}"",
                    ""audiences"": [""api://AzureADTokenExchange""]
                }}
            ]
        }}";
        var jsonDoc = JsonDocument.Parse(jsonResponse);

        _graphApiService.GraphGetAsync(
            TestTenantId,
            $"/beta/applications/{TestBlueprintObjectId}/federatedIdentityCredentials",
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(jsonDoc);

        // Act - Pass in different casing
        var result = await _service.CheckFederatedCredentialExistsAsync(
            TestTenantId,
            TestBlueprintObjectId,
            TestMsiPrincipalId.ToLower(),
            TestIssuer.ToUpper());

        // Assert
        result.Should().NotBeNull();
        result.Exists.Should().BeTrue();
    }

    [Fact]
    public async Task CreateFederatedCredentialAsync_WhenSuccessful_ReturnsSuccess()
    {
        // Arrange
        var jsonResponse = $@"{{
            ""id"": ""cred-id-new"",
            ""name"": ""{TestCredentialName}"",
            ""issuer"": ""{TestIssuer}"",
            ""subject"": ""{TestMsiPrincipalId}""
        }}";
        var jsonDoc = JsonDocument.Parse(jsonResponse);
        var successResponse = new GraphApiService.GraphResponse
        {
            IsSuccess = true,
            StatusCode = 200,
            ReasonPhrase = "OK",
            Body = jsonResponse,
            Json = jsonDoc
        };

        _graphApiService.GraphPostWithResponseAsync(
            TestTenantId,
            $"/beta/applications/{TestBlueprintObjectId}/federatedIdentityCredentials",
            Arg.Any<object>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(successResponse);

        // Act
        var result = await _service.CreateFederatedCredentialAsync(
            TestTenantId,
            TestBlueprintObjectId,
            TestCredentialName,
            TestIssuer,
            TestMsiPrincipalId,
            new List<string> { "api://AzureADTokenExchange" });

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeTrue();
        result.AlreadyExisted.Should().BeFalse();
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task CreateFederatedCredentialAsync_WhenHttp409Conflict_ReturnsSuccessWithAlreadyExisted()
    {
        // Arrange - Return HTTP 409 Conflict
        var conflictResponse = new GraphApiService.GraphResponse
        {
            IsSuccess = false,
            StatusCode = 409,
            ReasonPhrase = "Conflict",
            Body = @"{""error"": {""code"": ""Request_ResourceExists"", ""message"": ""Resource already exists""}}",
            Json = null
        };
        
        _graphApiService.GraphPostWithResponseAsync(
            TestTenantId,
            Arg.Any<string>(),
            Arg.Any<object>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(conflictResponse);

        // Act
        var result = await _service.CreateFederatedCredentialAsync(
            TestTenantId,
            TestBlueprintObjectId,
            TestCredentialName,
            TestIssuer,
            TestMsiPrincipalId,
            new List<string> { "api://AzureADTokenExchange" });

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeTrue(); // 409 is treated as success
        result.AlreadyExisted.Should().BeTrue();
    }

    [Fact]
    public async Task CreateFederatedCredentialAsync_WhenStandardEndpointFails_TriesFallbackEndpoint()
    {
        // Arrange
        var standardEndpoint = $"/beta/applications/{TestBlueprintObjectId}/federatedIdentityCredentials";
        var fallbackEndpoint = $"/beta/applications/microsoft.graph.agentIdentityBlueprint/{TestBlueprintObjectId}/federatedIdentityCredentials";

        // Standard endpoint returns failure (e.g., HTTP 400)
        var standardFailureResponse = new GraphApiService.GraphResponse
        {
            IsSuccess = false,
            StatusCode = 400,
            ReasonPhrase = "Bad Request",
            Body = @"{""error"": {""message"": ""Agent Blueprints not supported on this endpoint""}}",
            Json = null
        };

        _graphApiService.GraphPostWithResponseAsync(
            TestTenantId,
            standardEndpoint,
            Arg.Any<object>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(standardFailureResponse);

        // Fallback endpoint succeeds
        var jsonResponse = $@"{{
            ""id"": ""cred-id-new"",
            ""name"": ""{TestCredentialName}""
        }}";
        var jsonDoc = JsonDocument.Parse(jsonResponse);
        var fallbackSuccessResponse = new GraphApiService.GraphResponse
        {
            IsSuccess = true,
            StatusCode = 200,
            ReasonPhrase = "OK",
            Body = jsonResponse,
            Json = jsonDoc
        };

        _graphApiService.GraphPostWithResponseAsync(
            TestTenantId,
            fallbackEndpoint,
            Arg.Any<object>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(fallbackSuccessResponse);

        // Act
        var result = await _service.CreateFederatedCredentialAsync(
            TestTenantId,
            TestBlueprintObjectId,
            TestCredentialName,
            TestIssuer,
            TestMsiPrincipalId,
            new List<string> { "api://AzureADTokenExchange" });

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeTrue();

        // Verify both endpoints were called
        await _graphApiService.Received(1).GraphPostWithResponseAsync(
            TestTenantId,
            standardEndpoint,
            Arg.Any<object>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>());

        await _graphApiService.Received(1).GraphPostWithResponseAsync(
            TestTenantId,
            fallbackEndpoint,
            Arg.Any<object>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>());
    }

    [Fact]
    public async Task CreateFederatedCredentialAsync_WhenBothEndpointsFail_ReturnsFailure()
    {
        // Arrange
        _graphApiService.GraphPostWithResponseAsync(
            TestTenantId,
            Arg.Any<string>(),
            Arg.Any<object>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Throws(new Exception("General API failure"));

        // Act
        var result = await _service.CreateFederatedCredentialAsync(
            TestTenantId,
            TestBlueprintObjectId,
            TestCredentialName,
            TestIssuer,
            TestMsiPrincipalId,
            new List<string> { "api://AzureADTokenExchange" });

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("General API failure");
    }

    [Fact]
    public async Task GetFederatedCredentialsAsync_OnException_ReturnsEmptyList()
    {
        // Arrange
        _graphApiService.GraphGetAsync(
            TestTenantId,
            Arg.Any<string>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Throws(new Exception("Network error"));

        // Act
        var result = await _service.GetFederatedCredentialsAsync(TestTenantId, TestBlueprintObjectId);

        // Assert
        result.Should().NotBeNull();
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetFederatedCredentialsAsync_WhenStandardEndpointReturnsEmpty_TriesFallbackEndpoint()
    {
        // Arrange
        var standardEndpoint = $"/beta/applications/{TestBlueprintObjectId}/federatedIdentityCredentials";
        var fallbackEndpoint = $"/beta/applications/microsoft.graph.agentIdentityBlueprint/{TestBlueprintObjectId}/federatedIdentityCredentials";

        // Standard endpoint returns empty array
        var emptyResponse = @"{""value"": []}";
        var emptyJsonDoc = JsonDocument.Parse(emptyResponse);

        _graphApiService.GraphGetAsync(
            TestTenantId,
            standardEndpoint,
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(emptyJsonDoc);

        // Fallback endpoint returns credentials
        var fallbackResponse = $@"{{
            ""value"": [
                {{
                    ""id"": ""cred-id-1"",
                    ""name"": ""AgentBlueprintCredential"",
                    ""issuer"": ""{TestIssuer}"",
                    ""subject"": ""{TestMsiPrincipalId}"",
                    ""audiences"": [""api://AzureADTokenExchange""]
                }}
            ]
        }}";
        var fallbackJsonDoc = JsonDocument.Parse(fallbackResponse);

        _graphApiService.GraphGetAsync(
            TestTenantId,
            fallbackEndpoint,
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(fallbackJsonDoc);

        // Act
        var result = await _service.GetFederatedCredentialsAsync(TestTenantId, TestBlueprintObjectId);

        // Assert
        result.Should().NotBeNull();
        result.Should().HaveCount(1);
        result[0].Name.Should().Be("AgentBlueprintCredential");
        result[0].Subject.Should().Be(TestMsiPrincipalId);

        // Verify both endpoints were called
        await _graphApiService.Received(1).GraphGetAsync(
            TestTenantId,
            standardEndpoint,
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>());

        await _graphApiService.Received(1).GraphGetAsync(
            TestTenantId,
            fallbackEndpoint,
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>());
    }

    [Fact]
    public async Task GetFederatedCredentialsAsync_WithMalformedCredentials_ReturnsOnlyValidOnes()
    {
        // Arrange - JSON response with mixed valid and malformed credentials
        var jsonResponse = $@"{{
            ""value"": [
                {{
                    ""id"": ""cred-id-1"",
                    ""name"": ""ValidCredential1"",
                    ""issuer"": ""{TestIssuer}"",
                    ""subject"": ""{TestMsiPrincipalId}"",
                    ""audiences"": [""api://AzureADTokenExchange""]
                }},
                {{
                    ""id"": ""cred-id-2"",
                    ""name"": ""MissingSubject""
                }},
                {{
                    ""id"": ""cred-id-3"",
                    ""name"": ""ValidCredential2"",
                    ""issuer"": ""{TestIssuer}"",
                    ""subject"": ""different-principal"",
                    ""audiences"": [""api://AzureADTokenExchange""]
                }},
                {{
                    ""issuer"": ""{TestIssuer}"",
                    ""subject"": ""another-principal""
                }}
            ]
        }}";
        var jsonDoc = JsonDocument.Parse(jsonResponse);

        _graphApiService.GraphGetAsync(
            TestTenantId,
            $"/beta/applications/{TestBlueprintObjectId}/federatedIdentityCredentials",
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(jsonDoc);

        // Act
        var result = await _service.GetFederatedCredentialsAsync(TestTenantId, TestBlueprintObjectId);

        // Assert
        result.Should().NotBeNull();
        result.Should().HaveCount(2); // Only the 2 valid credentials
        result[0].Name.Should().Be("ValidCredential1");
        result[0].Subject.Should().Be(TestMsiPrincipalId);
        result[1].Name.Should().Be("ValidCredential2");
        result[1].Subject.Should().Be("different-principal");
    }

    [Theory]
    [InlineData("../bad-blueprint", "11111111-1111-1111-1111-111111111111")]
    [InlineData("87654321-4321-4321-4321-210987654321", "../bad-credential")]
    public async Task DeleteFederatedCredentialAsync_WithNonGuidIds_ReturnsFalseWithoutCallingGraph(
        string blueprintId, string credentialId)
    {
        var result = await _service.DeleteFederatedCredentialAsync(TestTenantId, blueprintId, credentialId);

        result.Should().BeFalse(
            because: "blueprint and credential IDs must be validated as GUIDs before Graph DELETE");
    }

    [Fact]
    public async Task DeleteAllFederatedCredentialsAsync_WhenEnumeratedViaBlueprintRoute_DeletesViaBlueprintRoute()
    {
        const string credGuid = "aaaaaaaa-1111-2222-3333-444444444444";
        var sentRequests = new List<HttpRequestMessage>();
        using var handler = new CapturingHttpMessageHandler(r => sentRequests.Add(r));
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<bool>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns("test-token");

        // 1. Standard GET returns empty
        handler.QueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"value":[]}""") });
        // 2. Blueprint fallback GET returns the credential
        handler.QueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"value":[{"id":"{{credGuid}}","name":"fic1","issuer":"{{TestIssuer}}","subject":"{{TestMsiPrincipalId}}"}]}""")
        });
        // 3. DELETE on blueprint route succeeds with 204
        handler.QueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.NoContent));

        var graph = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            Substitute.For<IAuthenticationService>(),
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null));
        var svc = new FederatedCredentialService(_logger, graph);

        var ok = await svc.DeleteAllFederatedCredentialsAsync(TestTenantId, TestBlueprintObjectId);

        ok.Should().BeTrue();
        sentRequests.Should().ContainSingle(r =>
            r.Method == HttpMethod.Delete &&
            r.RequestUri!.AbsolutePath == $"/beta/applications/microsoft.graph.agentIdentityBlueprint/{TestBlueprintObjectId}/federatedIdentityCredentials/{credGuid}",
            because: "credentials enumerated on the blueprint route must be deleted on the blueprint route rather than short-circuiting on a 404 from /beta/applications/{id}");
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.Forbidden, System.Net.HttpStatusCode.Forbidden)]
    [InlineData(System.Net.HttpStatusCode.Forbidden, System.Net.HttpStatusCode.NotFound)]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable, System.Net.HttpStatusCode.ServiceUnavailable)]
    public async Task DeleteAllFederatedCredentialsAsync_WhenEnumerationFailsWith403Or5xx_ReturnsFalse(
        System.Net.HttpStatusCode standardStatus,
        System.Net.HttpStatusCode fallbackStatus)
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(standardStatus) { Content = new StringContent("""{"error":{"code":"Failure"}}""") });
        handler.QueueResponse(new HttpResponseMessage(fallbackStatus) { Content = new StringContent("""{"error":{"code":"Failure"}}""") });

        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<bool>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns("test-token");

        var graph = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            Substitute.For<IAuthenticationService>(),
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new Cli.Services.Helpers.RetryHelper(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0));
        var svc = new FederatedCredentialService(_logger, graph);

        var ok = await svc.DeleteAllFederatedCredentialsAsync(TestTenantId, TestBlueprintObjectId);

        ok.Should().BeFalse(
            because: "failed FIC enumeration (403/5xx) must return false instead of being treated as an empty list");
    }

    [Fact]
    public async Task DeleteFederatedCredentialAsync_WhenPrimaryReturns403_DoesNotFallBackToAlternateRouteAndReturnsFalse()
    {
        const string credGuid = "aaaaaaaa-1111-2222-3333-444444444444";
        var sentRequests = new List<HttpRequestMessage>();
        using var handler = new CapturingHttpMessageHandler(r => sentRequests.Add(r));
        handler.QueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden) { Content = new StringContent("""{"error":{"code":"Authorization_RequestDenied"}}""") });
        handler.QueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));

        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<bool>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns("test-token");

        var graph = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            Substitute.For<IAuthenticationService>(),
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null));
        var svc = new FederatedCredentialService(_logger, graph);

        var ok = await svc.DeleteFederatedCredentialAsync(TestTenantId, TestBlueprintObjectId, credGuid);

        ok.Should().BeFalse(
            because: "an HTTP 403 on the primary delete route must fail cleanly and must never be turned into true by a 404 on the alternate route");
        sentRequests.Should().HaveCount(1,
            because: "fallback to the alternate route is only valid on 404/400 route-mismatch responses");
    }

    [Fact]
    public async Task DeleteFederatedCredentialAsync_WhenPrimaryReturns404_FallsBackToAlternateRouteAndSucceeds()
    {
        const string credGuid = "aaaaaaaa-1111-2222-3333-444444444444";
        var sentRequests = new List<HttpRequestMessage>();
        using var handler = new CapturingHttpMessageHandler(r => sentRequests.Add(r));
        handler.QueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        handler.QueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.NoContent));

        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<bool>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns("test-token");

        var graph = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            Substitute.For<IAuthenticationService>(),
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null));
        var svc = new FederatedCredentialService(_logger, graph);

        var ok = await svc.DeleteFederatedCredentialAsync(TestTenantId, TestBlueprintObjectId, credGuid);

        ok.Should().BeTrue();
        sentRequests.Should().HaveCount(2,
            because: "HTTP 404 on the primary route must fall back to the alternate route to delete the credential");
    }

    [Fact]
    public async Task DeleteFederatedCredentialAsync_WhenPrimaryRouteReturns404_FallsThroughToAlternateRoute()
    {
        const string credGuid = "bbbbbbbb-1111-2222-3333-444444444444";
        var deletePaths = new List<string>();
        using var handler = new CapturingHttpMessageHandler(r =>
        {
            if (r.Method == HttpMethod.Delete)
                deletePaths.Add(r.RequestUri!.AbsolutePath);
        });
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<bool>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns("test-token");

        // Primary route 404s; alternate route returns 204.
        handler.QueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        handler.QueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.NoContent));

        var graph = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            Substitute.For<IAuthenticationService>(),
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null));
        var svc = new FederatedCredentialService(_logger, graph);

        var ok = await svc.DeleteFederatedCredentialAsync(TestTenantId, TestBlueprintObjectId, credGuid);

        ok.Should().BeTrue();
        deletePaths.Should().HaveCount(2,
            because: "a 404 on the first FIC route must fall through to the alternate route instead of treating 404 as deletion success");
    }
}
