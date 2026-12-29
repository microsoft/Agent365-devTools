// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using System.Net.Http;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Tests.TestHelpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Services.Helpers;

/// <summary>
/// Must run sequentially because isolated-session tests modify the A365_ISOLATED_AZ_SESSION env var.
/// </summary>
[CollectionDefinition("AzCliFallbackSessionEnvTests", DisableParallelization = true)]
public class AzCliFallbackSessionEnvCollection { }

/// <summary>
/// Security regression tests for tenant, audience, expiration, and session binding
/// on Azure CLI fallback tokens and in-process Graph invocations.
/// </summary>
[Collection("AzCliFallbackSessionEnvTests")]
public class AzCliFallbackSessionTests
{
    private const string TenantA = "11111111-1111-1111-1111-111111111111";
    private const string TenantB = "22222222-2222-2222-2222-222222222222";
    private const string GraphCommercial = "https://graph.microsoft.com";
    private const string GraphUsGov = "https://graph.microsoft.us";
    private const string GraphAppId = AuthenticationConstants.MicrosoftGraphResourceAppId;
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    // -- AzCliTokenValidator tests ---------------------------------------------

    [Theory]
    [InlineData(GraphCommercial, GraphCommercial)]
    [InlineData("https://graph.microsoft.com/", GraphCommercial)]
    [InlineData(GraphAppId, GraphCommercial)]
    [InlineData(GraphUsGov, GraphUsGov)]
    [InlineData(GraphAppId, GraphUsGov)]
    [InlineData("api://ea9ffc3e-8a23-4a7d-836d-234d7c7565c1", "ea9ffc3e-8a23-4a7d-836d-234d7c7565c1")]
    [InlineData("ea9ffc3e-8a23-4a7d-836d-234d7c7565c1", "api://ea9ffc3e-8a23-4a7d-836d-234d7c7565c1")]
    public void ValidateToken_ValidClaimsAndMatchingAudience_ReturnsValid(string tokenAud, string expectedResource)
    {
        var jwt = TestJwtHelper.CreateJwt(
            tid: TenantA.ToUpperInvariant(),
            aud: tokenAud,
            exp: FixedNow.AddMinutes(30).ToUnixTimeSeconds(),
            upn: "admin@contoso.com");

        var result = AzCliTokenValidator.ValidateToken(
            jwt, TenantA, expectedResource, utcNow: FixedNow, expectedAccountUpn: "ADMIN@contoso.com");

        result.IsValid.Should().BeTrue(
            because: "tokens with matching tid, equivalent audience (URI or well-known GUID), future exp, and matching UPN must be accepted");
        result.TenantId.Should().Be(TenantA);
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void ValidateToken_CrossCloudGraphAudienceMismatch_RejectsToken()
    {
        var jwt = TestJwtHelper.CreateJwt(
            tid: TenantA,
            aud: GraphCommercial,
            exp: FixedNow.AddMinutes(30).ToUnixTimeSeconds());

        var result = AzCliTokenValidator.ValidateToken(jwt, TenantA, GraphUsGov, utcNow: FixedNow);

        result.IsValid.Should().BeFalse(
            because: "a commercial Graph token must never be accepted when targeting sovereign US Government Graph");
        result.ErrorMessage.Should().NotContain(jwt,
            because: "validation errors must never echo raw bearer tokens");
    }

    [Fact]
    public void ValidateToken_WrongAudience_RejectsTokenWithoutLeakingJwt()
    {
        var jwt = TestJwtHelper.CreateJwt(
            tid: TenantA,
            aud: "https://management.azure.com",
            exp: FixedNow.AddMinutes(30).ToUnixTimeSeconds());

        var result = AzCliTokenValidator.ValidateToken(jwt, TenantA, GraphCommercial, utcNow: FixedNow);

        result.IsValid.Should().BeFalse(
            because: "an ARM token must be rejected when a Microsoft Graph token is required");
        result.ErrorMessage.Should().Contain("audience");
        result.ErrorMessage.Should().NotContain(jwt,
            because: "raw JWT values must never appear in error messages or logs");
    }

    [Fact]
    public void ValidateToken_WrongTenant_RejectsTokenWithoutLeakingJwt()
    {
        var jwt = TestJwtHelper.CreateJwt(
            tid: TenantB,
            aud: GraphCommercial,
            exp: FixedNow.AddMinutes(30).ToUnixTimeSeconds());

        var result = AzCliTokenValidator.ValidateToken(jwt, TenantA, GraphCommercial, utcNow: FixedNow);

        result.IsValid.Should().BeFalse(
            because: "a token issued for a different tenant must be rejected to prevent cross-tenant grant creation");
        result.ErrorMessage.Should().Contain(TenantB);
        result.ErrorMessage.Should().NotContain(jwt);
    }

    [Fact]
    public void ValidateToken_ExpiredToken_RejectsToken()
    {
        var jwt = TestJwtHelper.CreateJwt(
            tid: TenantA,
            aud: GraphCommercial,
            exp: FixedNow.AddSeconds(-1).ToUnixTimeSeconds());

        var result = AzCliTokenValidator.ValidateToken(jwt, TenantA, GraphCommercial, utcNow: FixedNow);

        result.IsValid.Should().BeFalse(
            because: "expired tokens must be rejected before issuing fallback calls");
        result.ErrorMessage.Should().Contain("expired");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-jwt")]
    [InlineData("only.two")]
    [InlineData("a.!!!invalid-base64!!!.c")]
    public void ValidateToken_MalformedJwt_RejectsToken(string? malformedJwt)
    {
        var result = AzCliTokenValidator.ValidateToken(malformedJwt, TenantA, GraphCommercial, utcNow: FixedNow);

        result.IsValid.Should().BeFalse(
            because: "malformed or empty tokens cannot prove tenant, audience, or expiration binding");
    }

    [Fact]
    public void ValidateToken_MismatchedAccountUpn_RejectsToken()
    {
        var jwt = TestJwtHelper.CreateJwt(
            tid: TenantA,
            aud: GraphCommercial,
            exp: FixedNow.AddMinutes(30).ToUnixTimeSeconds(),
            upn: "other@contoso.com");

        var result = AzCliTokenValidator.ValidateToken(
            jwt, TenantA, GraphCommercial, utcNow: FixedNow, expectedAccountUpn: "admin@contoso.com");

        result.IsValid.Should().BeFalse(
            because: "a token whose identity differs from the active az account indicates cross-account session confusion");
    }

    [Theory]
    [InlineData("alice@partner.com", "alice_partner.com#EXT#@contoso.onmicrosoft.com")]
    [InlineData("bob@outlook.com", "live.com#bob@outlook.com")]
    [InlineData("live.com#bob@outlook.com", "bob@outlook.com")]
    public void ValidateToken_GuestAndMsaAdminUpnForms_AcceptsMatchingIdentity(string activeAzUpn, string tokenUpn)
    {
        var jwt = TestJwtHelper.CreateJwt(
            tid: TenantA,
            aud: GraphCommercial,
            exp: FixedNow.AddMinutes(30).ToUnixTimeSeconds(),
            upn: tokenUpn);

        var result = AzCliTokenValidator.ValidateToken(
            jwt, TenantA, GraphCommercial, utcNow: FixedNow, expectedAccountUpn: activeAzUpn);

        result.IsValid.Should().BeTrue(
            because: "B2B #EXT# guest admins and MSA live.com# admins represent the same operator identity across az account show and Graph JWTs");
    }

    [Fact]
    public void ValidateToken_MatchingObjectId_AcceptsTokenEvenWhenUpnFormatDiffers()
    {
        const string adminOid = "aaaaaaaa-1111-2222-3333-444444444444";
        var jwt = TestJwtHelper.CreateJwtFromClaims(new Dictionary<string, object?>
        {
            ["tid"] = TenantA,
            ["aud"] = GraphCommercial,
            ["exp"] = FixedNow.AddMinutes(30).ToUnixTimeSeconds(),
            ["oid"] = adminOid,
            ["upn"] = "guest_external.org#EXT#@contoso.onmicrosoft.com",
        });

        var result = AzCliTokenValidator.ValidateToken(
            jwt, TenantA, GraphCommercial, utcNow: FixedNow,
            expectedAccountUpn: "alias@otherdomain.org", expectedAccountOid: adminOid);

        result.IsValid.Should().BeTrue(
            because: "matching directory object IDs (oid) prove the token belongs to the active operator regardless of UPN format");
    }

    [Fact]
    public void ValidateToken_InteractiveUserWithMissingIdentityClaims_FailsClosed()
    {
        var jwt = TestJwtHelper.CreateJwt(
            tid: TenantA,
            aud: GraphCommercial,
            exp: FixedNow.AddMinutes(30).ToUnixTimeSeconds(),
            upn: null);

        var result = AzCliTokenValidator.ValidateToken(
            jwt, TenantA, GraphCommercial, utcNow: FixedNow,
            expectedAccountUpn: "admin@contoso.com");

        result.IsValid.Should().BeFalse(
            because: "when an interactive user UPN is expected, a token lacking oid and all UPN/email identity claims must fail closed");
    }

    [Fact]
    public void ValidateToken_ServicePrincipalAccountWithoutUpnClaim_ReturnsValid()
    {
        var jwt = TestJwtHelper.CreateJwt(
            tid: TenantA,
            aud: GraphCommercial,
            exp: FixedNow.AddMinutes(30).ToUnixTimeSeconds(),
            upn: null);

        var result = AzCliTokenValidator.ValidateToken(
            jwt, TenantA, GraphCommercial, utcNow: FixedNow,
            expectedAccountUpn: "12345678-1234-1234-1234-123456789012");

        result.IsValid.Should().BeTrue(
            because: "service principal accounts do not have interactive user UPNs and must remain supported when tid, aud, and exp match");
    }

    [Theory]
    [InlineData("https://notgraph.example")]
    [InlineData("https://graph.evil.example")]
    public void ValidateToken_NonAllowlistedGraphLikeOriginWithGraphGuidAudience_RejectsToken(string nonGraphOrigin)
    {
        var jwt = TestJwtHelper.CreateJwt(
            tid: TenantA,
            aud: GraphAppId,
            exp: FixedNow.AddMinutes(30).ToUnixTimeSeconds(),
            upn: "admin@contoso.com");

        var result = AzCliTokenValidator.ValidateToken(
            jwt, TenantA, nonGraphOrigin, utcNow: FixedNow,
            expectedAccountUpn: "admin@contoso.com");

        result.IsValid.Should().BeFalse(
            because: "only exact allowlisted Microsoft Graph cloud origins may match the well-known Graph app-ID GUID audience");
    }

    [Fact]
    public async Task CreateAndValidateAsync_WhenAzAccountIsServicePrincipalWithoutUpnClaim_Succeeds()
    {
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        executor.ExecuteAsync(
                "az", Arg.Is<string>(a => a.StartsWith("account show", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult
            {
                ExitCode = 0,
                StandardOutput = $"{{\"tenantId\":\"{TenantA}\",\"user\":{{\"name\":\"sp@contoso.com\",\"type\":\"servicePrincipal\"}}}}"
            }));

        var spJwt = TestJwtHelper.CreateJwt(
            tid: TenantA,
            aud: GraphCommercial,
            exp: FixedNow.AddMinutes(30).ToUnixTimeSeconds(),
            upn: null);
        executor.ExecuteAsync(
                "az", Arg.Is<string>(a => a.Contains("account get-access-token", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = spJwt }));

        using var handler = new TestHttpMessageHandler();
        using var session = await AzCliFallbackSession.CreateAndValidateAsync(
            executor, TenantA, GraphCommercial, NullLogger.Instance, CancellationToken.None,
            forceIsolatedConfigDir: false, utcNow: FixedNow, httpMessageHandler: handler);

        session.Should().NotBeNull(
            because: "service principal az logins must not be rejected for lacking interactive user UPN claims");
    }

    [Fact]
    public async Task CreateAndValidateAsync_WhenAzAccountExposesObjectId_ValidatesAgainstTokenOid()
    {
        const string expectedOid = "aaaaaaaa-1111-2222-3333-444444444444";
        const string differentOid = "bbbbbbbb-1111-2222-3333-444444444444";

        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        executor.ExecuteAsync(
                "az", Arg.Is<string>(a => a.StartsWith("account show", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult
            {
                ExitCode = 0,
                StandardOutput = $"{{\"tenantId\":\"{TenantA}\",\"user\":{{\"name\":\"alias@otherdomain.org\",\"oid\":\"{expectedOid}\"}}}}"
            }));

        var matchingOidJwt = TestJwtHelper.CreateJwtFromClaims(new Dictionary<string, object?>
        {
            ["tid"] = TenantA,
            ["aud"] = GraphCommercial,
            ["exp"] = FixedNow.AddMinutes(30).ToUnixTimeSeconds(),
            ["oid"] = expectedOid,
        });
        var mismatchedOidJwt = TestJwtHelper.CreateJwtFromClaims(new Dictionary<string, object?>
        {
            ["tid"] = TenantA,
            ["aud"] = GraphCommercial,
            ["exp"] = FixedNow.AddMinutes(30).ToUnixTimeSeconds(),
            ["oid"] = differentOid,
            ["upn"] = "alias@otherdomain.org",
        });

        executor.ExecuteAsync(
                "az", Arg.Is<string>(a => a.Contains("account get-access-token", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = matchingOidJwt }),
                Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = mismatchedOidJwt }));

        using var handler = new TestHttpMessageHandler();
        using var matchingSession = await AzCliFallbackSession.CreateAndValidateAsync(
            executor, TenantA, GraphCommercial, NullLogger.Instance, CancellationToken.None,
            forceIsolatedConfigDir: false, utcNow: FixedNow, httpMessageHandler: handler);

        matchingSession.Should().NotBeNull(
            because: "a matching account OID from az account show must validate the token even without UPN claims");

        using var mismatchedSession = await AzCliFallbackSession.CreateAndValidateAsync(
            executor, TenantA, GraphCommercial, NullLogger.Instance, CancellationToken.None,
            forceIsolatedConfigDir: false, utcNow: FixedNow, httpMessageHandler: handler);

        mismatchedSession.Should().BeNull(
            because: "a mismatched account OID must reject the token even when UPN claims match");
    }

    [Theory]
    [InlineData("https://graph.microsoft.us", "AzureUSGovernment")]
    [InlineData("https://dod-graph.microsoft.us", "AzureUSGovernment")]
    [InlineData("https://microsoftgraph.chinacloudapi.cn", "AzureChinaCloud")]
    public async Task CreateAndValidateAsync_WhenIsolatedEnvVarEnabledForSovereignCloud_SetsAzureCloudBeforeLogin(
        string graphOrigin,
        string expectedCloudName)
    {
        var previous = Environment.GetEnvironmentVariable(AzCliFallbackSession.IsolatedSessionEnvVar);
        Environment.SetEnvironmentVariable(AzCliFallbackSession.IsolatedSessionEnvVar, "true");
        try
        {
            var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
            var accountShowCount = 0;
            var invokedArgs = new List<string>();

            executor.ExecuteAsync(
                    "az",
                    Arg.Any<string>(),
                    Arg.Any<string?>(),
                    Arg.Any<bool>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<IReadOnlyDictionary<string, string?>?>())
                .Returns(ci =>
                {
                    var args = ci.ArgAt<string>(1);
                    var env = ci.ArgAt<IReadOnlyDictionary<string, string?>?>(6);
                    env.Should().ContainKey("AZURE_CONFIG_DIR",
                        because: "sovereign cloud selection and login must run inside the ephemeral AZURE_CONFIG_DIR");
                    invokedArgs.Add(args);

                    if (args.StartsWith("account show", StringComparison.OrdinalIgnoreCase))
                    {
                        accountShowCount++;
                        return accountShowCount == 1
                            ? Task.FromResult(new CommandResult { ExitCode = 1, StandardError = "Please run 'az login'" })
                            : Task.FromResult(new CommandResult
                            {
                                ExitCode = 0,
                                StandardOutput = $"{{\"tenantId\":\"{TenantA}\",\"user\":{{\"name\":\"admin@contoso.us\"}}}}"
                            });
                    }

                    if (args.Contains("account get-access-token", StringComparison.OrdinalIgnoreCase))
                    {
                        return Task.FromResult(new CommandResult
                        {
                            ExitCode = 0,
                            StandardOutput = TestJwtHelper.CreateValidGraphJwt(TenantA, graphOrigin, upn: "admin@contoso.us")
                        });
                    }

                    return Task.FromResult(new CommandResult { ExitCode = 0 });
                });

            using var handler = new TestHttpMessageHandler();
            using var session = await AzCliFallbackSession.CreateAndValidateAsync(
                executor, TenantA, graphOrigin, NullLogger.Instance, CancellationToken.None,
                httpMessageHandler: handler);

            session.Should().NotBeNull(
                because: "isolated sovereign-cloud sessions must configure the matching Azure CLI cloud before signing in");
            var cloudSetIndex = invokedArgs.FindIndex(a => a.Equals($"cloud set --name {expectedCloudName}", StringComparison.Ordinal));
            var loginIndex = invokedArgs.FindIndex(a => a.StartsWith($"login --tenant {TenantA}", StringComparison.Ordinal));
            cloudSetIndex.Should().BeGreaterOrEqualTo(0,
                because: "an empty isolated AZURE_CONFIG_DIR defaults to AzureCloud unless az cloud set runs first");
            loginIndex.Should().BeGreaterThan(cloudSetIndex,
                because: "az cloud set must execute before az login so authentication targets the sovereign cloud");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AzCliFallbackSession.IsolatedSessionEnvVar, previous);
        }
    }

    [Fact]
    public async Task CreateAndValidateAsync_WhenIsolatedSovereignCloudSetFails_ReturnsNullWithoutLogin()
    {
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        var invokedArgs = new List<string>();
        executor.ExecuteAsync(
                "az",
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IReadOnlyDictionary<string, string?>?>())
            .Returns(ci =>
            {
                var args = ci.ArgAt<string>(1);
                invokedArgs.Add(args);
                if (args.StartsWith("account show", StringComparison.OrdinalIgnoreCase) ||
                    args.StartsWith("cloud set", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new CommandResult { ExitCode = 1, StandardError = "cloud error" });
                }

                return Task.FromResult(new CommandResult { ExitCode = 0 });
            });

        using var handler = new TestHttpMessageHandler();
        using var session = await AzCliFallbackSession.CreateAndValidateAsync(
            executor, TenantA, GraphUsGov, NullLogger.Instance, CancellationToken.None,
            forceIsolatedConfigDir: true, httpMessageHandler: handler);

        session.Should().BeNull(
            because: "failing to configure the sovereign cloud in an isolated session must abort before attempting az login");
        invokedArgs.Should().NotContain(a => a.StartsWith("login ", StringComparison.OrdinalIgnoreCase),
            because: "az login must not run against the default commercial cloud after az cloud set fails");
    }

    // -- AzCliFallbackSession tests --------------------------------------------

    [Fact]
    public async Task CreateAndValidateAsync_ValidSession_SendsValidatedTokenInProcessAndCleansUpSessionDir()
    {
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        executor.ExecuteAsync(
                "az", Arg.Is<string>(a => a.StartsWith("account show", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult
            {
                ExitCode = 0,
                StandardOutput = $"{{\"tenantId\":\"{TenantA}\",\"user\":{{\"name\":\"admin@contoso.com\"}}}}"
            }));

        var validJwt = TestJwtHelper.CreateValidGraphJwt(TenantA, GraphAppId);
        string? capturedTokenArgs = null;
        executor.ExecuteAsync(
                "az", Arg.Is<string>(a => a.Contains("account get-access-token", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                capturedTokenArgs = ci.ArgAt<string>(1);
                return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = validJwt });
            });

        HttpRequestMessage? capturedHttpRequest = null;
        using var handler = new CapturingHttpMessageHandler(req => capturedHttpRequest = req);
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Created));

