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
/// Tests for <see cref="AzRestS2SRunner"/>.
/// Graph HTTP calls execute in-process with the exact validated Bearer token acquired
/// from the tenant-bound Azure CLI session rather than shelling out to <c>az rest</c>.
/// </summary>
public class AzRestS2SRunnerTests
{
    private const string TenantId = "00000000-0000-0000-0000-000000000099";
    private const string BlueprintSpId = "11111111-1111-1111-1111-111111111111";
    private const string ResourceSpId = "22222222-2222-2222-2222-222222222222";
    private const string OtelWriteRoleId = "44444444-4444-4444-4444-444444444444";
    private const string ObsAppId = ConfigConstants.ObservabilityApiAppId;
    private const string OtelWriteRole = ConfigConstants.ObservabilityApiOtelWriteScope;

    private readonly CommandExecutor _executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
    private readonly ILogger _logger = NullLogger.Instance;

    [Fact]
    public async Task InvalidBlueprintSpId_ReturnsNotAttempted()
    {
        var (attempted, succeeded) = await AzRestS2SRunner.TryRunAsync(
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
    public async Task NoS2SSpecs_ReturnsNotAttempted()
    {
        var specs = new[]
        {
            new ResourcePermissionSpec(ObsAppId, "Observability API",
                Scopes: new[] { OtelWriteRole },
                SetInheritable: false,
                AppRoleScopes: null)
        };

        var (attempted, succeeded) = await AzRestS2SRunner.TryRunAsync(
            _executor, BlueprintSpId, specs, _logger, ct: default, expectedTenantId: TenantId);

        attempted.Should().BeFalse(because: "no specs with AppRoleScopes means there's nothing for the S2S runner to assign");
        succeeded.Should().BeFalse();
        await _executor.DidNotReceive().ExecuteAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnsafeRoleValue_ReturnsNotAttempted()
    {
        var specs = new[]
        {
            new ResourcePermissionSpec(ObsAppId, "Observability API",
                Scopes: Array.Empty<string>(),
                SetInheritable: false,
                AppRoleScopes: new[] { "Agent365.Observability.OtelWrite'; DROP TABLE --" })
        };

        var (attempted, succeeded) = await AzRestS2SRunner.TryRunAsync(
            _executor, BlueprintSpId, specs, _logger, ct: default, expectedTenantId: TenantId);

        attempted.Should().BeFalse(because: "role values must pass the [A-Za-z0-9._-] allowlist before any token or Graph call");
        succeeded.Should().BeFalse();
        await _executor.DidNotReceive().ExecuteAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InvalidResourceAppId_ReturnsNotAttempted()
    {
        var specs = new[]
        {
            new ResourcePermissionSpec(ResourceAppId: "not-a-guid",
                "Observability API",
                Scopes: Array.Empty<string>(),
                SetInheritable: false,
                AppRoleScopes: new[] { OtelWriteRole })
        };

        var (attempted, succeeded) = await AzRestS2SRunner.TryRunAsync(
            _executor, BlueprintSpId, specs, _logger, ct: default, expectedTenantId: TenantId);

        attempted.Should().BeFalse(because: "ResourceAppId reaches the OData $filter and must pass the GUID allowlist before any az invocation");
        succeeded.Should().BeFalse();
        await _executor.DidNotReceive().ExecuteAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExistingAssignmentsGetFails_ReturnsAttemptedAndFailed()
    {
        StubValidAzSession();
        var sentRequests = new List<HttpRequestMessage>();
        using var handler = new CapturingHttpMessageHandler(r => sentRequests.Add(r));
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("Forbidden") });

        var (attempted, succeeded) = await AzRestS2SRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeFalse(because: "the initial GET drives every per-role idempotency decision; if it fails we cannot safely proceed");
        sentRequests.Should().NotContain(r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task ResourceSpNotFoundInTenant_ReturnsAttemptedAndFailed()
    {
        StubValidAzSession();
        var sentRequests = new List<HttpRequestMessage>();
        using var handler = new CapturingHttpMessageHandler(r => sentRequests.Add(r));
        handler.QueueResponse(JsonResponse("{\"value\":[]}"));
        handler.QueueResponse(JsonResponse("{\"value\":[]}"));

        var (attempted, succeeded) = await AzRestS2SRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeFalse(because: "no resource SP means we cannot resolve the appRoleId, and we must not attempt to POST against a non-existent resource");
        sentRequests.Should().NotContain(r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task ExistingAssignmentAlreadyPresent_NoPostIssued()
    {
        StubValidAzSession();
        var sentRequests = new List<HttpRequestMessage>();
        using var handler = new CapturingHttpMessageHandler(r => sentRequests.Add(r));
        handler.QueueResponse(JsonResponse($"{{\"value\":[{{\"resourceId\":\"{ResourceSpId}\",\"appRoleId\":\"{OtelWriteRoleId}\"}}]}}"));
        handler.QueueResponse(JsonResponse(ResourceSpWithRoleJson(publishRole: true)));

        var (attempted, succeeded) = await AzRestS2SRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeTrue(because: "the requested role is already assigned - re-issuing POST would return 4xx");
        sentRequests.Should().NotContain(r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task NoExistingAssignment_PostedWithRoleBody()
    {
        var jwt = StubValidAzSession(audience: "https://graph.example");
        var sentRequests = new List<HttpRequestMessage>();
        using var handler = new CapturingHttpMessageHandler(r => sentRequests.Add(r));
        handler.QueueResponse(JsonResponse("{\"value\":[]}"));
        handler.QueueResponse(JsonResponse(ResourceSpWithRoleJson(publishRole: true)));
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Created));

        var (attempted, succeeded) = await AzRestS2SRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger,
            ct: default, graphBaseUrl: "https://graph.example", expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeTrue();
        sentRequests.Should().ContainSingle(r =>
            r.Method == HttpMethod.Post &&
            r.RequestUri!.ToString() == $"https://graph.example/v1.0/servicePrincipals/{BlueprintSpId}/appRoleAssignments" &&
            r.Headers.Authorization!.Parameter == jwt,
            because: "the Graph POST must be bound directly to the validated token and normalized Graph host");
        await _executor.DidNotReceive().ExecuteAsync(
            "az", Arg.Is<string>(s => s.StartsWith("rest ", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RoleNotPublishedOnResource_ReturnsFailureForThatSpec()
    {
        StubValidAzSession();
        var sentRequests = new List<HttpRequestMessage>();
        using var handler = new CapturingHttpMessageHandler(r => sentRequests.Add(r));
        handler.QueueResponse(JsonResponse("{\"value\":[]}"));
        handler.QueueResponse(JsonResponse(ResourceSpWithRoleJson(publishRole: false)));

        var (attempted, succeeded) = await AzRestS2SRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeFalse(because: "if the resource SP doesn't publish the requested role we cannot assign it");
        sentRequests.Should().NotContain(r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task AzPostExitsNonZero_OverallFails()
    {
        StubValidAzSession();
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(JsonResponse("{\"value\":[]}"));
        handler.QueueResponse(JsonResponse(ResourceSpWithRoleJson(publishRole: true)));
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("Insufficient privileges to complete the operation.")
        });

        var (attempted, succeeded) = await AzRestS2SRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeFalse(because: "HTTP 403 means the assignment was not created, so the orchestrator's Action Required path must take over");
    }

    [Fact]
    public async Task ExistingAssignmentsGetTimesOutOrThrows_ReturnsAttemptedAndFailed()
    {
        StubValidAzSession();
        using var handler = new TimeoutHttpMessageHandler();

        var (attempted, succeeded) = await AzRestS2SRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeFalse(
            because: "a timeout or exception during the initial S2S GET must return (true, false) so manual-steps fallback still runs");
    }

    private sealed class TimeoutHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new TaskCanceledException("Simulated Graph timeout");
    }

    [Fact]
    public async Task ExpiredFallbackToken_AbortsBeforeIssuingAnyGraphRequest()
    {
        StubAzAccount(TenantId);
        var expiredJwt = TestJwtHelper.CreateJwt(
            tid: TenantId,
            aud: GraphApiConstants.BaseUrl,
            exp: DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds());
        StubAzToken(expiredJwt);
        var sent = false;
        using var handler = new CapturingHttpMessageHandler(_ => sent = true);

        var (attempted, succeeded) = await AzRestS2SRunner.TryRunAsync(
            _executor, BlueprintSpId, new[] { ObsSpec() }, _logger, ct: default,
            expectedTenantId: TenantId, httpMessageHandler: handler);

        attempted.Should().BeTrue();
        succeeded.Should().BeFalse(because: "an expired fallback JWT must be rejected before issuing any Graph S2S grant call");
        sent.Should().BeFalse();
    }

    [Fact]
    public void TryExtractFirstSpIdAndAppRoles_ValidPayload_ReturnsIdAndRoleMap()
    {
        var json =
            "{\"value\":[{\"id\":\"" + ResourceSpId + "\",\"appRoles\":[" +
                "{\"id\":\"" + OtelWriteRoleId + "\",\"value\":\"" + OtelWriteRole + "\"}," +
                "{\"id\":\"55555555-5555-5555-5555-555555555555\",\"value\":\"SomeOther.Role\"}" +
            "]}]}";

        var (spId, roles) = AzRestS2SRunner.TryExtractFirstSpIdAndAppRoles(json);
        spId.Should().Be(ResourceSpId);
        roles.Should().ContainKey(OtelWriteRole).WhoseValue.Should().Be(OtelWriteRoleId);
        roles.Should().ContainKey("SomeOther.Role");
    }

    [Fact]
    public void TryExtractFirstSpIdAndAppRoles_RoleLookupIsCaseInsensitive()
    {
        var json =
            "{\"value\":[{\"id\":\"" + ResourceSpId + "\",\"appRoles\":[" +
                "{\"id\":\"" + OtelWriteRoleId + "\",\"value\":\"agent365.observability.otelwrite\"}" +
            "]}]}";

        var (_, roles) = AzRestS2SRunner.TryExtractFirstSpIdAndAppRoles(json);
        roles.TryGetValue(OtelWriteRole, out var id).Should().BeTrue(
            because: "Entra is case-insensitive for app role values; a case mismatch with the constant should not stop the assignment");
        id.Should().Be(OtelWriteRoleId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"value\":[]}")]
    [InlineData("{\"unrelated\":true}")]
    public void TryExtractFirstSpIdAndAppRoles_InvalidOrEmpty_ReturnsNullId(string? azOutput)
    {
        var (spId, roles) = AzRestS2SRunner.TryExtractFirstSpIdAndAppRoles(azOutput);
        spId.Should().BeNull(
            because: "missing data must yield a null SP id so the caller takes the warning path instead of dereferencing");
        roles.Should().BeEmpty();
    }

    [Fact]
    public void TryExtractFirstSpIdAndAppRoles_SpWithNoAppRoles_ReturnsIdAndEmptyMap()
    {
        var json = "{\"value\":[{\"id\":\"" + ResourceSpId + "\",\"appRoles\":[]}]}";
        var (spId, roles) = AzRestS2SRunner.TryExtractFirstSpIdAndAppRoles(json);
        spId.Should().Be(ResourceSpId);
        roles.Should().BeEmpty();
    }

    private static ResourcePermissionSpec ObsSpec() =>
        new(ObsAppId,
            "Observability API",
            Scopes: Array.Empty<string>(),
            SetInheritable: false,
            AppRoleScopes: new[] { OtelWriteRole });

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static string ResourceSpWithRoleJson(bool publishRole) =>
        publishRole
            ? "{\"value\":[{\"id\":\"" + ResourceSpId + "\",\"appRoles\":[{\"id\":\"" + OtelWriteRoleId + "\",\"value\":\"" + OtelWriteRole + "\"}]}]}"
            : "{\"value\":[{\"id\":\"" + ResourceSpId + "\",\"appRoles\":[]}]}";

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
