// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using System.Text.Json;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Services;

/// <summary>
/// Unit tests for ClientAppValidator service.
/// Tests validation logic for client app existence, permissions, and admin consent.
/// Uses GraphApiService mocks (via NSubstitute virtual method substitution) for direct HTTP calls
/// — no az-subprocess spawning.
/// </summary>
public class ClientAppValidatorTests
{
    private readonly ILogger<ClientAppValidator> _logger;
    private readonly GraphApiService _graphApiService;
    private readonly ClientAppValidator _validator;

    private const string ValidClientAppId = "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6";

    // The well-known Microsoft app ID is the only trigger for the non-mutating first-party path.
    private const string FirstPartyClientAppId = AuthenticationConstants.WellKnownClientAppId;
    private const string ValidTenantId = "12345678-1234-1234-1234-123456789012";
    private const string InvalidGuid = "not-a-guid";
    private const string AppObjId = "11111111-2222-3333-4444-555555555555";
    private const string SpObjId = "sp-object-id-123";

    // Stable test GUIDs for required permissions — must match between SetupPermissionResolution
    // and SetupAppInfoWithAllPermissions so the validation resolves all permissions as present.
    private const string AgentBlueprintReadWriteAllId = "aaaa0002-0000-0000-0000-000000000000";
    private const string AgentBlueprintPrincipalCreateId = "aaaa0003-0000-0000-0000-000000000000";
    private const string UserReadId = "aaaa0008-0000-0000-0000-000000000000";
    private const string AgentRegistrationReadWriteAllId = "aaaa000a-0000-0000-0000-000000000000";
    private const string ApplicationReadAllId = "aaaa000b-0000-0000-0000-000000000000";

    // Separate SP object ID used only by the consent-grant path (GetConsentedPermissionsAsync)
    // so it does not conflict with SetupAdminConsentSp / SetupAdminConsentGrantsEmpty.
    private const string ConsentSpObjId = "consent-check-sp-id-999";

    public ClientAppValidatorTests()
    {
        _logger = Substitute.For<ILogger<ClientAppValidator>>();

        // Use Substitute.For<> (full mock) so unmatched GraphGetAsync calls return
        // Task.FromResult<JsonDocument?>(null) — the null path in ClientAppValidator is
        // always a graceful "best-effort check" or early return, never an exception.
        var executorLogger = Substitute.For<ILogger<CommandExecutor>>();
        var executor = Substitute.For<CommandExecutor>(executorLogger);
        var graphServiceLogger = Substitute.For<ILogger<GraphApiService>>();
        _graphApiService = Substitute.For<GraphApiService>(graphServiceLogger, executor);
        ForwardAmbientCallsToExistingSubstitutions(_graphApiService);

        _validator = new ClientAppValidator(_logger, _graphApiService);
    }

    private static void ForwardAmbientCallsToExistingSubstitutions(GraphApiService graphApiService)
    {
        graphApiService.GraphGetAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IEnumerable<string>?>(),
                GraphAuthenticationMode.Ambient)
            .Returns(callInfo => graphApiService.GraphGetAsync(
                callInfo.ArgAt<string>(0),
                callInfo.ArgAt<string>(1),
                callInfo.ArgAt<CancellationToken>(2),
                callInfo.ArgAt<IEnumerable<string>?>(3)));