        string sessionDir;
        using (var session = await AzCliFallbackSession.CreateAndValidateAsync(
                   executor, TenantA, GraphCommercial, NullLogger.Instance, CancellationToken.None,
                   forceIsolatedConfigDir: false, httpMessageHandler: handler))
        {
            session.Should().NotBeNull(
                because: "a matching active az account and valid Graph JWT (even with GUID aud) must establish a fallback session");
            sessionDir = session!.SessionDirectory;
            Directory.Exists(sessionDir).Should().BeTrue(
                because: "each fallback invocation owns an ephemeral session directory");

            var ok = await session.ExecuteGraphWithBodyAsync(
                "POST", $"{GraphCommercial}/v1.0/oauth2PermissionGrants", "{\"scope\":\"User.Read\"}", CancellationToken.None);
            ok.Should().BeTrue();

            capturedTokenArgs.Should().Contain($"--tenant {TenantA}",
                because: "fallback token acquisition must explicitly bind to the setup tenant");
            capturedTokenArgs.Should().Contain($"--resource {GraphCommercial}",
                because: "fallback token acquisition must explicitly bind to the target Graph audience");
            capturedHttpRequest.Should().NotBeNull(
                because: "fallback Graph calls must execute in-process via HttpClient instead of shelling out to az rest");
            capturedHttpRequest!.Headers.Authorization!.Scheme.Should().Be("Bearer");
            capturedHttpRequest.Headers.Authorization.Parameter.Should().Be(validJwt,
                because: "the exact validated bearer token must be sent in-process so no TOCTOU session replay window exists");
            await executor.DidNotReceive().ExecuteAsync(
                "az", Arg.Is<string>(a => a.StartsWith("rest ", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());

            // Origin enforcement: refusing to send the session token to a different host.
            await session.Invoking(s => s.ExecuteGraphGetAsync("https://evil.example/v1.0/me", CancellationToken.None))
                .Should().ThrowAsync<InvalidOperationException>(
                    because: "a session-bound bearer token must never be transmitted to a host other than its validated resource origin");
        }

        Directory.Exists(sessionDir).Should().BeFalse(
            because: "disposing the fallback session must wipe its ephemeral directory so no artifacts remain on disk");
    }

    [Fact]
    public async Task CreateAndValidateAsync_WhenIsolatedEnvVarEnabled_UsesPerSessionAzureConfigDirAndAllowNoSubscriptions()
    {
        var previous = Environment.GetEnvironmentVariable(AzCliFallbackSession.IsolatedSessionEnvVar);
        Environment.SetEnvironmentVariable(AzCliFallbackSession.IsolatedSessionEnvVar, "true");
        try
        {
            var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
            var accountShowCount = 0;
            string? capturedConfigDir = null;
            string? capturedLoginArgs = null;

            executor.ExecuteAsync(
                    "az",
                    Arg.Any<string>(),
                    Arg.Any<string?>(),
                    Arg.Any<bool>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<IReadOnlyDictionary<string, string?>?>())
                .Returns(ci =>
                {
                    var args = ci.ArgAt<string>(1);
                    var env = ci.ArgAt<IReadOnlyDictionary<string, string?>?>(6);
                    env.Should().NotBeNull(
                        because: "isolated fallback mode must pass an AZURE_CONFIG_DIR override to every az invocation");
                    env!.Should().ContainKey("AZURE_CONFIG_DIR");
                    capturedConfigDir = env!["AZURE_CONFIG_DIR"];

                    if (args.StartsWith("account show", StringComparison.OrdinalIgnoreCase))
                    {
                        accountShowCount++;
                        return accountShowCount == 1
                            ? Task.FromResult(new CommandResult { ExitCode = 1, StandardError = "Please run 'az login'" })
                            : Task.FromResult(new CommandResult
                            {
                                ExitCode = 0,
                                StandardOutput = $"{{\"tenantId\":\"{TenantA}\",\"user\":{{\"name\":\"admin@contoso.com\"}}}}"
                            });
                    }

                    if (args.StartsWith("login --tenant", StringComparison.OrdinalIgnoreCase))
                    {
                        capturedLoginArgs = args;
                        return Task.FromResult(new CommandResult { ExitCode = 0 });
                    }

                    if (args.Contains("account get-access-token", StringComparison.OrdinalIgnoreCase))
                    {
                        return Task.FromResult(new CommandResult
                        {
                            ExitCode = 0,
                            StandardOutput = TestJwtHelper.CreateValidGraphJwt(TenantA, GraphCommercial)
                        });
                    }

                    return Task.FromResult(new CommandResult { ExitCode = 0 });
                });

            using var handler = new TestHttpMessageHandler();
            string sessionDir;
            using (var session = await AzCliFallbackSession.CreateAndValidateAsync(
                       executor, TenantA, GraphCommercial, NullLogger.Instance, CancellationToken.None,
                       httpMessageHandler: handler))
            {
                session.Should().NotBeNull(
                    because: "isolated session mode must initialize an ephemeral AZURE_CONFIG_DIR via tenant-bound az login");
                session!.IsIsolatedConfigDir.Should().BeTrue();
                sessionDir = session.SessionDirectory;
                capturedConfigDir.Should().Be(sessionDir,
                    because: "every az command in isolated mode must target the ephemeral session directory rather than shared ~/.azure");
                capturedLoginArgs.Should().Contain("--allow-no-subscriptions",
                    because: "Entra tenant administrators without Azure subscriptions must be able to sign into an isolated fallback session");
            }

            Directory.Exists(sessionDir).Should().BeFalse(
                because: "disposing an isolated session must delete AZURE_CONFIG_DIR so unrelated local processes cannot replay it");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AzCliFallbackSession.IsolatedSessionEnvVar, previous);
        }
    }

