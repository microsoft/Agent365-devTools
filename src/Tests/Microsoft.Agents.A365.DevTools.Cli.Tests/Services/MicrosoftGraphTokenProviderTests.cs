// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Services;

[Collection("AuthTests")]
public class MicrosoftGraphTokenProviderTests
{
    private readonly ILogger<MicrosoftGraphTokenProvider> _logger;
    private readonly CommandExecutor _executor;

    public MicrosoftGraphTokenProviderTests()
    {
        _logger = Substitute.For<ILogger<MicrosoftGraphTokenProvider>>();
        _executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_WithValidClientAppId_IncludesClientIdInScript()
    {
        // Arrange
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = new[] { "User.Read", "Mail.Read" };
        var clientAppId = "87654321-4321-4321-4321-cba987654321";
        var expectedToken = "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signature";

        _executor.ExecuteWithStreamingAsync(
            Arg.Any<string>(),
            Arg.Is<string>(args => args.Contains($"-ClientId '{clientAppId}'")),
            Arg.Any<string?>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<Func<string, string?>?>(),
            Arg.Any<bool>(),
            Arg.Any<CancellationToken>())
            .Returns(new CommandResult { ExitCode = 0, StandardOutput = expectedToken, StandardError = string.Empty });

        // MSAL is primary but we skip it here to test PS-path behavior (ClientId in script)
        var provider = new MicrosoftGraphTokenProvider(_executor, _logger)
        {
            MsalTokenAcquirerOverride = (_, _, _, _) => Task.FromResult<string?>(null)
        };

        // Act
        var token = await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, false, clientAppId);

        // Assert
        token.Should().Be(expectedToken);
        await _executor.Received(1).ExecuteWithStreamingAsync(
            Arg.Is<string>(cmd => cmd == "pwsh" || cmd == "powershell"),
            Arg.Is<string>(args => args.Contains($"-ClientId '{clientAppId}'")),
            Arg.Any<string?>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<Func<string, string?>?>(),
            Arg.Any<bool>(),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveMsalClientAppId_DeviceCodeWithoutClientApp_UsesWellKnownPowerShellApp(string? clientAppId)
    {
        var resolved = MicrosoftGraphTokenProvider.ResolveMsalClientAppId(clientAppId, useDeviceCode: true);

        resolved.Should().Be(
            AuthenticationConstants.GraphPowershellClientId,
            because: "device code has no working PowerShell fallback - Connect-MgGraph cannot render its " +
                     "prompt from a child process with redirected I/O - so MSAL must run in-process as the " +
                     "same Graph command-line app Connect-MgGraph uses, which is preauthorized for Graph " +
                     "delegated scopes (AADSTS65002 rejects apps that are not)");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ResolveMsalClientAppId_WithoutDeviceCodeOrClientApp_KeepsSubprocessPath(string? clientAppId)
    {
        var resolved = MicrosoftGraphTokenProvider.ResolveMsalClientAppId(clientAppId, useDeviceCode: false);

        resolved.Should().BeNullOrWhiteSpace(
            because: "without device code the PowerShell Connect-MgGraph fallback remains usable, so an " +
                     "unconfigured client app must not silently switch the browser flow to a different app");
    }

    [Fact]
    public void ResolveMsalClientAppId_WithConfiguredClientApp_IsNeverOverridden()
    {
        const string configured = "11111111-2222-3333-4444-555555555555";

        MicrosoftGraphTokenProvider.ResolveMsalClientAppId(configured, useDeviceCode: true)
            .Should().Be(configured,
                because: "the custom app carries the optional claims callers depend on, so device code must " +
                         "not substitute the well-known PowerShell app for it");
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_WithoutClientAppId_OmitsClientIdParameter()
    {
        // Arrange
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = new[] { "User.Read" };
        var expectedToken = "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signature";

        _executor.ExecuteWithStreamingAsync(
            Arg.Any<string>(),
            Arg.Is<string>(args => !args.Contains("-ClientId")),
            Arg.Any<string?>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<Func<string, string?>?>(),
            Arg.Any<bool>(),
            Arg.Any<CancellationToken>())
            .Returns(new CommandResult { ExitCode = 0, StandardOutput = expectedToken, StandardError = string.Empty });

        var provider = new MicrosoftGraphTokenProvider(_executor, _logger);

        // Act
        var token = await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, false, null);

        // Assert
        token.Should().Be(expectedToken);
        await _executor.Received(1).ExecuteWithStreamingAsync(
            Arg.Any<string>(),
            Arg.Is<string>(args => !args.Contains("-ClientId")),
            Arg.Any<string?>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<Func<string, string?>?>(),
            Arg.Any<bool>(),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("12345")]
    [InlineData("invalid-format")]
    public async Task GetMgGraphAccessTokenAsync_WithInvalidClientAppId_ThrowsArgumentException(string invalidClientAppId)
    {
        // Arrange
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = new[] { "User.Read" };
        var provider = new MicrosoftGraphTokenProvider(_executor, _logger);

        // Act & Assert
        var act = async () => await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, false, invalidClientAppId);
        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*Client App ID must be a valid GUID format*");
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_WithNullScopes_ThrowsArgumentNullException()
    {
        // Arrange
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var provider = new MicrosoftGraphTokenProvider(_executor, _logger);

        // Act & Assert
        var act = async () => await provider.GetMgGraphAccessTokenAsync(tenantId, null!, false);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_WithEmptyScopes_ThrowsArgumentException()
    {
        // Arrange
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = Array.Empty<string>();
        var provider = new MicrosoftGraphTokenProvider(_executor, _logger);

        // Act & Assert
        var act = async () => await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, false);
        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*At least one scope is required*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GetMgGraphAccessTokenAsync_WithInvalidTenantId_ThrowsArgumentException(string? invalidTenantId)
    {
        // Arrange
        var scopes = new[] { "User.Read" };
        var provider = new MicrosoftGraphTokenProvider(_executor, _logger);

        // Act & Assert
        var act = async () => await provider.GetMgGraphAccessTokenAsync(invalidTenantId!, scopes, false);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_WhenExecutionFails_ReturnsNull()
    {
        // Arrange
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = new[] { "User.Read" };

        _executor.ExecuteWithStreamingAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string?>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<Func<string, string?>?>(),
            Arg.Any<bool>(),
            Arg.Any<CancellationToken>())
            .Returns(new CommandResult { ExitCode = 1, StandardOutput = string.Empty, StandardError = "PowerShell error" });

        var provider = new MicrosoftGraphTokenProvider(_executor, _logger);

        // Act
        var token = await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, false);

        // Assert
        token.Should().BeNull();
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_WithValidToken_ReturnsToken()
    {
        // Arrange
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = new[] { "User.Read" };
        var expectedToken = "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signature";

        _executor.ExecuteWithStreamingAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string?>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<Func<string, string?>?>(),
            Arg.Any<bool>(),
            Arg.Any<CancellationToken>())
            .Returns(new CommandResult { ExitCode = 0, StandardOutput = expectedToken, StandardError = string.Empty });

        var provider = new MicrosoftGraphTokenProvider(_executor, _logger);

        // Act
        var token = await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, false);

        // Assert
        token.Should().Be(expectedToken);
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_WhenMsalSucceeds_ReturnsMsalTokenWithoutCallingPowerShell()
    {
        // Arrange
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = new[] { "AgentIdentityBlueprint.DeleteRestore.All" };
        var clientAppId = "87654321-4321-4321-4321-cba987654321";
        var msalToken = "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJzZWxsYWsifQ.signature";

        string[]? requestedScopes = null;
        var provider = new MicrosoftGraphTokenProvider(_executor, _logger)
        {
            MsalTokenAcquirerOverride = (_, resolvedScopes, _, _) =>
            {
                requestedScopes = resolvedScopes;
                return Task.FromResult<string?>(msalToken);
            }
        };

        // Act
        var token = await provider.GetMgGraphAccessTokenAsync(
            tenantId, scopes, false, clientAppId, graphBaseUrl: "https://graph.example",
            authorityHost: "https://login.example");

        // Assert
        token.Should().Be(msalToken);
        requestedScopes.Should().Equal(
            new[] { "https://graph.example/AgentIdentityBlueprint.DeleteRestore.All" },
            because: "short scope names must be normalized to fully-qualified URIs by prepending the configured Graph base URL before being passed to MSAL");
        await _executor.DidNotReceive().ExecuteWithStreamingAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<Func<string, string?>?>(),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_WhenMsalFails_FallsBackToPowerShell()
    {
        // Arrange
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = new[] { "AgentIdentityBlueprint.DeleteRestore.All" };
        var clientAppId = "87654321-4321-4321-4321-cba987654321";
        var psToken = "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJmYWxsYmFjayJ9.signature";

        _executor.ExecuteWithStreamingAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<Func<string, string?>?>(),
            Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new CommandResult { ExitCode = 0, StandardOutput = psToken, StandardError = string.Empty });

        var provider = new MicrosoftGraphTokenProvider(_executor, _logger)
        {
            MsalTokenAcquirerOverride = (_, _, _, _) => Task.FromResult<string?>(null) // MSAL fails
        };

        // Act
        var token = await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, false, clientAppId);

        // Assert
        token.Should().Be(psToken);
        await _executor.Received(1).ExecuteWithStreamingAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<Func<string, string?>?>(),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_WhenMsalSucceeds_SecondCallReturnsCachedToken()
    {
        // Arrange
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = new[] { "AgentIdentityBlueprint.DeleteRestore.All" };
        var clientAppId = "87654321-4321-4321-4321-cba987654321";
        // Valid JWT with a future exp claim (year 2099)
        var msalToken = "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJzZWxsYWsiLCJleHAiOjQwNzA5MDg4MDB9.signature";
        var callCount = 0;

        var provider = new MicrosoftGraphTokenProvider(_executor, _logger)
        {
            MsalTokenAcquirerOverride = (_, _, _, _) =>
            {
                callCount++;
                return Task.FromResult<string?>(msalToken);
            }
        };

        // Act
        var token1 = await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, false, clientAppId);
        var token2 = await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, false, clientAppId);

        // Assert
        token1.Should().Be(msalToken);
        token2.Should().Be(msalToken);
        callCount.Should().Be(1, "second call should return cached token without re-invoking MSAL");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetMgGraphAccessTokenAsync_WithDifferentAuthorities_IsolatesCachedTokens(bool forceRefresh)
    {
        var callCount = 0;
        using var provider = new MicrosoftGraphTokenProvider(_executor, _logger)
        {
            MsalTokenAcquirerOverride = (_, _, _, _) =>
                Task.FromResult<string?>($"test-token-{++callCount}")
        };
        const string tenantId = "12345678-1234-1234-1234-123456789abc";
        const string clientAppId = "87654321-4321-4321-4321-cba987654321";
        var scopes = new[] { "User.Read" };

        var first = await provider.GetMgGraphAccessTokenAsync(
            tenantId, scopes, clientAppId: clientAppId, authorityHost: "https://login.example");
        var second = await provider.GetMgGraphAccessTokenAsync(
            tenantId, scopes, clientAppId: clientAppId, authorityHost: "https://login.other.example",
            forceRefresh: forceRefresh);
        var firstAgain = await provider.GetMgGraphAccessTokenAsync(
            tenantId, scopes, clientAppId: clientAppId, authorityHost: "https://login.example");
        var secondAgain = await provider.GetMgGraphAccessTokenAsync(
            tenantId, scopes, clientAppId: clientAppId, authorityHost: "https://login.other.example");

        second.Should().NotBe(first,
            because: "a token minted against one authority must never satisfy acquisition against another");
        firstAgain.Should().Be(first,
            because: "acquisition or refresh in another authority must not evict this authority's token");
        secondAgain.Should().Be(second,
            because: "each authority must retain its own cached token");
        callCount.Should().Be(2,
            because: "each distinct authority requires exactly one acquisition in this sequence");
    }

    [Theory]
    [InlineData(null, "https://LOGIN.MICROSOFTONLINE.COM:443/")]
    [InlineData("https://login.example", " https://LOGIN.EXAMPLE:443/ ")]
    public async Task GetMgGraphAccessTokenAsync_WithEquivalentAuthorities_ReusesCachedToken(
        string? firstAuthority, string secondAuthority)
    {
        var callCount = 0;
        using var provider = new MicrosoftGraphTokenProvider(_executor, _logger)
        {
            MsalTokenAcquirerOverride = (_, _, _, _) =>
                Task.FromResult<string?>($"test-token-{++callCount}")
        };
        const string tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = new[] { "User.Read" };

        var first = await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, authorityHost: firstAuthority);
        var second = await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, authorityHost: secondAuthority);

        second.Should().Be(first,
            because: "equivalent HTTPS origins must share a token cache partition after normalization");
        callCount.Should().Be(1,
            because: "cosmetic authority URL differences must not trigger redundant authentication");
    }

    [Theory]
    [InlineData("User.Read'; Invoke-Expression 'malicious'")]
    [InlineData("User.Read\"; Invoke-Expression \"malicious\"")]
    [InlineData("User.Read`; dangerous")]
    public async Task GetMgGraphAccessTokenAsync_WithDangerousCharactersInScopes_ThrowsArgumentException(string dangerousScope)
    {
        // Arrange
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = new[] { dangerousScope };
        var provider = new MicrosoftGraphTokenProvider(_executor, _logger);

        // Act & Assert
        var act = async () => await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, false);
        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*Scope contains invalid characters*");
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_EscapesSingleQuotesInClientAppId()
    {
        // Arrange - This scenario should not happen in practice since validation catches non-GUID formats
        // but we test escaping logic is applied correctly
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = new[] { "User.Read" };
        var clientAppId = "87654321-4321-4321-4321-cba987654321";
        var expectedToken = "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signature";

        _executor.ExecuteWithStreamingAsync(
            Arg.Any<string>(),
            Arg.Is<string>(args => !args.Contains("''")), // Should not have escaped quotes for valid GUID
            Arg.Any<string?>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<Func<string, string?>?>(),
            Arg.Any<bool>(),
            Arg.Any<CancellationToken>())
            .Returns(new CommandResult { ExitCode = 0, StandardOutput = expectedToken, StandardError = string.Empty });

        // MSAL is primary but we skip it here to test PS-path escaping behavior
        var provider = new MicrosoftGraphTokenProvider(_executor, _logger)
        {
            MsalTokenAcquirerOverride = (_, _, _, _) => Task.FromResult<string?>(null)
        };

        // Act
        var token = await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, false, clientAppId);

        // Assert
        token.Should().Be(expectedToken);
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_WithForceRefresh_BypassesCache()
    {
        // Arrange
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = new[] { "AgentIdentityBlueprint.DeleteRestore.All" };
        var clientAppId = "87654321-4321-4321-4321-cba987654321";
        // Valid JWT with a future exp claim (year 2099)
        var msalToken = "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJzZWxsYWsiLCJleHAiOjQwNzA5MDg4MDB9.signature";
        var callCount = 0;

        var provider = new MicrosoftGraphTokenProvider(_executor, _logger)
        {
            MsalTokenAcquirerOverride = (_, _, _, _) =>
            {
                callCount++;
                return Task.FromResult<string?>(msalToken);
            }
        };

        // Prime the cache with a first call
        await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, false, clientAppId);
        callCount.Should().Be(1);

        // Act — second call with forceRefresh: true should bypass the cache
        var token = await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, false, clientAppId, forceRefresh: true);

