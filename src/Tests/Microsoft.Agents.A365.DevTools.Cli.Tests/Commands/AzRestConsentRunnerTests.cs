// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using System.Net.Http;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Commands.SetupSubcommands;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Tests.Services;
using Microsoft.Agents.A365.DevTools.Cli.Tests.TestHelpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Commands;

/// <summary>
/// Tests for <see cref="AzRestConsentRunner"/>.
/// After validating the active az tenant and JWT tid/aud/exp via <see cref="CommandExecutor"/>,
/// Graph HTTP calls execute in-process with that exact validated Bearer token (no az rest TOCTOU replay).
/// </summary>
public class AzRestConsentRunnerTests
{
    private const string TenantId = "00000000-0000-0000-0000-000000000099";
    private const string BlueprintSpId = "11111111-1111-1111-1111-111111111111";
    private const string ResourceSpId = "22222222-2222-2222-2222-222222222222";
    private const string ExistingGrantId = "33333333-3333-3333-3333-333333333333";
    private const string ObsAppId = ConfigConstants.ObservabilityApiAppId;

    private readonly CommandExecutor _executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
    private readonly ILogger _logger = NullLogger.Instance;

    [Fact]
    public async Task InvalidBlueprintSpId_ReturnsNotAttempted()
    {
        var (attempted, succeeded) = await AzRestConsentRunner.TryRunAsync(
            _executor,
            blueprintSpObjectId: "not-a-guid",
            specs: new[] { ObsSpec() },
            _logger,
            ct: default,
            expectedTenantId: TenantId);

        attempted.Should().BeFalse(because: "the GUID guard must reject invalid input before any az invocation");
        succeeded.Should().BeFalse();
        await _executor.DidNotReceive().ExecuteAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NoDelegatedSpecs_ReturnsNotAttempted()
    {
        var specs = new[]
        {
            new ResourcePermissionSpec(ObsAppId, "Observability API",
                Scopes: Array.Empty<string>(),
                SetInheritable: false,
                AppRoleScopes: new[] { "Agent365.Observability.OtelWrite" })
        };

        var (attempted, succeeded) = await AzRestConsentRunner.TryRunAsync(
            _executor, BlueprintSpId, specs, _logger, ct: default, expectedTenantId: TenantId);

        attempted.Should().BeFalse(because: "no delegated specs means there's nothing for the consent runner to grant");
        succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task UnsafeScopeValue_ReturnsNotAttempted()
    {
        var specs = new[]
        {
            new ResourcePermissionSpec(ObsAppId, "Observability API",
                Scopes: new[] { "Agent365.Observability.OtelWrite'; DROP TABLE --" },
                SetInheritable: false)
        };

        var (attempted, succeeded) = await AzRestConsentRunner.TryRunAsync(
            _executor, BlueprintSpId, specs, _logger, ct: default, expectedTenantId: TenantId);

        attempted.Should().BeFalse(because: "scope values must pass the [A-Za-z0-9._-] allowlist before any token or Graph call");
        succeeded.Should().BeFalse();
        await _executor.DidNotReceive().ExecuteAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResourceSpNotFoundInTenant_ReturnsAttemptedAndFailed()
    {
        StubValidAzSession();
        var sentRequests = new List<HttpRequestMessage>();
        using var handler = new CapturingHttpMessageHandler(r => sentRequests.Add(r));
        handler.QueueResponse(JsonResponse("{\"value\":[]}"));

        var (attempted, succeeded) = await AzRestConsentRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeFalse(because: "no resource SP means we cannot anchor the oauth2PermissionGrant; the operator must provision the SP first");
        sentRequests.Should().NotContain(r => r.Method == HttpMethod.Post || r.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task ExistingGrantAlreadyHasRequestedScopes_NoWriteIssued()
    {
        StubValidAzSession();
        var sentRequests = new List<HttpRequestMessage>();
        using var handler = new CapturingHttpMessageHandler(r => sentRequests.Add(r));
        handler.QueueResponse(JsonResponse($"{{\"value\":[{{\"id\":\"{ResourceSpId}\"}}]}}"));
        handler.QueueResponse(JsonResponse($"{{\"value\":[{{\"id\":\"{ExistingGrantId}\",\"scope\":\"{ConfigConstants.ObservabilityApiOtelWriteScope}\"}}]}}"));

        var (attempted, succeeded) = await AzRestConsentRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeTrue(because: "existing grant already covers the requested scope set - re-issuing PATCH would be a no-op");
        sentRequests.Should().NotContain(r => r.Method == HttpMethod.Post || r.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task ExistingGrantWithSubsetOfScopes_PatchedWithMergedScopeSet()
    {
        var jwt = StubValidAzSession();
        var sentRequests = new List<HttpRequestMessage>();
        using var handler = new CapturingHttpMessageHandler(r => sentRequests.Add(r));
        handler.QueueResponse(JsonResponse($"{{\"value\":[{{\"id\":\"{ResourceSpId}\"}}]}}"));
        handler.QueueResponse(JsonResponse($"{{\"value\":[{{\"id\":\"{ExistingGrantId}\",\"scope\":\"SomeOtherScope\"}}]}}"));
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NoContent));

        var (attempted, succeeded) = await AzRestConsentRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeTrue();
        sentRequests.Should().ContainSingle(r =>
            r.Method == HttpMethod.Patch &&
            r.RequestUri!.AbsolutePath.EndsWith($"/oauth2PermissionGrants/{ExistingGrantId}", StringComparison.Ordinal) &&
            r.Headers.Authorization!.Parameter == jwt,
            because: "fallback PATCH must send the exact validated Bearer token in-process");
        sentRequests.Should().NotContain(r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task NoExistingGrant_PostedWithNewGrantBody()
    {
        var jwt = StubValidAzSession(audience: "https://graph.example");
        var sentRequests = new List<HttpRequestMessage>();
        using var handler = new CapturingHttpMessageHandler(r => sentRequests.Add(r));
        handler.QueueResponse(JsonResponse($"{{\"value\":[{{\"id\":\"{ResourceSpId}\"}}]}}"));
        handler.QueueResponse(JsonResponse("{\"value\":[]}"));
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Created));

        var (attempted, succeeded) = await AzRestConsentRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger,
            ct: default, graphBaseUrl: "https://graph.example", expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeTrue();
        sentRequests.Should().ContainSingle(r =>
            r.Method == HttpMethod.Post &&
            r.RequestUri!.ToString() == "https://graph.example/v1.0/oauth2PermissionGrants" &&
            r.Headers.Authorization!.Parameter == jwt,
            because: "fallback POST must bind directly to the validated token and normalized sovereign Graph host");
        sentRequests.Should().NotContain(r => r.Method == HttpMethod.Patch);
        await _executor.DidNotReceive().ExecuteAsync(
            "az", Arg.Is<string>(s => s.StartsWith("rest ", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AzPostExitsNonZero_OverallFails()
    {
        StubValidAzSession();
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(JsonResponse($"{{\"value\":[{{\"id\":\"{ResourceSpId}\"}}]}}"));
        handler.QueueResponse(JsonResponse("{\"value\":[]}"));
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("Insufficient privileges to complete the operation.")
        });

        var (attempted, succeeded) = await AzRestConsentRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeFalse(because: "HTTP 403 means the grant was not created, so the orchestrator's Action Required path must take over");
    }

    [Fact]
    public void TryExtractFirstId_ValidOdataValueArray_ReturnsFirstId()
    {
        var json = "{\"value\":[{\"id\":\"" + ResourceSpId + "\"},{\"id\":\"another\"}]}";
        AzRestConsentRunner.TryExtractFirstId(json).Should().Be(ResourceSpId,
            because: "the runner only needs the first match; the $filter=appId eq '...' query is uniquely keyed");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"value\":[]}")]
    [InlineData("{\"unrelated\":true}")]
    public void TryExtractFirstId_InvalidOrEmpty_ReturnsNull(string? azOutput)
    {
        AzRestConsentRunner.TryExtractFirstId(azOutput).Should().BeNull(
            because: "missing data must yield null so the caller takes the warning path instead of dereferencing");
    }

    [Fact]
    public void TryExtractFirstGrantIdAndScope_ParsesIdAndScope()
    {
        var json = "{\"value\":[{\"id\":\"" + ExistingGrantId + "\",\"scope\":\"A B C\"}]}";
        var (id, scope) = AzRestConsentRunner.TryExtractFirstGrantIdAndScope(json);
        id.Should().Be(ExistingGrantId);
        scope.Should().Be("A B C");
    }

    [Fact]
    public void TryExtractFirstGrantIdAndScope_EmptyArray_ReturnsBothNull()
    {
        var (id, scope) = AzRestConsentRunner.TryExtractFirstGrantIdAndScope("{\"value\":[]}");
        id.Should().BeNull();
        scope.Should().BeNull();
    }

    [Fact]
    public async Task NonGuidResourceSpId_DoesNotQueryGrants()
    {
        StubValidAzSession();
        var sentRequests = new List<HttpRequestMessage>();
        using var handler = new CapturingHttpMessageHandler(r => sentRequests.Add(r));
        handler.QueueResponse(JsonResponse("{\"value\":[{\"id\":\"not-a-guid\"}]}"));

        var (attempted, succeeded) = await AzRestConsentRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeFalse(because: "a resource SP id from Graph that is not a GUID must not be interpolated into downstream queries");
        sentRequests.Should().NotContain(r => r.RequestUri!.ToString().Contains("oauth2PermissionGrants"));
    }

    [Fact]
    public async Task UnsafeExistingGrantId_DoesNotPatch()
    {
        StubValidAzSession();
        var sentRequests = new List<HttpRequestMessage>();
        using var handler = new CapturingHttpMessageHandler(r => sentRequests.Add(r));
        handler.QueueResponse(JsonResponse($"{{\"value\":[{{\"id\":\"{ResourceSpId}\"}}]}}"));
        handler.QueueResponse(JsonResponse("{\"value\":[{\"id\":\"abc\\\" & other & \\\"\",\"scope\":\"SomeOtherScope\"}]}"));

        var (attempted, succeeded) = await AzRestConsentRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeFalse(because: "a grant id outside [A-Za-z0-9._-] must not be placed in the PATCH URL");
        sentRequests.Should().NotContain(r => r.Method == HttpMethod.Patch || r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Base64UrlExistingGrantId_IsPatched()
    {
        StubValidAzSession();
        const string grantId = "R2gA-_xZ8k6abc_DEF-123";
        var sentRequests = new List<HttpRequestMessage>();
        using var handler = new CapturingHttpMessageHandler(r => sentRequests.Add(r));
        handler.QueueResponse(JsonResponse($"{{\"value\":[{{\"id\":\"{ResourceSpId}\"}}]}}"));
        handler.QueueResponse(JsonResponse($"{{\"value\":[{{\"id\":\"{grantId}\",\"scope\":\"SomeOtherScope\"}}]}}"));
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NoContent));

        var (attempted, succeeded) = await AzRestConsentRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeTrue(because: "base64url grant ids are valid and existing grants must still be updated");
        sentRequests.Should().ContainSingle(r =>
            r.Method == HttpMethod.Patch &&
            r.RequestUri!.AbsolutePath.EndsWith($"/oauth2PermissionGrants/{grantId}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingExpectedTenantId_ReturnsNotAttempted_WithoutRunningAz()
    {
        var (attempted, succeeded) = await AzRestConsentRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default, expectedTenantId: null);

        attempted.Should().BeFalse(because: "fallback calls must be bound to an explicit valid tenant ID");
        succeeded.Should().BeFalse();
        await _executor.DidNotReceive().ExecuteAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ActiveAzTenantMismatch_AbortsBeforeIssuingAnyGraphRequest()
    {
        const string wrongTenantId = "99999999-9999-9999-9999-999999999999";
        StubAzAccount(wrongTenantId);
        var sent = false;
        using var handler = new CapturingHttpMessageHandler(_ => sent = true);

        var (attempted, succeeded) = await AzRestConsentRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeFalse(because: "fallback grants must be blocked when the active az CLI tenant differs from the setup tenant");
        sent.Should().BeFalse();
    }

    [Fact]
    public async Task TokenWithWrongAudience_AbortsBeforeIssuingAnyGraphRequest()
    {
        StubAzAccount(TenantId);
        StubAzToken(TestJwtHelper.CreateValidGraphJwt(TenantId, audience: "https://management.azure.com"));
        var sent = false;
        using var handler = new CapturingHttpMessageHandler(_ => sent = true);

        var (attempted, succeeded) = await AzRestConsentRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeFalse(because: "a token whose aud claim does not match Microsoft Graph must be rejected before issuing Graph calls");
        sent.Should().BeFalse();
    }

    private static ResourcePermissionSpec ObsSpec() =>
        new(ObsAppId,
            "Observability API",
            new[] { ConfigConstants.ObservabilityApiOtelWriteScope },
            SetInheritable: false);

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private string StubValidAzSession(string audience = GraphApiConstants.BaseUrl)
    {
        var jwt = TestJwtHelper.CreateValidGraphJwt(TenantId, audience);
        StubAzAccount(TenantId);
        StubAzToken(jwt);
        return jwt;
    }

    private void StubAzAccount(string tenantId)
    {
        _executor
            .ExecuteAsync("az",
                Arg.Is<string>(s => s.StartsWith("account show", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult
            {
                ExitCode = 0,
                StandardOutput = $"{{\"tenantId\":\"{tenantId}\",\"user\":{{\"name\":\"admin@contoso.com\"}}}}"
            }));
    }

    private void StubAzToken(string jwt)
    {
        _executor
            .ExecuteAsync("az",
                Arg.Is<string>(s => s.Contains("account get-access-token", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = jwt }));
    }
}