    [Fact]
    public async Task ExecuteGraphMethods_WhenHttpClientTimesOutOrThrowsTransportError_ReturnFailureInsteadOfCancellation()
    {
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        executor.ExecuteAsync(
                "az", Arg.Is<string>(a => a.StartsWith("account show", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult
            {
                ExitCode = 0,
                StandardOutput = $"{{\"tenantId\":\"{TenantA}\",\"user\":{{\"name\":\"admin@contoso.com\"}}}}"
            }));
        executor.ExecuteAsync(
                "az", Arg.Is<string>(a => a.Contains("account get-access-token", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult
            {
                ExitCode = 0,
                StandardOutput = TestJwtHelper.CreateValidGraphJwt(TenantA, GraphCommercial)
            }));

        using var timeoutHandler = new ThrowingHttpMessageHandler(() => new TaskCanceledException("Simulated HttpClient timeout"));
        using (var session = await AzCliFallbackSession.CreateAndValidateAsync(
                   executor, TenantA, GraphCommercial, NullLogger.Instance, CancellationToken.None,
                   forceIsolatedConfigDir: false, httpMessageHandler: timeoutHandler))
        {
            var getResult = await session!.ExecuteGraphGetAsync($"{GraphCommercial}/v1.0/me", CancellationToken.None);
            getResult.Success.Should().BeFalse(
                because: "an HttpClient timeout when caller ct is not cancelled must return a failed result rather than throwing OperationCanceledException");
            getResult.Error.Should().Contain("timed out");

            var postOk = await session.ExecuteGraphWithBodyAsync("POST", $"{GraphCommercial}/v1.0/oauth2PermissionGrants", "{}", CancellationToken.None);
            postOk.Should().BeFalse(
                because: "a POST/PATCH timeout must return false so the caller can fall back to manual instructions");

            using var cancelledCts = new CancellationTokenSource();
            cancelledCts.Cancel();
            await session.Invoking(s => s.ExecuteGraphGetAsync($"{GraphCommercial}/v1.0/me", cancelledCts.Token))
                .Should().ThrowAsync<OperationCanceledException>(
                    because: "caller-initiated cancellation must still propagate OperationCanceledException");
        }

        using var networkHandler = new ThrowingHttpMessageHandler(() => new HttpRequestException("Simulated DNS failure"));
        using (var session = await AzCliFallbackSession.CreateAndValidateAsync(
                   executor, TenantA, GraphCommercial, NullLogger.Instance, CancellationToken.None,
                   forceIsolatedConfigDir: false, httpMessageHandler: networkHandler))
        {
            var getResult = await session!.ExecuteGraphGetAsync($"{GraphCommercial}/v1.0/me", CancellationToken.None);
            getResult.Success.Should().BeFalse(
                because: "HttpRequestException must be caught inside the fallback session and returned as a failure");

            var postOk = await session.ExecuteGraphWithBodyAsync("POST", $"{GraphCommercial}/v1.0/oauth2PermissionGrants", "{}", CancellationToken.None);
            postOk.Should().BeFalse();
        }
    }

    private sealed class ThrowingHttpMessageHandler(Func<Exception> exceptionFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw exceptionFactory();
        }
    }

    // -- AzureAuthValidator tenant & token binding tests -----------------------

    [Fact]
    public async Task ValidateTenantAuthenticationAsync_WhenTenantMismatches_ReturnsFalse()
    {
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        executor.ExecuteAsync(
                "az", Arg.Is<string>(a => a.StartsWith("account show", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult
            {
                ExitCode = 0,
                StandardOutput = $"{{\"id\":\"sub-1\",\"name\":\"Sub\",\"tenantId\":\"{TenantB}\",\"user\":{{\"name\":\"u@contoso.com\"}}}}"
            }));

        var validator = new AzureAuthValidator(NullLogger<AzureAuthValidator>.Instance, executor);
        var ok = await validator.ValidateTenantAuthenticationAsync(TenantA);

        ok.Should().BeFalse(
            because: "AzureAuthValidator must reject an active az CLI session bound to a different tenant");
    }

    [Fact]
    public async Task GetAppServiceTokenAsync_WhenReturnedJwtHasWrongAudience_ReturnsFalse()
    {
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        var wrongAudJwt = TestJwtHelper.CreateValidGraphJwt(TenantA, GraphCommercial);
        executor.ExecuteAsync(
                "az", Arg.Is<string>(a => a.Contains("account get-access-token", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult
            {
                ExitCode = 0,
                StandardOutput = $"{{\"accessToken\":\"{wrongAudJwt}\"}}"
            }));

        var validator = new AzureAuthValidator(NullLogger<AzureAuthValidator>.Instance, executor);
        var ok = await validator.GetAppServiceTokenAsync();

        ok.Should().BeFalse(
            because: "GetAppServiceTokenAsync must reject a token whose audience is not https://appservice.azure.com");
    }

    [Fact]
    public async Task AdminConsentHelper_CheckConsentExistsAsync_WithMismatchedTenant_ReturnsFalseWithoutCallingAzRest()
    {
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        executor.ExecuteAsync(
                "az", Arg.Is<string>(a => a.StartsWith("account show", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult
            {
                ExitCode = 0,
                StandardOutput = $"{{\"tenantId\":\"{TenantB}\"}}"
            }));

        var exists = await AdminConsentHelper.CheckConsentExistsAsync(
            executor,
            NullLogger.Instance,
            blueprintAppId: "33333333-3333-3333-3333-333333333333",
            resourceAppId: "44444444-4444-4444-4444-444444444444",
            requiredScopes: ["User.Read"],
            CancellationToken.None,
            expectedTenantId: TenantA);

        exists.Should().BeFalse(
            because: "az rest consent pre-checks must not read grants from a different tenant");
        await executor.DidNotReceive().ExecuteAsync(
            "az", Arg.Is<string>(a => a.StartsWith("rest ", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }
}