        graphApiService.GraphPatchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IEnumerable<string>?>(),
                GraphAuthenticationMode.Ambient)
            .Returns(callInfo => graphApiService.GraphPatchAsync(
                callInfo.ArgAt<string>(0),
                callInfo.ArgAt<string>(1),
                callInfo.ArgAt<object>(2),
                callInfo.ArgAt<CancellationToken>(3),
                callInfo.ArgAt<IEnumerable<string>?>(4)));

        graphApiService.GraphGetWithResponseAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>(),
                GraphAuthenticationMode.Ambient)
            .Returns(callInfo => graphApiService.GraphGetWithResponseAsync(
                callInfo.ArgAt<string>(0),
                callInfo.ArgAt<string>(1),
                callInfo.ArgAt<bool>(2),
                callInfo.ArgAt<IEnumerable<string>?>(3),
                callInfo.ArgAt<CancellationToken>(4),
                GraphAuthenticationMode.ResolvedClientApp));
    }

    #region Constructor Tests

    [Fact]
    public void Constructor_WithNullLogger_ThrowsArgumentNullException()
    {
        var exception = Assert.Throws<ArgumentNullException>(() =>
            new ClientAppValidator(null!, _graphApiService));

        exception.ParamName.Should().Be("logger");
    }

    [Fact]
    public void Constructor_WithNullGraphApiService_ThrowsArgumentNullException()
    {
        var exception = Assert.Throws<ArgumentNullException>(() =>
            new ClientAppValidator(_logger, null!));

        exception.ParamName.Should().Be("graphApiService");
    }

    #endregion

    #region EnsureValidClientAppAsync - Input Validation Tests

    [Fact]
    public async Task EnsureValidClientAppAsync_WithNullClientAppId_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            _validator.EnsureValidClientAppAsync(null!, ValidTenantId));
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WithEmptyClientAppId_ThrowsArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _validator.EnsureValidClientAppAsync(string.Empty, ValidTenantId));
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WithInvalidClientAppIdFormat_ThrowsClientAppValidationException()
    {
        await Assert.ThrowsAsync<ClientAppValidationException>(async () =>
            await _validator.EnsureValidClientAppAsync(InvalidGuid, ValidTenantId));
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WithInvalidTenantIdFormat_ThrowsClientAppValidationException()
    {
        await Assert.ThrowsAsync<ClientAppValidationException>(async () =>
            await _validator.EnsureValidClientAppAsync(ValidClientAppId, InvalidGuid));
    }

    #endregion

    #region EnsureValidClientAppAsync - App Existence Tests

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenAppDoesNotExist_ThrowsClientAppValidationException()
    {
        SetupAppInfoGetEmpty();

        await Assert.ThrowsAsync<ClientAppValidationException>(async () =>
            await _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenGraphQueryFails_ThrowsClientAppValidationException()
    {
        // Simulate a 401 on both the first attempt and the retry after cache invalidation.
        // Only a repeated 401 is diagnosed as revocation; operational failures stay inconclusive.
        _graphApiService.GraphGetWithResponseAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("displayName")),
            Arg.Any<bool>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new GraphApiService.GraphResponse
            {
                IsSuccess = false,
                StatusCode = 401,
                ReasonPhrase = "Unauthorized"
            }));

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.ErrorCode.Should().Be(ErrorCodes.ClientAppValidationFailed);
        exception.IssueDescription.Should().Contain("revoked",
            because: "a persistent 401 from Graph indicates a CAE token revocation, not a transient error");
    }

    #endregion

    #region EnsureValidClientAppAsync - Permission Validation Tests

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenAppHasNoRequiredResourceAccess_ThrowsMissingPermissions()
    {
        // requiredResourceAccess: null → all permissions reported as missing
        SetupAppInfoGet(ValidClientAppId, requiredResourceAccess: "null");
        SetupPermissionResolution();

        await Assert.ThrowsAsync<ClientAppValidationException>(async () =>
            await _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenAppMissingGraphPermissions_ThrowsClientAppValidationException()
    {
        var requiredResourceAccess = """
        [
            {
                "resourceAppId": "some-other-app-id",
                "resourceAccess": []
            }
        ]
        """;

        SetupAppInfoGet(ValidClientAppId, requiredResourceAccess: requiredResourceAccess);
        SetupPermissionResolution();

        await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenAppMissingSomePermissions_ThrowsClientAppValidationException()
    {
        // Only AgentIdentityBlueprint.ReadWrite.All present — missing the other required permissions
        var requiredResourceAccess = $$"""
        [
            {
                "resourceAppId": "{{AuthenticationConstants.MicrosoftGraphResourceAppId}}",
                "resourceAccess": [
                    {"id": "{{AgentBlueprintReadWriteAllId}}", "type": "Scope"}
                ]
            }
        ]
        """;

        SetupAppInfoGet(ValidClientAppId, requiredResourceAccess: requiredResourceAccess);
        SetupPermissionResolution();

        await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenMissingAgentRegistrationPermission_ThrowsNamingThatPermission()
    {
        // App has all permissions except AgentRegistration.ReadWrite.All
        var requiredResourceAccess = $$"""
        [
            {
                "resourceAppId": "{{AuthenticationConstants.MicrosoftGraphResourceAppId}}",
                "resourceAccess": [
                    {"id": "{{AgentBlueprintReadWriteAllId}}", "type": "Scope"},
                    {"id": "{{AgentBlueprintPrincipalCreateId}}", "type": "Scope"},
                    {"id": "{{ApplicationReadAllId}}", "type": "Scope"},
                    {"id": "{{UserReadId}}", "type": "Scope"}
                ]
            }
        ]
        """;

        SetupAppInfoGet(ValidClientAppId, requiredResourceAccess: requiredResourceAccess);
        SetupPermissionResolution();
        SetupConsentGrantForAgentIdentityCreate();

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.ErrorCode.Should().Be(ErrorCodes.ClientAppValidationFailed);
        exception.ErrorDetails.Should().Contain(d => d.Contains("AgentRegistration.ReadWrite.All"),
            because: "the missing permission must be identified by name in the error details");
    }

    #endregion

    #region EnsureValidClientAppAsync - Success Tests

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenAllValidationsPass_DoesNotThrow()
    {
        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();
        // Admin consent: SP query returns null (unmatched) → best-effort returns true
        // Redirect URIs / public client flows: null → silent skip — no exception

        await _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId);
    }

    #endregion

    #region EnsureValidClientAppAsync - First-Party App Tests

    private static string BuildTokenWithScopes(params string[] scopes)
    {
        var header = Base64UrlEncode("""{"alg":"none","typ":"JWT"}""");
        var payload = Base64UrlEncode($$"""{"scp":"{{string.Join(' ', scopes)}}"}""");
        return $"{header}.{payload}.sig";
    }

    private static string Base64UrlEncode(string json)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static IEnumerable<object[]> UnreadableScopeClaimTokens()
    {
        var header = Base64UrlEncode("""{"alg":"none","typ":"JWT"}""");
        yield return new object[] { $"{header}.%%%.sig", "invalid Base64Url" };
        yield return new object[] { $"{header}.{Base64UrlEncode("not-json")}.sig", "not valid JSON" };
        yield return new object[]
        {
            $"{header}.{Base64UrlEncode("""{"scp":["User.Read"]}""")}.sig",
            "'scp' claim is not a string"
        };
    }

    private void SetupFirstPartyServicePrincipalLookup(
        string clientAppId = FirstPartyClientAppId,
        string? servicePrincipalId = SpObjId)
    {
        _graphApiService.LookupServicePrincipalByAppIdWithResponseAsync(
                ValidTenantId,
                clientAppId,
                Arg.Any<CancellationToken>(),
                GraphAuthenticationMode.ResolvedClientApp)
            .Returns(new GraphApiService.ServicePrincipalLookupResult
            {
                IsSuccess = true,
                ServicePrincipalId = servicePrincipalId,
                StatusCode = 200
            });
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_FirstParty_WhenServicePrincipalMissing_ThrowsAppNotFound()
    {
        SetupFirstPartyServicePrincipalLookup(servicePrincipalId: null);

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(FirstPartyClientAppId, ValidTenantId));

        exception.IssueDescription.Should().Contain("not found",
            because: "a missing first-party service principal must surface the same AppNotFound failure as a missing custom app");

        // The identity must be resolved via /servicePrincipals — /applications must never be queried
        // in first-party mode, since a customer tenant may have no local application object.
        await _graphApiService.Received(1).LookupServicePrincipalByAppIdWithResponseAsync(
            ValidTenantId,
            FirstPartyClientAppId,
            Arg.Any<CancellationToken>(),
            GraphAuthenticationMode.ResolvedClientApp);
        await _graphApiService.DidNotReceive().ApplicationExistsByAppIdAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_FirstParty_WhenServicePrincipalLookupThrows_PreservesFirstPartyGuidance()
    {
        _graphApiService.LookupServicePrincipalByAppIdWithResponseAsync(
                ValidTenantId,
                FirstPartyClientAppId,
                Arg.Any<CancellationToken>(),
                GraphAuthenticationMode.ResolvedClientApp)
            .Returns(Task.FromException<GraphApiService.ServicePrincipalLookupResult>(
                new HttpRequestException("service-principal lookup unavailable")));

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(
                FirstPartyClientAppId, ValidTenantId));

        exception.IssueDescription.Should().Contain("service principal",
            because: "a Graph lookup failure must remain distinguishable from a missing service principal");
        exception.ErrorDetails.Should().Contain(
            detail => detail.Contains("lookup unavailable", StringComparison.Ordinal),
            because: "the underlying Graph failure must remain visible for diagnosis");
        exception.MitigationSteps.Should().NotContain(
            step => step.Contains("App registrations", StringComparison.OrdinalIgnoreCase),
            because: "lookup failures must never direct customers to modify Microsoft's application registration");
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_FirstParty_WhenServicePrincipalLookupReturnsHttpFailure_ReportsLookupFailure()
    {
        _graphApiService.LookupServicePrincipalByAppIdWithResponseAsync(
                ValidTenantId,
                FirstPartyClientAppId,
                Arg.Any<CancellationToken>(),
                GraphAuthenticationMode.ResolvedClientApp)
            .Returns(new GraphApiService.ServicePrincipalLookupResult
            {
                IsSuccess = false,
                StatusCode = 403,
                FailureReason = "Microsoft Graph service-principal lookup failed: HTTP 403 Forbidden."
            });

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(
                FirstPartyClientAppId, ValidTenantId));

        exception.IssueDescription.Should().Contain("Unable to verify",
            because: "an HTTP failure must remain distinguishable from a successful lookup with no matching service principal");
        exception.IssueDescription.Should().NotContain("not found",
            because: "an authorization or transport failure must not be misreported as confirmed service-principal absence");
        exception.ErrorDetails.Should().Contain(
            detail => detail.Contains("HTTP 403", StringComparison.Ordinal),
            because: "operators need the Graph status to diagnose authorization failures");
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_FirstParty_WhenTokenHasAllRequiredScopes_DoesNotThrowOrMutate()
    {
        SetupFirstPartyServicePrincipalLookup();

        var token = BuildTokenWithScopes(AuthenticationConstants.RequiredClientAppPermissions);
        _graphApiService.GetClientAppAccessTokenAsync(
            ValidTenantId, FirstPartyClientAppId, Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(token));

        await _validator.EnsureValidClientAppAsync(FirstPartyClientAppId, ValidTenantId);

        // No app-registration mutation of any kind must be attempted on a first-party application.
        await _graphApiService.DidNotReceive().GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>());
        await _graphApiService.DidNotReceive().GraphPostAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>());
        // A tenant-local oauth2PermissionGrant must not be required when the token itself proves authorization.
        await _graphApiService.DidNotReceive().GraphGetAsync(
            Arg.Any<string>(), Arg.Is<string>(p => p.Contains("oauth2PermissionGrants")), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>());
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_FirstParty_RequestsBlueprintAndRegistrationScopesSeparately()
    {
        SetupFirstPartyServicePrincipalLookup();

        var requestedScopeSets = new List<string[]>();
        _graphApiService.GetClientAppAccessTokenAsync(
            ValidTenantId, FirstPartyClientAppId, Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var scopes = callInfo.ArgAt<IEnumerable<string>>(2).ToArray();
                requestedScopeSets.Add(scopes);
                return Task.FromResult<string?>(BuildTokenWithScopes(scopes));
            });

        await _validator.EnsureValidClientAppAsync(
            FirstPartyClientAppId, ValidTenantId);

        requestedScopeSets.Should().HaveCount(2,
            because: "the registration scope must be acquired separately so Entra can return a token whose scp claim identifies authorization for each operation group");
        requestedScopeSets.Single(scopes =>
                !scopes.Contains(AuthenticationConstants.AgentRegistrationReadWriteAllScope))
            .Should().BeEquivalentTo(
                AuthenticationConstants.BlueprintOperationScopes,
            because: "every blueprint-operation scope must be validated from the token scp claim");
        requestedScopeSets.Single(scopes =>
                scopes.Contains(AuthenticationConstants.AgentRegistrationReadWriteAllScope))
            .Should().Equal(
                [AuthenticationConstants.AgentRegistrationReadWriteAllScope],
            because: "AgentRegistration.ReadWrite.All must be validated without combining it with blueprint scopes");
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_FirstParty_WhenTokenMissingARequiredScope_ThrowsMissingPermissionsNamingIt()
    {
        SetupFirstPartyServicePrincipalLookup();

        var grantedScopes = AuthenticationConstants.RequiredClientAppPermissions
            .Where(s => s != "User.Read")
            .ToArray();
        var token = BuildTokenWithScopes(grantedScopes);
        _graphApiService.GetClientAppAccessTokenAsync(
            ValidTenantId, FirstPartyClientAppId, Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(token));

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(FirstPartyClientAppId, ValidTenantId));

        exception.ErrorDetails.Should().Contain(d => d.Contains("User.Read"),
            because: "every required scope must be checked individually so the operator knows exactly which scope the token is missing");
        exception.MitigationSteps.Should().NotContain(
            step => step.Contains("App registrations", StringComparison.OrdinalIgnoreCase),
            because: "customers must not be told to modify Microsoft's first-party app registration");
        exception.MitigationSteps.Should().Contain(
            step => step.Contains("enterprise application", StringComparison.OrdinalIgnoreCase),
            because: "first-party authorization failures must direct tenant administrators to the enterprise application");
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_FirstParty_WhenTokenAcquisitionFails_ThrowsClearValidationFailure()
    {
        SetupFirstPartyServicePrincipalLookup();

        _graphApiService.GetClientAppAccessTokenAsync(
            ValidTenantId, FirstPartyClientAppId, Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(FirstPartyClientAppId, ValidTenantId));

        exception.IssueDescription.Should().Contain("access token",
            because: "a failed token acquisition must surface a clear, explicit failure rather than being silently swallowed as \'missing permissions\'");
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_FirstParty_WhenTokenAcquisitionThrows_SurfacesActionableFailure()
    {
        SetupFirstPartyServicePrincipalLookup();
        _graphApiService.GetClientAppAccessTokenAsync(
            ValidTenantId, FirstPartyClientAppId, Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<string?>(
                new InvalidOperationException("interactive acquisition denied")));

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(
                FirstPartyClientAppId, ValidTenantId));

        exception.ErrorDetails.Should().Contain(
            detail => detail.Contains("interactive acquisition denied", StringComparison.Ordinal),
            because: "token acquisition exceptions must remain visible as explicit validation failures");
        exception.MitigationSteps.Should().NotContain(
            step => step.Contains("App registrations", StringComparison.OrdinalIgnoreCase),
            because: "a first-party token failure must never recommend changing Microsoft's application registration");
    }

    [Theory]
    [MemberData(nameof(UnreadableScopeClaimTokens))]
    public async Task EnsureValidClientAppAsync_FirstParty_WhenTokenScopeClaimCannotBeDecoded_ReportsAuthorizationFailure(
        string token,
        string expectedReason)
    {
        SetupFirstPartyServicePrincipalLookup();
        _graphApiService.GetClientAppAccessTokenAsync(
                ValidTenantId, FirstPartyClientAppId,
                Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(token));

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(
                FirstPartyClientAppId, ValidTenantId));

        exception.IssueDescription.Should().Contain("access token",
            because: "an unreadable token must be reported as an authorization-validation failure");
        exception.ErrorDetails.Should().Contain(
            detail => detail.Contains(expectedReason, StringComparison.Ordinal),
            because: "the operator must be able to distinguish malformed token data from genuinely missing delegated scopes");
        exception.ErrorDetails.Should().NotContain(
            detail => detail.Contains("Missing scopes", StringComparison.Ordinal),
            because: "missing-scope guidance is valid only after a string scp claim was decoded successfully");
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WellKnownId_SkipsCustomAppMutationPath()
    {
        SetupFirstPartyServicePrincipalLookup(AuthenticationConstants.WellKnownClientAppId);
        _graphApiService.GetClientAppAccessTokenAsync(
            ValidTenantId, AuthenticationConstants.WellKnownClientAppId,
            Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var scopes = callInfo.ArgAt<IEnumerable<string>>(2).ToArray();
                return Task.FromResult<string?>(BuildTokenWithScopes(scopes));
            });

        await _validator.EnsureValidClientAppAsync(
            AuthenticationConstants.WellKnownClientAppId, ValidTenantId);

        var mutationCalls = _graphApiService.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name is nameof(GraphApiService.GraphPatchAsync) or nameof(GraphApiService.GraphPostAsync))
            .ToList();
        mutationCalls.Should().BeEmpty(
            because: "the well-known Microsoft application ID alone must select the non-mutating validation path");
    }

    [Fact]
    public async Task GetUnconsentedRequiredPermissionsAsync_FirstParty_ReturnsEmptyWithoutQueryingGrants()
    {
        var result = await _validator.GetUnconsentedRequiredPermissionsAsync(
            AuthenticationConstants.WellKnownClientAppId, ValidTenantId);

        result.Should().BeEmpty(
            because: "the acquired token scp claim, not a tenant-local oauth2PermissionGrant, proves first-party authorization");
        _graphApiService.ReceivedCalls().Should().BeEmpty(
            because: "first-party preauthorization must not trigger any tenant grant or service-principal query");
    }

    [Fact]
    public async Task GrantConsentForPermissionsAsync_FirstParty_ThrowsWithoutPatchingGrant()
    {
        Func<Task> act = async () => await _validator.GrantConsentForPermissionsAsync(
            AuthenticationConstants.WellKnownClientAppId, ["User.Read"], ValidTenantId);

        await act.Should().ThrowAsync<InvalidOperationException>(
            because: "tenant-local consent configuration must never be mutated for Microsoft's first-party application");
        var mutationCalls = _graphApiService.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name is nameof(GraphApiService.GraphPatchAsync) or nameof(GraphApiService.GraphPostAsync))
            .ToList();
        mutationCalls.Should().BeEmpty(
            because: "rejecting the operation must happen before any Graph consent mutation");
    }

    [Fact]
    public async Task EnsureRedirectUrisAsync_FirstParty_ReturnsWithoutReadingOrPatchingApplication()
    {
        await _validator.EnsureRedirectUrisAsync(
            AuthenticationConstants.WellKnownClientAppId, ValidTenantId);

        _graphApiService.ReceivedCalls().Should().BeEmpty(
            because: "customers cannot read or modify redirect URIs on Microsoft's first-party application object");
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_CustomApp_PreservesValidationAndRepairPath()
    {
        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();

        await _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId);

        await _graphApiService.Received().GraphGetWithResponseAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("displayName")),
            Arg.Any<bool>(),
            Arg.Is<IEnumerable<string>?>(scopes => scopes == null),
            Arg.Any<CancellationToken>(),
            GraphAuthenticationMode.Ambient);
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_CustomAppMetadataLookup_UsesAmbientWithoutCustomApplicationReadAll()
    {
        SetupAppInfoGetEmpty();

        await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        await _graphApiService.Received(1).GraphGetWithResponseAsync(
            ValidTenantId,
            Arg.Is<string>(path => path.Contains("/applications", StringComparison.Ordinal)),
            false,
            Arg.Is<IEnumerable<string>?>(scopes => scopes == null),
            Arg.Any<CancellationToken>(),
            GraphAuthenticationMode.Ambient);
        await _graphApiService.DidNotReceive().GraphGetWithResponseAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Is<IEnumerable<string>?>(scopes =>
                scopes != null &&
                scopes.Contains(AuthenticationConstants.ApplicationReadAllScope)),
            Arg.Any<CancellationToken>(),
            GraphAuthenticationMode.ResolvedClientApp);
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenAmbientMetadataLookupIsForbidden_DoesNotReportAppAbsent()
    {
        _graphApiService.GraphGetWithResponseAsync(
                ValidTenantId,
                Arg.Is<string>(path => path.Contains("/applications", StringComparison.Ordinal)),
                false,
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>(),
                GraphAuthenticationMode.Ambient)
            .Returns(new GraphApiService.GraphResponse
            {
                IsSuccess = false,
                StatusCode = 403,
                ReasonPhrase = "Forbidden"
            });

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.IssueDescription.Should().Contain("Unable to verify",
            because: "an authorization failure is inconclusive and must not be misreported as confirmed application absence");
        exception.IssueDescription.Should().NotContain("not found",
            because: "HTTP 403 proves only that metadata could not be read, not that the application is absent");
        exception.ErrorDetails.Should().Contain(
            detail => detail.Contains("HTTP 403", StringComparison.Ordinal),
            because: "operators need the Graph status to diagnose ambient identity authorization");
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenRefreshRetryHasOperationalFailure_DoesNotReportTokenRevoked()
    {
        _graphApiService.GraphGetWithResponseAsync(
                ValidTenantId,
                Arg.Is<string>(path => path.Contains("/applications", StringComparison.Ordinal)),
                Arg.Any<bool>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>(),
                GraphAuthenticationMode.Ambient)
            .Returns(
                new GraphApiService.GraphResponse
                {
                    IsSuccess = false,
                    StatusCode = 401,
                    ReasonPhrase = "Unauthorized"
                },
                new GraphApiService.GraphResponse
                {
                    IsSuccess = false,
                    StatusCode = 503,
                    ReasonPhrase = "Service Unavailable"
                });

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.IssueDescription.Should().Contain("Unable to verify",
            because: "a service failure after refresh is operationally inconclusive rather than proof of token revocation");
        exception.IssueDescription.Should().NotContain("revoked",
            because: "only a repeated HTTP 401 can establish the token-revocation diagnosis");
        exception.ErrorDetails.Should().Contain(
            detail => detail.Contains("HTTP 503", StringComparison.Ordinal),
            because: "the final Graph status must be preserved for incident diagnosis");
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenSuccessfulMetadataLookupHasNoJson_DoesNotReportAppAbsent()
    {
        _graphApiService.GraphGetWithResponseAsync(
                ValidTenantId,
                Arg.Is<string>(path => path.Contains("/applications", StringComparison.Ordinal)),
                false,
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>(),
                GraphAuthenticationMode.Ambient)
            .Returns(new GraphApiService.GraphResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                Json = null
            });

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.IssueDescription.Should().Contain("Unable to verify",
            because: "an empty successful response is inconclusive rather than proof that the application is absent");
        exception.IssueDescription.Should().NotContain("not found",
            because: "application absence requires a valid empty Graph value array");
        exception.ErrorDetails.Should().Contain(
            detail => detail.Contains("empty response body", StringComparison.Ordinal),
            because: "the protocol failure should remain actionable for operators");
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenSuccessfulMetadataLookupHasInvalidSchema_DoesNotReportAppAbsent()
    {
        _graphApiService.GraphGetWithResponseAsync(
                ValidTenantId,
                Arg.Is<string>(path => path.Contains("/applications", StringComparison.Ordinal)),
                false,
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>(),
                GraphAuthenticationMode.Ambient)
            .Returns(new GraphApiService.GraphResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                Json = JsonDocument.Parse("""{"unexpected":[]}""")
            });

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.IssueDescription.Should().Contain("Unable to verify",
            because: "a malformed Graph payload cannot establish whether the application exists");
        exception.IssueDescription.Should().NotContain("not found",
            because: "application absence requires a valid empty Graph value array");
        exception.ErrorDetails.Should().Contain(
            detail => detail.Contains("invalid response", StringComparison.Ordinal),
            because: "the unexpected Graph schema should be explicit in diagnostics");
    }

    [Theory]
    [InlineData("""{"value":[{}]}""")]
    [InlineData("""{"value":[{"id":null,"appId":"a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6"}]}""")]
    [InlineData("""{"value":[{"id":"11111111-2222-3333-4444-555555555555","appId":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"}]}""")]
    public async Task EnsureValidClientAppAsync_WhenMetadataApplicationRecordIsInvalid_DoesNotProceed(
        string responseJson)
    {
        _graphApiService.GraphGetWithResponseAsync(
                ValidTenantId,
                Arg.Is<string>(path => path.Contains("/applications", StringComparison.Ordinal)),
                false,
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>(),
                GraphAuthenticationMode.Ambient)
            .Returns(new GraphApiService.GraphResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                Json = JsonDocument.Parse(responseJson)
            });

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.IssueDescription.Should().Contain("Unable to verify",
            because: "an invalid application record cannot establish the identity of the registration being validated");
        exception.ErrorDetails.Should().Contain(
            detail => detail.Contains("invalid application record", StringComparison.Ordinal),
            because: "malformed or mismatched Graph records must be diagnosed before validation or repair continues");
        await _graphApiService.DidNotReceiveWithAnyArgs().GraphPatchAsync(
            default!, default!, default!, default, default, default);
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_CustomRegistrationReadsAndRepairs_UseAmbientAuthentication()
    {
        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();
        SetupRedirectUrisGet($$"""
        {
            "value": [{
                "id": "{{AppObjId}}",
                "publicClient": { "redirectUris": [] }
            }]
        }
        """);
        SetupPublicClientFlowsGet(enabled: false);

        var noWidsJson = $$"""{"value":[{"id":"{{AppObjId}}","optionalClaims":null}]}""";
        _graphApiService.GraphGetAsync(
                Arg.Any<string>(),
                Arg.Is<string>(path => path.Contains("optionalClaims", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>(),
                Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(noWidsJson)));
        _graphApiService.GraphPatchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IEnumerable<string>?>())
            .Returns(true);

        await _validator.EnsureValidClientAppAsync(
            ValidClientAppId,
            ValidTenantId,
            skipConfirmation: true);

        await _graphApiService.Received().GraphGetAsync(
            ValidTenantId,
            Arg.Is<string>(path => path.Contains("publicClient", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(),
            GraphAuthenticationMode.Ambient);
        await _graphApiService.Received().GraphGetAsync(
            ValidTenantId,
            Arg.Is<string>(path => path.Contains("isFallbackPublicClient", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(),
            GraphAuthenticationMode.Ambient);
        await _graphApiService.Received().GraphGetAsync(
            ValidTenantId,
            Arg.Is<string>(path => path.Contains("optionalClaims", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(),
            GraphAuthenticationMode.Ambient);

        await _graphApiService.Received().GraphPatchAsync(
            ValidTenantId,
            Arg.Is<string>(path => path.Contains($"/applications/{AppObjId}", StringComparison.Ordinal)),
            Arg.Is<object>(payload => JsonSerializer.Serialize(payload).Contains("\"publicClient\"", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(),
            GraphAuthenticationMode.Ambient);
        await _graphApiService.Received().GraphPatchAsync(
            ValidTenantId,
            Arg.Is<string>(path => path.Contains($"/applications/{AppObjId}", StringComparison.Ordinal)),
            Arg.Is<object>(payload => JsonSerializer.Serialize(payload).Contains("\"isFallbackPublicClient\"", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(),
            GraphAuthenticationMode.Ambient);
        await _graphApiService.Received().GraphPatchAsync(
            ValidTenantId,
            Arg.Is<string>(path => path.Contains($"/applications/{AppObjId}", StringComparison.Ordinal)),
            Arg.Is<object>(payload => JsonSerializer.Serialize(payload).Contains("\"optionalClaims\"", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(),
            GraphAuthenticationMode.Ambient);
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_ConsentGrantReadAndUpgrade_UseAmbientAuthentication()
    {
        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();

        var servicePrincipalJson = $$"""{"value":[{"id":"{{SpObjId}}","appId":"{{ValidClientAppId}}"}]}""";
        _graphApiService.GraphGetAsync(
                Arg.Any<string>(),
                Arg.Is<string>(path => path.Contains("servicePrincipals", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>(),
                Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(servicePrincipalJson)));

        var allRequiredScopes = string.Join(' ', AuthenticationConstants.RequiredClientAppPermissions);
        var principalGrantJson = $$"""
        {"value":[{"id":"grant-id-123","clientId":"{{SpObjId}}","consentType":"Principal","scope":"{{allRequiredScopes}}"}]}
        """;
        var allPrincipalsGrantJson = $$"""
        {"value":[{"id":"grant-id-123","clientId":"{{SpObjId}}","consentType":"AllPrincipals","scope":"{{allRequiredScopes}}"}]}
        """;
        _graphApiService.GraphGetAsync(
                Arg.Any<string>(),
                Arg.Is<string>(path => path.Contains("oauth2PermissionGrants", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>(),
                Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(principalGrantJson)));
        _graphApiService.GraphGetWithResponseAsync(
                Arg.Any<string>(),
                Arg.Is<string>(path => path.Contains("oauth2PermissionGrants", StringComparison.Ordinal)),
                Arg.Any<bool>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new GraphApiService.GraphResponse
                {
                    IsSuccess = true,
                    StatusCode = 200,
                    Json = JsonDocument.Parse(principalGrantJson)
                },
                new GraphApiService.GraphResponse
                {
                    IsSuccess = true,
                    StatusCode = 200,
                    Json = JsonDocument.Parse(allPrincipalsGrantJson)
                });
        _graphApiService.GraphPatchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<object>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IEnumerable<string>?>())
            .Returns(true);

        var withWidsJson = $$$"""
        {"value":[{"id":"{{{AppObjId}}}","optionalClaims":{"accessToken":[{"name":"wids"}]}}]}
        """;
        _graphApiService.GraphGetAsync(
                Arg.Any<string>(),
                Arg.Is<string>(path => path.Contains("optionalClaims", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>(),
                Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(withWidsJson)));

        await _validator.EnsureValidClientAppAsync(
            ValidClientAppId,
            ValidTenantId,
            skipConfirmation: true);

        await _graphApiService.Received().GraphGetAsync(
            ValidTenantId,
            Arg.Is<string>(path => path.Contains("servicePrincipals", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(),
            GraphAuthenticationMode.Ambient);
        await _graphApiService.Received().GraphGetWithResponseAsync(
            ValidTenantId,
            Arg.Is<string>(path => path.Contains("oauth2PermissionGrants", StringComparison.Ordinal)),
            Arg.Any<bool>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>(),
            GraphAuthenticationMode.Ambient);
        await _graphApiService.Received().GraphPatchAsync(
            ValidTenantId,
            "/v1.0/oauth2PermissionGrants/grant-id-123",
            Arg.Is<object>(payload => JsonSerializer.Serialize(payload).Contains("\"AllPrincipals\"", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(),
            GraphAuthenticationMode.Ambient);
    }

    #endregion

    #region HasWidsClaimOnIssuedAccessTokenAsync Tests

    private static string BuildTokenWithPayload(string payloadJson) =>
        $"{Base64UrlEncode("""{"alg":"none","typ":"JWT"}""")}.{Base64UrlEncode(payloadJson)}.sig";

    [Fact]
    public async Task HasWidsClaimOnIssuedAccessTokenAsync_WhenTokenCarriesWids_ReturnsTrue()
    {
        _graphApiService.GetClientAppAccessTokenAsync(
                ValidTenantId, FirstPartyClientAppId, Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(
                BuildTokenWithPayload("""{"wids":["62e90394-69f5-4237-9190-012177145e10"]}""")));

        var result = await _validator.HasWidsClaimOnIssuedAccessTokenAsync(FirstPartyClientAppId, ValidTenantId);

        result.Should().BeTrue(
            because: "the claim on a token actually issued to the app is the only evidence available for an app registration the tenant cannot read");
    }

    [Fact]
    public async Task HasWidsClaimOnIssuedAccessTokenAsync_CustomApp_UsesResolvedClientAppToken()
    {
        _graphApiService.GetClientAppAccessTokenAsync(
                ValidTenantId,
                ValidClientAppId,
                Arg.Is<IEnumerable<string>>(scopes =>
                    scopes.SequenceEqual(new[] { AuthenticationConstants.UserReadScope })),
                Arg.Any<CancellationToken>())
            .Returns(BuildTokenWithPayload("""{"wids":["62e90394-69f5-4237-9190-012177145e10"]}"""));

        var result = await _validator.HasWidsClaimOnIssuedAccessTokenAsync(
            ValidClientAppId,
            ValidTenantId);

        result.Should().BeTrue(
            because: "issued-token inspection must authenticate as the resolved custom app whose optional claims are being verified");
        await _graphApiService.Received(1).GetClientAppAccessTokenAsync(
            ValidTenantId,
            ValidClientAppId,
            Arg.Is<IEnumerable<string>>(scopes =>
                scopes.SequenceEqual(new[] { AuthenticationConstants.UserReadScope })),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HasWidsClaimOnIssuedAccessTokenAsync_WhenTokenOmitsWids_ReturnsFalse()
    {
        _graphApiService.GetClientAppAccessTokenAsync(
                ValidTenantId, FirstPartyClientAppId, Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(BuildTokenWithPayload("""{"scp":"User.Read"}""")));

        var result = await _validator.HasWidsClaimOnIssuedAccessTokenAsync(FirstPartyClientAppId, ValidTenantId);

        result.Should().BeFalse(
            because: "a decodable token without the claim proves the claim is absent from issued tokens");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-jwt")]
    public async Task HasWidsClaimOnIssuedAccessTokenAsync_WhenTokenUnavailableOrUnreadable_ReturnsNull(string? token)
    {
        _graphApiService.GetClientAppAccessTokenAsync(
                ValidTenantId, FirstPartyClientAppId, Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(token));

        var result = await _validator.HasWidsClaimOnIssuedAccessTokenAsync(FirstPartyClientAppId, ValidTenantId);

        result.Should().BeNull(
            because: "an unavailable or undecodable token is inconclusive and must never be reported as a confirmed absent claim");
    }

    [Fact]
    public async Task HasWidsClaimOnIssuedAccessTokenAsync_WhenTokenAcquisitionThrows_ReturnsNull()
    {
        _graphApiService.GetClientAppAccessTokenAsync(
                ValidTenantId, FirstPartyClientAppId, Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<string?>(new InvalidOperationException("token acquisition failed")));

        var result = await _validator.HasWidsClaimOnIssuedAccessTokenAsync(FirstPartyClientAppId, ValidTenantId);

        result.Should().BeNull(
            because: "a token acquisition failure is inconclusive, not proof that the claim is missing");
    }

    [Fact]
    public async Task HasWidsClaimOnIssuedAccessTokenAsync_WhenTokenAcquisitionTimesOut_ReturnsNull()
    {
        _graphApiService.GetClientAppAccessTokenAsync(
                ValidTenantId, FirstPartyClientAppId, Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<string?>(
                new TaskCanceledException("token provider timed out")));

        var result = await _validator.HasWidsClaimOnIssuedAccessTokenAsync(
            FirstPartyClientAppId, ValidTenantId);

        result.Should().BeNull(
            because: "a provider timeout without caller cancellation is inconclusive and must not abort all requirement checks");
    }

    [Fact]
    public async Task HasWidsClaimOnIssuedAccessTokenAsync_WhenCallerCancels_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        _graphApiService.GetClientAppAccessTokenAsync(
                ValidTenantId, FirstPartyClientAppId, Arg.Any<IEnumerable<string>>(), cts.Token)
            .Returns(Task.FromException<string?>(new OperationCanceledException(cts.Token)));

        Func<Task> act = async () => await _validator.HasWidsClaimOnIssuedAccessTokenAsync(
            FirstPartyClientAppId, ValidTenantId, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>(
            because: "caller cancellation must abort the command rather than be reported as an inconclusive claim");
    }

    #endregion

    #region EnsureValidClientAppAsync - Exception Detail Tests

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenAppNotFound_ThrowsWithCorrectErrorCode()
    {
        SetupAppInfoGetEmpty();

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.ErrorCode.Should().Be(ErrorCodes.ClientAppValidationFailed);
        exception.IssueDescription.Should().Contain("not found in tenant");
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenMissingPermissions_ThrowsWithCorrectMessage()
    {
        SetupAppInfoGet(ValidClientAppId, requiredResourceAccess: "[]");
        SetupPermissionResolution();

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.ErrorCode.Should().Be(ErrorCodes.ClientAppValidationFailed);
        exception.IssueDescription.Should().Contain("missing required API permissions");
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenMissingAdminConsent_ThrowsWithCorrectMessage()
    {
        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();
        SetupAdminConsentSp(ValidClientAppId, SpObjId);
        SetupAdminConsentGrantsEmpty(SpObjId);

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.ErrorCode.Should().Be(ErrorCodes.ClientAppValidationFailed);
        exception.IssueDescription.Should().Contain("Admin consent");
    }

    #endregion

    #region EnsurePublicClientFlowsEnabledAsync Tests

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenPublicClientFlowsAlreadyEnabled_DoesNotPatchPublicClientFlows()
    {
        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();
        SetupPublicClientFlowsGet(enabled: true);
        // Redirect URIs GET returns null (unmatched) → no PATCH for redirect URIs

        await _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId);

        // Neither redirect URIs nor public client flows should issue a PATCH
        await _graphApiService.DidNotReceive().GraphPatchAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<object>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>());
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenPublicClientFlowsDisabled_PatchesPublicClientFlows()
    {
        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();
        SetupPublicClientFlowsGet(enabled: false);
        _graphApiService.GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(Task.FromResult(true));
        // Redirect URIs GET returns null (unmatched) → no separate PATCH

        await _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId);

        // Exactly one PATCH — the public client flows enable
        await _graphApiService.Received(1).GraphPatchAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains(AppObjId)),
            Arg.Any<object>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>());
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenPublicClientFlowsPatchFails_DoesNotThrow()
    {
        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();
        SetupPublicClientFlowsGet(enabled: false);
        // GraphPatchAsync returns false (default) — operation is non-fatal

        await _validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId);
    }

    #endregion

    #region Confirmation Prompt Tests

    private ClientAppValidator CreateValidatorWithConfirmation(IConfirmationProvider confirmationProvider)
    {
        var executorLogger = Substitute.For<ILogger<CommandExecutor>>();
        var executor = Substitute.For<CommandExecutor>(executorLogger);
        var graphServiceLogger = Substitute.For<ILogger<GraphApiService>>();
        var graphApiService = Substitute.For<GraphApiService>(graphServiceLogger, executor);
        ForwardAmbientCallsToExistingSubstitutions(graphApiService);

        // Wire up the same app/permission mocks used by the happy-path tests
        var requiredResourceAccess = $$"""
        [
            {
                "resourceAppId": "{{AuthenticationConstants.MicrosoftGraphResourceAppId}}",
                "resourceAccess": [
                    {"id": "{{AgentBlueprintReadWriteAllId}}", "type": "Scope"},
                    {"id": "{{AgentBlueprintPrincipalCreateId}}", "type": "Scope"},
                    {"id": "{{AgentRegistrationReadWriteAllId}}", "type": "Scope"},
                    {"id": "{{ApplicationReadAllId}}", "type": "Scope"},
                    {"id": "{{UserReadId}}", "type": "Scope"}
                ]
            }
        ]
        """;

        var appJson = $$"""
        {
            "value": [{
                "id": "{{AppObjId}}",
                "appId": "{{ValidClientAppId}}",
                "displayName": "Test App",
                "requiredResourceAccess": {{requiredResourceAccess}}
            }]
        }
        """;

        graphApiService.GraphGetWithResponseAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("displayName")),
            Arg.Any<bool>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new GraphApiService.GraphResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                Json = JsonDocument.Parse(appJson)
            }));

        var permJson = $$"""
        {
            "value": [{
                "id": "graph-sp-id-123",
                "oauth2PermissionScopes": [
                    {"id": "{{AgentBlueprintReadWriteAllId}}", "value": "AgentIdentityBlueprint.ReadWrite.All"},
                    {"id": "{{AgentRegistrationReadWriteAllId}}", "value": "AgentRegistration.ReadWrite.All"},
                    {"id": "{{ApplicationReadAllId}}", "value": "Application.Read.All"},
                    {"id": "{{UserReadId}}", "value": "User.Read"}
                ]
            }]
        }
        """;

        graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("oauth2PermissionScopes")),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(permJson)));

        return new ClientAppValidator(_logger, graphApiService, confirmationProvider);
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenUserDeclinesWithMissingPermissions_ThrowsImmediately()
    {
        var confirmationProvider = Substitute.For<IConfirmationProvider>();
        confirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(Task.FromResult(false));

        var executorLogger = Substitute.For<ILogger<CommandExecutor>>();
        var executor = Substitute.For<CommandExecutor>(executorLogger);
        var graphServiceLogger = Substitute.For<ILogger<GraphApiService>>();
        var graphApiService = Substitute.For<GraphApiService>(graphServiceLogger, executor);
        ForwardAmbientCallsToExistingSubstitutions(graphApiService);

        // App exists but has no permissions → triggers missing permissions mutation
        var appJson = $$"""
        {
            "value": [{
                "id": "{{AppObjId}}",
                "appId": "{{ValidClientAppId}}",
                "displayName": "Test App",
                "requiredResourceAccess": []
            }]
        }
        """;

        graphApiService.GraphGetWithResponseAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("displayName")),
            Arg.Any<bool>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new GraphApiService.GraphResponse
            {
                IsSuccess = true, StatusCode = 200, Json = JsonDocument.Parse(appJson)
            }));

        var permJson = $$"""
        {
            "value": [{
                "id": "graph-sp-id-123",
                "oauth2PermissionScopes": [
                    {"id": "{{AgentBlueprintReadWriteAllId}}", "value": "AgentIdentityBlueprint.ReadWrite.All"}
                ]
            }]
        }
        """;

        graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("oauth2PermissionScopes")),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(permJson)));

        graphApiService.IsCurrentUserAdminAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Cli.Models.RoleCheckResult.HasRole));

        var validator = new ClientAppValidator(_logger, graphApiService, confirmationProvider);

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.IssueDescription.Should().Contain("declined");
        exception.ErrorDetails.Should().Contain(d => d.Contains("Missing permissions"));

        // Confirm no Graph mutations were attempted after the decline
        await graphApiService.DidNotReceive().GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>());
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenUserDeclinesWithMissingRedirectUris_ThrowsImmediately()
    {
        var confirmationProvider = Substitute.For<IConfirmationProvider>();
        confirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(Task.FromResult(false));

        var validator = CreateValidatorWithConfirmation(confirmationProvider);

        // Return empty redirect URIs → triggers missing redirect URI mutation
        var redirectUriJson = $$"""
        {
            "value": [{
                "id": "{{AppObjId}}",
                "publicClient": { "redirectUris": [] }
            }]
        }
        """;

        // Wire redirect URI GET on the underlying graphApiService — re-fetch it via reflection isn't clean;
        // instead call EnsureRedirectUrisAsync indirectly via EnsureValidClientAppAsync.
        // The CreateValidatorWithConfirmation graph mock returns null for unmatched calls,
        // so set up the publicClient query on the shared _graphApiService substitute.
        _graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("publicClient") && !p.Contains("displayName")),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(redirectUriJson)));

        // Build a fresh validator wired to _graphApiService so the redirect URI mock is reachable
        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();
        _graphApiService.IsCurrentUserAdminAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Cli.Models.RoleCheckResult.HasRole));
        var validatorWithSharedGraph = new ClientAppValidator(_logger, _graphApiService, confirmationProvider);

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => validatorWithSharedGraph.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.IssueDescription.Should().Contain("declined");
        exception.ErrorDetails.Should().Contain(d => d.Contains("redirect URI"));

        await _graphApiService.DidNotReceive().GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>());
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenUserDeclinesWithPublicClientDisabled_ThrowsImmediately()
    {
        var confirmationProvider = Substitute.For<IConfirmationProvider>();
        confirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(Task.FromResult(false));

        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();
        SetupPublicClientFlowsGet(enabled: false);
        _graphApiService.IsCurrentUserAdminAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Cli.Models.RoleCheckResult.HasRole));

        var validator = new ClientAppValidator(_logger, _graphApiService, confirmationProvider);

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.IssueDescription.Should().Contain("declined");
        exception.ErrorDetails.Should().Contain(d => d.Contains("public client flows"));

        await _graphApiService.DidNotReceive().GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>());
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenUserDeclinesWithAllMutationsPending_ThrowsWithAllDetails()
    {
        var confirmationProvider = Substitute.For<IConfirmationProvider>();
        confirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(Task.FromResult(false));

        // App missing permissions
        SetupAppInfoGet(ValidClientAppId, requiredResourceAccess: "[]");
        SetupPermissionResolution();
        SetupPublicClientFlowsGet(enabled: false);

        var redirectUriJson = $$"""
        {
            "value": [{
                "id": "{{AppObjId}}",
                "publicClient": { "redirectUris": [] }
            }]
        }
        """;
        _graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("publicClient") && !p.Contains("displayName")),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(redirectUriJson)));

        _graphApiService.IsCurrentUserAdminAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Cli.Models.RoleCheckResult.HasRole));

        var validator = new ClientAppValidator(_logger, _graphApiService, confirmationProvider);

        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.IssueDescription.Should().Contain("declined");
        exception.ErrorDetails.Should().Contain(d => d.Contains("Missing permissions"));
        exception.ErrorDetails.Should().Contain(d => d.Contains("redirect URI"));
        exception.ErrorDetails.Should().Contain(d => d.Contains("public client flows"));
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenUserAcceptsConfirmation_ProceedsWithFixes()
    {
        var confirmationProvider = Substitute.For<IConfirmationProvider>();
        confirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(Task.FromResult(true));

        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();
        SetupPublicClientFlowsGet(enabled: false);
        _graphApiService.GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(Task.FromResult(true));
        _graphApiService.IsCurrentUserAdminAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Cli.Models.RoleCheckResult.HasRole));

        var validator = new ClientAppValidator(_logger, _graphApiService, confirmationProvider);

        // Should not throw — fixes were accepted and applied
        await validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId);

        await _graphApiService.Received(1).GraphPatchAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains(AppObjId)),
            Arg.Any<object>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>());
    }

    // ── Unknown-role probe tests ────────────────────────────────────────────────
    //
    // When IsCurrentUserAdminAsync returns Unknown (wids claim absent from the access token),
    // the validator falls back to using the wids PATCH itself as the admin probe:
    //   - PATCH succeeds → caller is admin → continue applying remaining fixes (no prompt)
    //   - PATCH fails to land wids → caller is non-admin → throw the existing GA-required error
    // This keeps wids-only role detection while breaking the chicken-and-egg in tenants where
    // the app was provisioned before wids was a required optional claim.

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenAdminRoleUnknownAndWidsProbeSucceeds_DoesNotPrompt()
    {
        // Arrange
        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();

        // First GET on /v1.0/applications?$select=id,optionalClaims returns "no wids" so the
        // pre-flight reports it missing. Second GET (after the PATCH) returns "wids present" so
        // TryProbeAdminViaWidsPatchAsync concludes Admin.
        var noWidsJson = $$"""{ "value": [ { "id": "{{AppObjId}}", "optionalClaims": null } ] }""";
        var withWidsJson = $$"""
        { "value": [ { "id": "{{AppObjId}}", "optionalClaims": { "accessToken": [ { "name": "wids", "essential": false, "additionalProperties": [] } ] } } ] }
        """;
        _graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("optionalClaims")),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(
                _ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(noWidsJson)),    // pre-flight read
                _ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(noWidsJson)),    // inside EnsureWids read
                _ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(withWidsJson))); // post-probe read

        _graphApiService.GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(Task.FromResult(true));

        // First call returns Unknown to exercise the probe path; subsequent calls (if any)
        // return HasRole so downstream code can verify admin authority normally.
        var adminCheckCallCount = 0;
        _graphApiService.IsCurrentUserAdminAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var result = adminCheckCallCount == 0 ? Cli.Models.RoleCheckResult.Unknown : Cli.Models.RoleCheckResult.HasRole;
                adminCheckCallCount++;
                return Task.FromResult(result);
            });

        var confirmationProvider = Substitute.For<IConfirmationProvider>();
        var validator = new ClientAppValidator(_logger, _graphApiService, confirmationProvider);

        // Act
        await validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId);

        // Assert
        // The Unknown-probe path skips the confirmation prompt — the PATCH itself proves admin authority.
        await confirmationProvider.DidNotReceive().ConfirmAsync(Arg.Any<string>());

        await _graphApiService.Received().GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>());

        // Cache must be invalidated after the successful wids PATCH (per D1) so subsequent
        // token acquisitions pick up the new claim.
        await _graphApiService.Received().ClearTokenCacheAsync();
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenAdminRoleUnknownAndWidsProbeFails_ThrowsGlobalAdministratorRequiredError()
    {
        // Arrange
        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();

        // GET always returns "no wids" — simulating a PATCH that didn't land (caller lacks
        // directory-role write authority on the app, i.e. not admin).
        var noWidsJson = $$"""{ "value": [ { "id": "{{AppObjId}}", "optionalClaims": null } ] }""";
        _graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("optionalClaims")),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(noWidsJson)));

        _graphApiService.GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(Task.FromResult(false));  // PATCH returns false — wids does not land

        _graphApiService.IsCurrentUserAdminAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Cli.Models.RoleCheckResult.Unknown));

        var confirmationProvider = Substitute.For<IConfirmationProvider>();
        var validator = new ClientAppValidator(_logger, _graphApiService, confirmationProvider);

        // Act + Assert
        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.IssueDescription.Should().Contain("Global Administrator",
            because: "when the probe cannot land wids, the validator must surface the existing non-admin error");

        // The Unknown-probe path skips the prompt whether the probe succeeds or fails.
        await confirmationProvider.DidNotReceive().ConfirmAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenAdminRoleUnknownAndProbeIsInconclusive_ThrowsGlobalAdministratorRequiredError()
    {
        // Arrange — TryProbeAdminViaWidsPatchAsync returns ProbeResult.Inconclusive only when an
        // exception escapes the helpers it calls. The internal helpers all catch internally, but
        // the probe's own LogInformation call ("Admin authority confirmed..." / "Admin authority
        // NOT confirmed...") is outside any catch, so an exception there reaches the probe's outer
        // catch (Exception) → returns Inconclusive. We use a logger that throws on those two
        // specific probe-internal messages to force the Inconclusive branch.
        //
        // Contract under test: when the probe is Inconclusive, the validator must NOT propagate a
        // wrapped "Unexpected error" exception; it must degrade gracefully and surface the same
        // Global-Administrator-required error as the NotAdmin branch (per the HIGH-1 review fix).
        var throwingLogger = new ThrowOnProbeAuthorityLogger();
        var graphApiService = BuildGraphApiServiceForProbe();

        var confirmationProvider = Substitute.For<IConfirmationProvider>();
        var validator = new ClientAppValidator(throwingLogger, graphApiService, confirmationProvider);

        // Act + Assert — must throw the validation exception, NOT a raw InvalidOperationException
        // from the logger and NOT a "Unexpected error during client app validation" wrapper.
        var exception = await Assert.ThrowsAsync<ClientAppValidationException>(
            () => validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        exception.ErrorCode.Should().Be(ErrorCodes.ClientAppValidationFailed,
            because: "Inconclusive must surface the standard validation error, not a wrapped 'unexpected error' from the probe failure");
        exception.IssueDescription.Should().Contain("Global Administrator",
            because: "Inconclusive must route to the same non-admin guidance as NotAdmin per the HIGH-1 review fix (graceful degradation)");
        exception.IssueDescription.Should().NotContain("Unexpected error",
            because: "the probe's transient failure must not be re-wrapped as a generic unexpected error — that would convert a network blip into a worse failure than the baseline Unknown path");

        throwingLogger.AdminAuthorityLogAttempted.Should().BeTrue(
            because: "the probe must reach its outer LogInformation call so that our injected exception forces the Inconclusive branch");
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenAdminRoleUnknownAndProbeIsInconclusive_DoesNotPromptUser()
    {
        // Arrange — same setup as the Inconclusive throws-correctly test. The user has already
        // been categorised as non-admin (Inconclusive → DoesNotHaveRole), so a confirmation prompt
        // would be meaningless (there is nothing for the non-admin user to confirm: the existing
        // non-admin guidance is unconditional).
        var throwingLogger = new ThrowOnProbeAuthorityLogger();
        var graphApiService = BuildGraphApiServiceForProbe();

        var confirmationProvider = Substitute.For<IConfirmationProvider>();
        var validator = new ClientAppValidator(throwingLogger, graphApiService, confirmationProvider);

        // Act
        await Assert.ThrowsAsync<ClientAppValidationException>(
            () => validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId));

        // Assert
        await confirmationProvider.DidNotReceive().ConfirmAsync(Arg.Any<string>());
    }

    /// <summary>
    /// Builds a GraphApiService substitute wired up so the Unknown-probe path is reached:
    /// app exists with all required permissions, IsCurrentUserAdminAsync returns Unknown,
    /// and the optionalClaims read reports wids missing (so needsWidsClaim=true).
    /// Used by the Inconclusive-branch tests.
    /// </summary>
    private GraphApiService BuildGraphApiServiceForProbe()
    {
        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();

        // Wids optional claim is missing — triggers the Unknown-probe path.
        var noWidsJson = $$"""{ "value": [ { "id": "{{AppObjId}}", "optionalClaims": null } ] }""";
        _graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("optionalClaims")),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(noWidsJson)));

        // PATCH succeeds (so the probe's success-path LogInformation is reached and our injected
        // logger exception fires there — exercising the Inconclusive catch). The choice of true
        // vs. false on the PATCH itself does not matter for this test, since the logger exception
        // is what forces Inconclusive, not the PATCH outcome.
        _graphApiService.GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(Task.FromResult(true));

        _graphApiService.IsCurrentUserAdminAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Cli.Models.RoleCheckResult.Unknown));

        return _graphApiService;
    }

    /// <summary>
    /// Test-only ILogger that throws on the probe-internal "Admin authority..." log messages
    /// (both "Admin authority confirmed via wids PATCH probe" and "Admin authority NOT confirmed").
    /// These two LogInformation calls sit outside any try/catch inside
    /// TryProbeAdminViaWidsPatchAsync, so throwing there is the only realistic way to force the
    /// ProbeResult.Inconclusive branch (every helper the probe calls catches exceptions internally).
    /// Other log messages pass through silently.
    /// </summary>
    private sealed class ThrowOnProbeAuthorityLogger : ILogger<ClientAppValidator>
    {
        public bool AdminAuthorityLogAttempted { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.Contains("Admin authority", StringComparison.Ordinal))
            {
                AdminAuthorityLogAttempted = true;
                throw new InvalidOperationException("simulated probe-internal logger fault");
            }
        }
    }

    [Theory]
    [InlineData("publicClient")]
    [InlineData("isFallbackPublicClient")]
    [InlineData("optionalClaims")]
    [InlineData("oauth2PermissionGrants")]
    public async Task EnsureValidClientAppAsync_CustomClient_WhenInnerCheckHitsRateLimit_PropagatesWithoutRepair(string throttledQueryFragment)
    {
        var confirmationProvider = Substitute.For<IConfirmationProvider>();
        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();

        // Keep non-throttled pre-flight checks healthy so only the targeted helper fails with a host cooldown.
        var wamBrokerUri = $"ms-appx-web://microsoft.aad.brokerplugin/{ValidClientAppId}";
        var healthyRedirectUriJson = $$"""
        {
            "value": [{
                "id": "{{AppObjId}}",
                "publicClient": {
                    "redirectUris": ["http://localhost", "http://localhost:8400/", "{{wamBrokerUri}}"]
                }
            }]
        }
        """;
        var healthyPublicClientJson = $$"""
        {
            "value": [{
                "id": "{{AppObjId}}",
                "isFallbackPublicClient": true
            }]
        }
        """;
        var healthyWidsJson = $$"""
        {
            "value": [{
                "id": "{{AppObjId}}",
                "optionalClaims": {
                    "accessToken": [{ "name": "wids", "essential": false }]
                }
            }]
        }
        """;

        _graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("publicClient", StringComparison.Ordinal) && !p.Contains("displayName", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => throttledQueryFragment == "publicClient"
                ? Task.FromException<JsonDocument?>(RateLimitExceededException.ForHostCooldown("graph.microsoft.com", TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(60)))
                : Task.FromResult<JsonDocument?>(JsonDocument.Parse(healthyRedirectUriJson)));

        _graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("isFallbackPublicClient", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => throttledQueryFragment == "isFallbackPublicClient"
                ? Task.FromException<JsonDocument?>(RateLimitExceededException.ForHostCooldown("graph.microsoft.com", TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(60)))
                : Task.FromResult<JsonDocument?>(JsonDocument.Parse(healthyPublicClientJson)));

        _graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("optionalClaims", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => throttledQueryFragment == "optionalClaims"
                ? Task.FromException<JsonDocument?>(RateLimitExceededException.ForHostCooldown("graph.microsoft.com", TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(60)))
                : Task.FromResult<JsonDocument?>(JsonDocument.Parse(healthyWidsJson)));

        if (throttledQueryFragment == "oauth2PermissionGrants")
        {
            _graphApiService.GraphGetAsync(
                Arg.Any<string>(),
                Arg.Is<string>(p => p.Contains("oauth2PermissionGrants", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>(),
                Arg.Any<IEnumerable<string>?>())
                .Returns(_ => Task.FromException<JsonDocument?>(
                    RateLimitExceededException.ForHostCooldown("graph.microsoft.com", TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(60))));
        }

        var validator = new ClientAppValidator(_logger, _graphApiService, confirmationProvider);

        var act = () => validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId);

        var ex = (await act.Should().ThrowAsync<RateLimitExceededException>(
            because: $"a host cooldown during custom-client '{throttledQueryFragment}' validation must propagate instead of reporting missing configuration")).Which;
        ex.Host.Should().Be("graph.microsoft.com");

        await confirmationProvider.DidNotReceive().ConfirmAsync(Arg.Any<string>());
        await _graphApiService.DidNotReceive().GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>());
    }

    [Fact]
    public async Task EnsureValidClientAppAsync_WhenSkipConfirmationTrue_AppliesFixesWithoutPrompting()
    {
        SetupAppInfoWithAllPermissions(ValidClientAppId);
        SetupPermissionResolution();
        SetupPublicClientFlowsGet(enabled: false);
        _graphApiService.GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(Task.FromResult(true));

        var confirmationProvider = Substitute.For<IConfirmationProvider>();
        var validator = new ClientAppValidator(_logger, _graphApiService, confirmationProvider);

        await validator.EnsureValidClientAppAsync(ValidClientAppId, ValidTenantId, skipConfirmation: true);

        // Prompt must never be shown when skipConfirmation=true
        await confirmationProvider.DidNotReceive().ConfirmAsync(Arg.Any<string>());

        // But fix must still be applied
        await _graphApiService.Received(1).GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>());
    }

    #endregion

    #region EnsureRedirectUrisAsync Tests

    [Fact]
    public async Task EnsureRedirectUrisAsync_WhenAllUrisPresent_DoesNotUpdate()
    {
        var wamBrokerUri = $"ms-appx-web://microsoft.aad.brokerplugin/{ValidClientAppId}";
        var appResponseJson = $$"""
        {
            "value": [{
                "id": "{{AppObjId}}",
                "publicClient": {
                    "redirectUris": ["http://localhost", "http://localhost:8400/", "{{wamBrokerUri}}"]
                }
            }]
        }
        """;
        SetupRedirectUrisGet(appResponseJson);

        await _validator.EnsureRedirectUrisAsync(ValidClientAppId, ValidTenantId);

        await _graphApiService.DidNotReceive().GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>());
    }

    [Fact]
    public async Task EnsureRedirectUrisAsync_WhenUrisMissing_AddsThemSuccessfully()
    {
        var appResponseJson = $$"""
        {
            "value": [{
                "id": "{{AppObjId}}",
                "publicClient": {
                    "redirectUris": ["http://localhost:8400/"]
                }
            }]
        }
        """;
        SetupRedirectUrisGet(appResponseJson);
        _graphApiService.GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(Task.FromResult(true));

        await _validator.EnsureRedirectUrisAsync(ValidClientAppId, ValidTenantId);

        await _graphApiService.Received(1).GraphPatchAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains(AppObjId)),
            Arg.Any<object>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>());
    }

    [Fact]
    public async Task EnsureRedirectUrisAsync_WhenNoRedirectUris_AddsAllRequired()
    {
        var appResponseJson = $$"""
        {
            "value": [{
                "id": "{{AppObjId}}",
                "publicClient": {
                    "redirectUris": []
                }
            }]
        }
        """;
        SetupRedirectUrisGet(appResponseJson);
        _graphApiService.GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(Task.FromResult(true));

        await _validator.EnsureRedirectUrisAsync(ValidClientAppId, ValidTenantId);

        await _graphApiService.Received(1).GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>());
    }

    [Fact]
    public async Task EnsureRedirectUrisAsync_WhenGetFails_LogsWarningAndContinues()
    {
        // GraphGetAsync returns null (unmatched default) — simulates Graph API failure

        await _validator.EnsureRedirectUrisAsync(ValidClientAppId, ValidTenantId);

        await _graphApiService.DidNotReceive().GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>());
    }

    [Fact]
    public async Task EnsureRedirectUrisAsync_WhenPatchFails_LogsWarningButDoesNotThrow()
    {
        var appResponseJson = $$"""
        {
            "value": [{
                "id": "{{AppObjId}}",
                "publicClient": {
                    "redirectUris": []
                }
            }]
        }
        """;
        SetupRedirectUrisGet(appResponseJson);
        // GraphPatchAsync returns false (default) — non-fatal

        await _validator.EnsureRedirectUrisAsync(ValidClientAppId, ValidTenantId);

        await _graphApiService.Received(1).GraphPatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
            Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>());
    }

    #endregion

    #region Helper Methods

    /// <summary>
    /// Sets up the app info GET (select includes displayName) to return an app with the given requiredResourceAccess JSON.
    /// Pass "null" to simulate a null requiredResourceAccess; pass "[]" for an empty array.
    /// </summary>
    private void SetupAppInfoGet(string appId, string requiredResourceAccess = "[]")
    {
        var json = $$"""
        {
            "value": [
                {
                    "id": "{{AppObjId}}",
                    "appId": "{{appId}}",
                    "displayName": "Test App",
                    "requiredResourceAccess": {{requiredResourceAccess}}
                }
            ]
        }
        """;

        // GetClientAppInfoAsync now calls GraphGetWithResponseAsync; GraphGetAsync is used by
        // subsequent steps (permission resolution, consent checks, redirect URIs, etc.).
        _graphApiService.GraphGetWithResponseAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("displayName")),
            Arg.Any<bool>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new GraphApiService.GraphResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                Json = JsonDocument.Parse(json)
            }));
    }

    /// <summary>
    /// Sets up the app info GET to return an empty value array (app not found).
    /// </summary>
    private void SetupAppInfoGetEmpty()
    {
        _graphApiService.GraphGetWithResponseAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("displayName")),
            Arg.Any<bool>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new GraphApiService.GraphResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                Json = JsonDocument.Parse("""{"value": []}""")
            }));
    }

    /// <summary>
    /// Sets up the app info GET with all required permissions. The 5 GUID-resolvable permissions
    /// match those returned by SetupPermissionResolution; AgentIdentity.Read.All and
    /// AgentIdentity.DeleteRestore.All are resolved via the GetConsentedPermissionsAsync fallback.
    /// </summary>
    private void SetupAppInfoWithAllPermissions(string appId)
    {
        var requiredResourceAccess = $$"""
        [
            {
                "resourceAppId": "{{AuthenticationConstants.MicrosoftGraphResourceAppId}}",
                "resourceAccess": [
                    {"id": "{{AgentBlueprintReadWriteAllId}}", "type": "Scope"},
                    {"id": "{{AgentBlueprintPrincipalCreateId}}", "type": "Scope"},
                    {"id": "{{AgentRegistrationReadWriteAllId}}", "type": "Scope"},
                    {"id": "{{ApplicationReadAllId}}", "type": "Scope"},
                    {"id": "{{UserReadId}}", "type": "Scope"}
                ]
            }
        ]
        """;

        SetupAppInfoGet(appId, requiredResourceAccess: requiredResourceAccess);
        SetupConsentGrantForAgentIdentityCreate();
    }

    /// <summary>
    /// Sets up the Microsoft Graph SP permission resolution GET (select includes oauth2PermissionScopes).
    /// Returns the 5 required permissions with GUIDs matching the test constants.
    /// </summary>
    private void SetupPermissionResolution()
    {
        var json = $$"""
        {
            "value": [
                {
                    "id": "graph-sp-id-123",
                    "oauth2PermissionScopes": [
                        {"id": "{{AgentBlueprintReadWriteAllId}}", "value": "AgentIdentityBlueprint.ReadWrite.All"},
                        {"id": "{{AgentBlueprintPrincipalCreateId}}", "value": "AgentIdentityBlueprintPrincipal.Create"},
                        {"id": "{{AgentRegistrationReadWriteAllId}}", "value": "AgentRegistration.ReadWrite.All"},
                        {"id": "{{ApplicationReadAllId}}", "value": "Application.Read.All"},
                        {"id": "{{UserReadId}}", "value": "User.Read"}
                    ]
                }
            ]
        }
        """;

        _graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("oauth2PermissionScopes")),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(json)));
    }

    /// <summary>
    /// Sets up the consent-grant fallback path for AgentIdentity.Create.All.
    /// This permission has no GUID in v1.0 oauth2PermissionScopes, so ClientAppValidator
    /// resolves it via GetConsentedPermissionsAsync (step 3.5). Uses a distinct SP object ID
    /// (ConsentSpObjId) so this mock does not interfere with SetupAdminConsentSp/SetupAdminConsentGrantsEmpty.
    /// </summary>
    private void SetupConsentGrantForAgentIdentityCreate()
    {
        // SP lookup used by GetConsentedPermissionsAsync: $select=id (no extra fields).
        // Discriminated from ValidateAdminConsentAsync ($select=id,appId) by EndsWith.
        var spJson = $$"""{"value": [{"id": "{{ConsentSpObjId}}"}]}""";
        _graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("servicePrincipals") && p.EndsWith("&$select=id")),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(spJson)));

        // Grants for ConsentSpObjId — contains all four no-GUID scopes so they are removed from missingPermissions.
        var grantsJson = """{"value": [{"scope": "AgentIdentity.Create.All AgentIdentityBlueprint.DeleteRestore.All AgentIdentity.DeleteRestore.All AgentIdentity.Read.All"}]}""";
        _graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("oauth2PermissionGrants") && p.Contains(ConsentSpObjId)),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(grantsJson)));
        // Also mock GraphGetWithResponseAsync for the same grants endpoint — production code now
        // uses this method to detect 403 (caller lacks DelegatedPermissionGrant.Read.All) without
        // burying the status code. Returning a 200 with parsed JSON preserves the original
        // consent-resolution behavior these tests rely on.
        _graphApiService.GraphGetWithResponseAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("oauth2PermissionGrants") && p.Contains(ConsentSpObjId)),
            Arg.Any<bool>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new GraphApiService.GraphResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                Json = JsonDocument.Parse(grantsJson)
            }));
    }

    /// <summary>
    /// Sets up the admin consent SP GET (select includes id,appId — used by ValidateAdminConsentAsync).
    /// </summary>
    private void SetupAdminConsentSp(string clientAppId, string spObjectId)
    {
        var json = $$"""
        {
            "value": [
                {
                    "id": "{{spObjectId}}",
                    "appId": "{{clientAppId}}"
                }
            ]
        }
        """;

        _graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("servicePrincipals") && p.Contains("id,appId")),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(json)));
    }

    /// <summary>
    /// Sets up the oauth2PermissionGrants GET for a given SP object ID to return no grants.
    /// </summary>
    private void SetupAdminConsentGrantsEmpty(string spObjectId)
    {
        _graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("oauth2PermissionGrants") && p.Contains(spObjectId)),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse("""{"value": []}""")));
        // Mirror for GraphGetWithResponseAsync (used by GetConsentedPermissionsAsync to detect 403).
        _graphApiService.GraphGetWithResponseAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("oauth2PermissionGrants") && p.Contains(spObjectId)),
            Arg.Any<bool>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new GraphApiService.GraphResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                Json = JsonDocument.Parse("""{"value": []}""")
            }));
    }

    /// <summary>
    /// Sets up the redirect URIs GET (select includes publicClient).
    /// </summary>
    private void SetupRedirectUrisGet(string appResponseJson)
    {
        _graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("publicClient") && !p.Contains("displayName")),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(appResponseJson)));
    }

    /// <summary>
    /// Sets up the public client flows GET (select includes isFallbackPublicClient).
    /// </summary>
    private void SetupPublicClientFlowsGet(bool enabled)
    {
        var json = $$"""
        {
            "value": [{
                "id": "{{AppObjId}}",
                "isFallbackPublicClient": {{(enabled ? "true" : "false")}}
            }]
        }
        """;

        _graphApiService.GraphGetAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("isFallbackPublicClient")),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse(json)));
    }

    #endregion
}