        // Assert
        token.Should().Be(msalToken);
        callCount.Should().Be(2,
            because: "forceRefresh: true must evict the cached token and re-invoke MSAL, " +
                     "ensuring a stale CAE-revoked token is not reused");
    }

    /// <summary>
    /// Tests for the IsInteractiveBrowserFailure + device-code retry path.
    /// This is the specific fix for 'a365 cleanup --agent-name' failing when PowerShell
    /// Connect-MgGraph's interactive browser auth fails in an embedded terminal.
    /// </summary>
    [Fact]
    public async Task GetMgGraphAccessTokenAsync_WhenPowerShellBrowserAuthFails_RetriesWithDeviceCode()
    {
        // Arrange
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = new[] { "User.Read" };
        var deviceCodeToken = "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJkZXZpY2VDb2RlIn0.signature";
        var browserFailureError = "InteractiveBrowserCredential authentication failed: user cancelled";

        // First call (browser auth) fails with the embedded-terminal error; second call (device code) succeeds.
        var callCount = 0;
        _executor.ExecuteWithStreamingAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<Func<string, string?>?>(),
            Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callCount++;
                return callCount == 1
                    ? Task.FromResult(new CommandResult { ExitCode = 1, StandardOutput = string.Empty, StandardError = browserFailureError })
                    : Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = deviceCodeToken, StandardError = string.Empty });
            });

        var provider = new MicrosoftGraphTokenProvider(_executor, _logger)
        {
            MsalTokenAcquirerOverride = (_, _, _, _) => Task.FromResult<string?>(null)
        };

        // Act
        var token = await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, useDeviceCode: false);

        // Assert
        token.Should().Be(deviceCodeToken,
            because: "when PowerShell browser auth fails with 'InteractiveBrowserCredential authentication failed' " +
                     "(embedded terminal), the CLI must automatically retry with device code flow");
        callCount.Should().Be(2,
            because: "browser auth attempt (1) should be followed by a device-code retry attempt (2)");

        // The second call must include -UseDeviceCode
        await _executor.Received(1).ExecuteWithStreamingAsync(
            Arg.Any<string>(),
            Arg.Is<string>(args => args.Contains("-UseDeviceCode")),
            Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<bool>(),
            Arg.Any<Func<string, string?>?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("InteractiveBrowserCredential authentication failed")]
    [InlineData("INTERACTIVEBROWSERCREDENTIAL AUTHENTICATION FAILED: user cancelled")]  // case-insensitive
    public async Task GetMgGraphAccessTokenAsync_WhenPowerShellBrowserAuthFails_DeviceCodeRetryIsCaseInsensitive(string stderr)
    {
        // Arrange — ensures IsInteractiveBrowserFailure uses OrdinalIgnoreCase as documented
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = new[] { "User.Read" };
        var deviceCodeToken = "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJkZXZpY2VDb2RlIn0.signature";

        var callCount = 0;
        _executor.ExecuteWithStreamingAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<Func<string, string?>?>(),
            Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callCount++;
                return callCount == 1
                    ? Task.FromResult(new CommandResult { ExitCode = 1, StandardOutput = string.Empty, StandardError = stderr })
                    : Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = deviceCodeToken, StandardError = string.Empty });
            });

        var provider = new MicrosoftGraphTokenProvider(_executor, _logger)
        {
            MsalTokenAcquirerOverride = (_, _, _, _) => Task.FromResult<string?>(null)
        };

        // Act
        var token = await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, useDeviceCode: false);

        // Assert
        token.Should().Be(deviceCodeToken,
            because: "IsInteractiveBrowserFailure must match the error string case-insensitively");
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_WhenUseDeviceCode_DoesNotFallBackToPowerShell()
    {
        // Arrange
        var tenantId = "12345678-1234-1234-1234-123456789abc";
        var scopes = new[] { "User.Read" };
        var browserFailureError = "InteractiveBrowserCredential authentication failed";

        _executor.ExecuteWithStreamingAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<Func<string, string?>?>(),
            Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult { ExitCode = 1, StandardOutput = string.Empty, StandardError = browserFailureError }));

        var provider = new MicrosoftGraphTokenProvider(_executor, _logger)
        {
            MsalTokenAcquirerOverride = (_, _, _, _) => Task.FromResult<string?>(null)
        };

        // Act — caller already set useDeviceCode: true
        var token = await provider.GetMgGraphAccessTokenAsync(tenantId, scopes, useDeviceCode: true);

        // Assert
        token.Should().BeNull(
            because: "Connect-MgGraph -UseDeviceCode cannot render its prompt as a child process " +
                     "with redirected stdio, so falling back to it would return no context and hide " +
                     "the real MSAL failure; explicit device code must surface the failure instead");
        await _executor.DidNotReceive().ExecuteWithStreamingAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<Func<string, string?>?>(),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    // ── WAM wrong-tenant self-heal (issue #430) ───────────────────────────────

    private static string BuildJwt(object payload)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        var payloadB64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        return $"header.{payloadB64}.signature";
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_WhenMsalTokenHasWrongTid_ClearsFileAndRetries()
    {
        // Arrange
        var correctTenant = "aaaaaaaa-0000-0000-0000-aaaaaaaaaaaa";
        var wrongTenant   = "bbbbbbbb-0000-0000-0000-bbbbbbbbbbbb";
        var clientAppId   = "87654321-4321-4321-4321-cba987654321";
        var scopes        = new[] { "User.Read" };

        // Write a dummy MSAL cache file to verify it gets deleted on mismatch.
        var msalCachePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AuthenticationConstants.ApplicationName,
            AuthenticationConstants.MsalCacheFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(msalCachePath)!);

        // Back up any pre-existing real MSAL cache so the test does not destroy it.
        string? originalCache = File.Exists(msalCachePath)
            ? await File.ReadAllTextAsync(msalCachePath)
            : null;

        try
        {
            await File.WriteAllTextAsync(msalCachePath, "stale-msal-cache");

            var callCount = 0;
            var provider = new MicrosoftGraphTokenProvider(_executor, _logger)
            {
                MsalTokenAcquirerOverride = (tid, _, _, _) =>
                {
                    callCount++;
                    // First call: wrong tenant (simulates WAM picking stale cached account)
                    // Second call: correct tenant (after cache clear WAM uses the right account)
                    var returnedTid = callCount == 1 ? wrongTenant : correctTenant;
                    return Task.FromResult<string?>(BuildJwt(new { tid = returnedTid }));
                }
            };

            // Act
            var token = await provider.GetMgGraphAccessTokenAsync(correctTenant, scopes, false, clientAppId);

            // Assert — retry was triggered and correct-tenant token returned
            callCount.Should().Be(2,
                because: "a tid mismatch on the first MSAL call must trigger exactly one retry");
            var returnedTid2 = JwtHelper.TryDecodeClaim(token, "tid");
            returnedTid2.Should().Be(correctTenant,
                because: "the token returned after self-heal must be for the configured tenant");

            // MSAL cache file must have been deleted to give WAM a clean slate
            File.Exists(msalCachePath).Should().BeFalse(
                because: "the stale MSAL cache must be removed so WAM re-evaluates account selection on retry");

            // Warning must have been logged
            _logger.Received().Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("Clearing cached credentials")),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>());
        }
        finally
        {
            // Restore the original MSAL cache (or remove the test file if none existed before).
            if (originalCache is null)
            {
                if (File.Exists(msalCachePath)) File.Delete(msalCachePath);
            }
            else
            {
                await File.WriteAllTextAsync(msalCachePath, originalCache);
            }
        }
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_WhenTokenTidMatchesConfiguredTenant_NoRetryOccurs()
    {
        // Arrange — token already has the correct tid; self-heal must not fire.
        var correctTenant = "aaaaaaaa-0000-0000-0000-aaaaaaaaaaaa";
        var clientAppId   = "87654321-4321-4321-4321-cba987654321";
        var scopes        = new[] { "User.Read" };

        var callCount = 0;
        var provider = new MicrosoftGraphTokenProvider(_executor, _logger)
        {
            MsalTokenAcquirerOverride = (_, _, _, _) =>
            {
                callCount++;
                return Task.FromResult<string?>(BuildJwt(new { tid = correctTenant }));
            }
        };

        // Act
        var token = await provider.GetMgGraphAccessTokenAsync(correctTenant, scopes, false, clientAppId);

        // Assert — exactly one MSAL call; no retry
        callCount.Should().Be(1,
            because: "when the returned tid matches the configured tenant no retry should occur");
        token.Should().NotBeNullOrEmpty();

        _logger.DidNotReceive().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("Clearing cached credentials")),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_TokenIssuanceAndCacheHitLogs_RedactTenantIdAndLoginHint()
    {
        const string tenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520";
        const string loginHint = "operator@contoso.onmicrosoft.com";
        const string clientAppId = AuthenticationConstants.WellKnownClientAppId;
        var jwt = BuildJwt(new { tid = tenantId, upn = loginHint, exp = 4070908800L });

        var loggedMessages = new List<string>();
        var logger = Substitute.For<ILogger<MicrosoftGraphTokenProvider>>();
        logger.When(l => l.Log(
                Arg.Any<LogLevel>(),
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()))
            .Do(ci => loggedMessages.Add(ci.ArgAt<object>(2)?.ToString() ?? string.Empty));

        using var provider = new MicrosoftGraphTokenProvider(_executor, logger)
        {
            MsalTokenAcquirerOverride = (_, _, _, _) => Task.FromResult<string?>(jwt)
        };

        // Call twice to exercise both token issuance and cache-hit key logging.
        await provider.GetMgGraphAccessTokenAsync(tenantId, ["User.Read"], clientAppId: clientAppId, loginHint: loginHint);
        await provider.GetMgGraphAccessTokenAsync(tenantId, ["User.Read"], clientAppId: clientAppId, loginHint: loginHint);

        loggedMessages.Should().Contain(m =>
                m.Contains("Graph token issued", StringComparison.Ordinal)
                && m.Contains($"requestedTenant: {LogRedactionService.RedactTenantId(tenantId)}", StringComparison.Ordinal)
                && m.Contains($"observedTenant: {LogRedactionService.RedactTenantId(tenantId)}", StringComparison.Ordinal)
                && m.Contains($"requestedLoginHint: {LogRedactionService.RedactUserIdentifier(loginHint)}", StringComparison.Ordinal)
                && m.Contains($"observedUser: {LogRedactionService.RedactUserIdentifier(loginHint)}", StringComparison.Ordinal)
                && m.Contains("expirySource: jwt-exp", StringComparison.Ordinal),
            because: "token issuance must audit requested vs observed identity and JWT exp source with pseudonyms");
        loggedMessages.Should().Contain(m =>
                m.Contains("Reusing cached Graph token", StringComparison.Ordinal)
                && m.Contains(LogRedactionService.RedactTenantId(tenantId), StringComparison.Ordinal)
                && m.Contains(LogRedactionService.RedactUserIdentifier(loginHint), StringComparison.Ordinal),
            because: "cache-hit diagnostic logs must pseudonymize the tenant and loginHint components of the cache key");
        loggedMessages.Should().NotContain(m => m.Contains(tenantId, StringComparison.OrdinalIgnoreCase),
            because: "raw tenant IDs must never appear in token-provider logs");
        loggedMessages.Should().NotContain(m => m.Contains(loginHint, StringComparison.OrdinalIgnoreCase),
            because: "raw login hints must never appear in token-provider logs");
        loggedMessages.Should().NotContain(m => m.Contains(jwt, StringComparison.Ordinal),
            because: "raw tokens must never be logged");
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_WhenTokenClaimsUnreadableAndDeviceCode_LogsUnknownObservedIdentityCacheFallbackAndResolvedClientApp()
    {
        const string tenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520";
        const string loginHint = "operator@contoso.onmicrosoft.com";

        var loggedMessages = new List<string>();
        var logger = Substitute.For<ILogger<MicrosoftGraphTokenProvider>>();
        logger.When(l => l.Log(
                Arg.Any<LogLevel>(),
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()))
            .Do(ci => loggedMessages.Add(ci.ArgAt<object>(2)?.ToString() ?? string.Empty));

        using var provider = new MicrosoftGraphTokenProvider(_executor, logger)
        {
            MsalTokenAcquirerOverride = (_, _, _, _) => Task.FromResult<string?>("opaque-non-jwt-token")
        };

        await provider.GetMgGraphAccessTokenAsync(
            tenantId, ["User.Read"], useDeviceCode: true, clientAppId: null, loginHint: loginHint);

        loggedMessages.Should().Contain(m =>
                m.Contains("Graph token issued", StringComparison.Ordinal)
                && m.Contains($"requestedLoginHint: {LogRedactionService.RedactUserIdentifier(loginHint)}", StringComparison.Ordinal)
                && m.Contains("observedUser: unknown", StringComparison.Ordinal)
                && m.Contains("observedTenant: unknown", StringComparison.Ordinal)
                && m.Contains($"clientApp: {AuthenticationConstants.GraphPowershellClientId}", StringComparison.Ordinal)
                && m.Contains("expirySource: cache-fallback", StringComparison.Ordinal),
            because: "when token claims cannot be decoded, audit logs must not conflate requested hints with observed token claims, must report cache-fallback expiry, and must log the effective resolved client app ID");
    }

    [Fact]
    public async Task GetMgGraphAccessTokenAsync_PowerShellDefaultPathWithoutClientAppId_LogsJwtAppIdOrWellKnownPowerShellClientId()
    {
        const string tenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520";
        const string customAzp = "99999999-8888-7777-6666-555555555555";
        var jwtWithAzp = BuildJwt(new { tid = tenantId, azp = customAzp, exp = 4070908800L });
        var jwtWithoutAppId = BuildJwt(new { tid = tenantId, exp = 4070908800L });

        var loggedMessages = new List<string>();
        var logger = Substitute.For<ILogger<MicrosoftGraphTokenProvider>>();
        logger.When(l => l.Log(
                Arg.Any<LogLevel>(),
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()))
            .Do(ci => loggedMessages.Add(ci.ArgAt<object>(2)?.ToString() ?? string.Empty));

        // Case 1: PowerShell returns a JWT carrying an azp claim.
        _executor.ExecuteWithStreamingAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string>(),
                Arg.Any<bool>(), Arg.Any<Func<string, string?>?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new CommandResult { ExitCode = 0, StandardOutput = jwtWithAzp, StandardError = string.Empty });

        using var provider = new MicrosoftGraphTokenProvider(_executor, logger);
        await provider.GetMgGraphAccessTokenAsync(tenantId, ["User.Read"], useDeviceCode: false, clientAppId: null);

        loggedMessages.Should().Contain(m =>
                m.Contains("Graph token issued", StringComparison.Ordinal)
                && m.Contains($"clientApp: {LogRedactionService.RedactObjectId(customAzp)}", StringComparison.Ordinal),
            because: "effective clientApp must prefer the issued JWT's appid/azp claim over null when PowerShell acquires the token");
        loggedMessages.Should().NotContain(m => m.Contains("clientApp: (none)", StringComparison.Ordinal),
            because: "successful PowerShell token issuance must never log clientApp: (none)");

        // Case 2: PowerShell returns a JWT without appid/azp; fall back to the Graph PowerShell client ID.
        loggedMessages.Clear();
        provider.ClearTokenCache();
        _executor.ExecuteWithStreamingAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string>(),
                Arg.Any<bool>(), Arg.Any<Func<string, string?>?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new CommandResult { ExitCode = 0, StandardOutput = jwtWithoutAppId, StandardError = string.Empty });

        await provider.GetMgGraphAccessTokenAsync(tenantId, ["User.Read"], useDeviceCode: false, clientAppId: null);

        loggedMessages.Should().Contain(m =>
                m.Contains("Graph token issued", StringComparison.Ordinal)
                && m.Contains($"clientApp: {AuthenticationConstants.GraphPowershellClientId}", StringComparison.Ordinal),
            because: "when PowerShell Connect-MgGraph runs without an explicit clientAppId and the token omits appid/azp, audit logs must attribute issuance to the well-known Graph PowerShell client ID");
    }
}
