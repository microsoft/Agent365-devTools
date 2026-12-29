// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.CommandLine;
using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Commands.DevelopSubcommands;
using Microsoft.Agents.A365.DevTools.Cli.Commands.SetupSubcommands;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Services.Internal;
using Microsoft.Agents.A365.DevTools.Cli.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Identity.Client;
using NSubstitute;
using Xunit;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Services;

/// <summary>
/// Unit and integration tests for <see cref="AuthThrottleAndMonitorService"/> covering device-code
/// sign-in throttling, bootstrap directory lookup throttling, structured security alerting, and
/// rolling-window persistence.
/// </summary>
public class AuthThrottleAndMonitorServiceTests : IDisposable
{
    private const string ValidTenantId = "11111111-1111-1111-1111-111111111111";
    private const string ValidClientAppId = "22222222-2222-2222-2222-222222222222";

    private readonly string _tempStateDir;

    public AuthThrottleAndMonitorServiceTests()
    {
        _tempStateDir = Path.Combine(
            Path.GetTempPath(),
            "A365AuthThrottleTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempStateDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempStateDir))
                Directory.Delete(_tempStateDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = startUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, eventId, formatter(state, exception)));
        }
    }

    private sealed class TestAuthenticationService(
        ILogger<AuthenticationService> logger,
        IAuthThrottleAndMonitorService authThrottle,
        TokenCredential deviceCodeCredential)
        : AuthenticationService(logger, authThrottle)
    {
        public int DeviceCodeCredentialCreations { get; private set; }

        protected override TokenCredential CreateDeviceCodeCredential(string clientId, string tenantId)
        {
            DeviceCodeCredentialCreations++;
            return deviceCodeCredential;
        }
    }

    private sealed class FakeTokenCredential(string token) : TokenCredential
    {
        public int Calls { get; private set; }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Calls++;
            return new AccessToken(token, DateTimeOffset.UtcNow.AddHours(1));
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult(new AccessToken(token, DateTimeOffset.UtcNow.AddHours(1)));
        }
    }

    private sealed class StaticResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> factory) : HttpMessageHandler
    {
        public StaticResponseHandler(Func<HttpResponseMessage> factory)
            : this(_ => factory())
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(factory(request));
    }

    private sealed class FakeMsalTokenAcquirer(
        IReadOnlyList<IAccount> accounts,
        AccessToken? silentToken = null,
        AccessToken? deviceCodeToken = null) : MsalBrowserCredential.IMsalTokenAcquirer
    {
        public int DeviceCodeCalls { get; private set; }

        public Task<IReadOnlyList<IAccount>> GetAccountsAsync() => Task.FromResult(accounts);

        public Task<AccessToken> AcquireTokenSilentAsync(
            string[] scopes, IAccount account, bool forceRefresh, CancellationToken cancellationToken) =>
            Task.FromResult(silentToken ?? throw new InvalidOperationException("No silent token configured."));

        public Task<AccessToken> AcquireOperatingSystemAccountSilentAsync(
            string[] scopes, bool forceRefresh, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AccessToken> AcquireWamAsync(
            string[] scopes, IAccount? account, string? loginHint, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AccessToken> AcquireSystemBrowserAsync(
            string[] scopes, string? loginHint, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AccessToken> AcquireDeviceCodeAsync(
            string[] scopes, ILogger? logger, CancellationToken cancellationToken)
        {
            DeviceCodeCalls++;
            return Task.FromResult(deviceCodeToken ?? throw new InvalidOperationException("No device code token configured."));
        }
    }

    [Fact]
    public async Task EnforceDeviceCodeSignInAsync_EnforcesCooldownAnomalyAlertAndHardRateLimit()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var delays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan d, CancellationToken ct)
        {
            delays.Add(d);
            clock.Advance(d);
            return Task.CompletedTask;
        }

        var logger = new RecordingLogger();
        var events = new List<AuthSecurityEvent>();

        using var service = new AuthThrottleAndMonitorService(
            logger,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                DeviceCodePolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.FromSeconds(10),
                    AnomalyThreshold = 2,
                    MaxAttemptsPerWindow = 3
                }
            },
            timeProvider: clock,
            delayAsync: FakeDelay,
            onSecurityEvent: events.Add);

        // Attempt 1: allowed immediately.
        await service.EnforceDeviceCodeSignInAsync(ValidTenantId, "test-device-code");
        delays.Should().BeEmpty(because: "first attempt must not be delayed");

        // Attempt 2 arrives 3s later -> must wait remaining 7s cooldown and emit Throttled + AnomalyDetected warnings.
        clock.Advance(TimeSpan.FromSeconds(3));
        await service.EnforceDeviceCodeSignInAsync(ValidTenantId, "test-device-code");

        delays.Should().ContainSingle(d => d == TimeSpan.FromSeconds(7),
            because: "rapid repeated device-code sign-ins must enforce the remaining minimum cooldown");
        logger.Entries.Should().Contain(
            e => e.Level == LogLevel.Warning && e.EventId == AuthSecurityEventIds.DeviceCodeThrottled,
            because: "throttling a device-code sign-in must emit a structured security warning event");
        logger.Entries.Should().Contain(
            e => e.Level == LogLevel.Warning && e.EventId == AuthSecurityEventIds.DeviceCodeAnomalyDetected,
            because: "reaching the anomaly threshold must emit a structured security anomaly alert");

        // Attempt 3 after cooldown: allowed (3/3).
        clock.Advance(TimeSpan.FromSeconds(15));
        await service.EnforceDeviceCodeSignInAsync(ValidTenantId, "test-device-code");

        // Attempt 4 within rolling window: hard-blocked with RateLimitExceededException.
        clock.Advance(TimeSpan.FromSeconds(15));
        var act = () => service.EnforceDeviceCodeSignInAsync(ValidTenantId, "test-device-code");
        var ex = (await act.Should().ThrowAsync<RateLimitExceededException>(
            because: "exceeding the rolling-window maximum must hard-block repeated device-code sign-ins")).Which;

        ex.ErrorCode.Should().Be(ErrorCodes.RateLimitExceeded);
        ex.ExitCode.Should().Be(1, because: "rate-limit failures must exit with a non-zero exit code");
        ex.Operation.Should().Be(AuthThrottleOperation.DeviceCodeSignIn);
        ex.AttemptCount.Should().Be(3);
        ex.MaxAttempts.Should().Be(3);
        ex.RetryAfter.Should().BeGreaterThan(TimeSpan.Zero);

        logger.Entries.Should().Contain(
            e => e.Level == LogLevel.Error && e.EventId == AuthSecurityEventIds.DeviceCodeRateLimitExceeded,
            because: "exceeding the device-code rate limit must emit a structured security error alert");
        events.Select(e => e.Kind).Should().Contain(
            [AuthSecurityEventKind.Throttled, AuthSecurityEventKind.AnomalyDetected, AuthSecurityEventKind.RateLimitExceeded]);
    }

    [Fact]
    public async Task EnforceBootstrapQueryAsync_RollingWindowExpiresOldAttempts()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        using var service = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(2),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 2,
                    MaxAttemptsPerWindow = 2
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        await service.EnforceBootstrapQueryAsync(ValidTenantId, "lookup-sp");
        await service.EnforceBootstrapQueryAsync(ValidTenantId, "lookup-app");

        var blocked = () => service.EnforceBootstrapQueryAsync(ValidTenantId, "lookup-sp");
        await blocked.Should().ThrowAsync<RateLimitExceededException>(
            because: "third query inside the 2-minute window must be rejected");

        // Advance past the 2-minute rolling window -> queries are allowed again.
        clock.Advance(TimeSpan.FromMinutes(2).Add(TimeSpan.FromSeconds(1)));
        await service.EnforceBootstrapQueryAsync(ValidTenantId, "lookup-sp");
    }

    [Fact]
    public async Task EnforceAsync_PersistsRollingWindowAcrossInstancesWithoutClobberingOtherOperations()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var options = new AuthThrottleOptions
        {
            PersistToDisk = true,
            StateDirectory = _tempStateDir,
            DeviceCodePolicy = new AuthThrottlePolicy
            {
                Window = TimeSpan.FromMinutes(5),
                MinCooldown = TimeSpan.Zero,
                AnomalyThreshold = 2,
                MaxAttemptsPerWindow = 2
            },
            BootstrapQueryPolicy = new AuthThrottlePolicy
            {
                Window = TimeSpan.FromMinutes(5),
                MinCooldown = TimeSpan.Zero,
                AnomalyThreshold = 2,
                MaxAttemptsPerWindow = 2
            }
        };

        // Process 1 records 1 device-code attempt and 2 bootstrap queries.
        using (var process1 = new AuthThrottleAndMonitorService(NullLogger.Instance, options, clock, (_, _) => Task.CompletedTask))
        {
            await process1.EnforceDeviceCodeSignInAsync(ValidTenantId, "dc-1");
            await process1.EnforceBootstrapQueryAsync(ValidTenantId, "bq-1");
            await process1.EnforceBootstrapQueryAsync(ValidTenantId, "bq-2");
        }

        File.Exists(Path.Combine(_tempStateDir, AuthThrottleAndMonitorService.StateFileName)).Should().BeTrue(
            because: "persistent mode must write rolling-window timestamps into the configured state directory");

        // Process 2 sees Process 1's counts from disk: 3rd bootstrap query is blocked, 2nd device-code succeeds, 3rd device-code is blocked.
        using (var process2 = new AuthThrottleAndMonitorService(NullLogger.Instance, options, clock, (_, _) => Task.CompletedTask))
        {
            var blockedBootstrap = () => process2.EnforceBootstrapQueryAsync(ValidTenantId, "bq-3");
            await blockedBootstrap.Should().ThrowAsync<RateLimitExceededException>(
                because: "rolling-window state persisted by an earlier CLI process must enforce limits across invocations");

            await process2.EnforceDeviceCodeSignInAsync(ValidTenantId, "dc-2");

            var blockedDeviceCode = () => process2.EnforceDeviceCodeSignInAsync(ValidTenantId, "dc-3");
            await blockedDeviceCode.Should().ThrowAsync<RateLimitExceededException>(
                because: "writing bootstrap state must not clobber persisted device-code attempts");
        }
    }

    [Fact]
    public async Task EnforceAsync_WhenStateFileCorruptOrDirectoryUnwritable_FallsBackToInMemoryGracefully()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var corruptFile = Path.Combine(_tempStateDir, AuthThrottleAndMonitorService.StateFileName);
        await File.WriteAllTextAsync(corruptFile, "{ not valid json !!!");

        using var corruptService = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = true,
                StateDirectory = _tempStateDir,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 2,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        await corruptService.EnforceBootstrapQueryAsync(ValidTenantId, "lookup");
        var second = () => corruptService.EnforceBootstrapQueryAsync(ValidTenantId, "lookup");
        await second.Should().ThrowAsync<RateLimitExceededException>(
            because: "corrupt disk state must fall back cleanly to in-memory tracking rather than disabling rate limiting");

        // Point StateDirectory at a regular file so Directory.CreateDirectory fails.
        var fileNotADir = Path.Combine(_tempStateDir, "blocker-file");
        await File.WriteAllTextAsync(fileNotADir, "occupied");

        using var unwritableService = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = true,
                StateDirectory = fileNotADir,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 2,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        await unwritableService.EnforceBootstrapQueryAsync(ValidTenantId, "lookup");
        var secondUnwritable = () => unwritableService.EnforceBootstrapQueryAsync(ValidTenantId, "lookup");
        await secondUnwritable.Should().ThrowAsync<RateLimitExceededException>(
            because: "filesystem write errors must gracefully degrade to in-memory rate limiting instead of crashing");
    }

    [Fact]
    public async Task EnforceAsync_RedactsSensitiveValuesFromStructuredSecurityLogs()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var logger = new RecordingLogger();
        var events = new List<AuthSecurityEvent>();

        using var service = new AuthThrottleAndMonitorService(
            logger,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                DeviceCodePolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask,
            onSecurityEvent: events.Add);

        const string sensitiveUpn = "victim@contoso.onmicrosoft.com";
        await service.EnforceDeviceCodeSignInAsync(sensitiveUpn, "device-code-test");

        logger.Entries.Should().NotBeEmpty();
        logger.Entries.Should().NotContain(
            e => e.Message.Contains(sensitiveUpn, StringComparison.OrdinalIgnoreCase),
            because: "structured security logs must never leak raw UPNs, emails, tokens, or secrets");
        events.Should().OnlyContain(e => e.TenantScope == "redacted",
            because: "email-shaped values passed as tenant scope must be redacted before logging");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task EnforceAsync_WithNullOrWhitespaceAction_ThrowsArgumentException(string? invalidAction)
    {
        using var service = new AuthThrottleAndMonitorService(NullLogger.Instance);

        var act = () => service.EnforceBootstrapQueryAsync(ValidTenantId, invalidAction!);

        await act.Should().ThrowAsync<ArgumentException>(
            because: "required string parameters must be guarded with ArgumentException.ThrowIfNullOrWhiteSpace");
    }

    [Fact]
    public async Task MsalBrowserCredential_ThrottlesDeviceCodeSignIns_WithoutPenalizingSilentCacheHits()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                DeviceCodePolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        // Silent cache hits must NOT consume device-code quota.
        var cachedAccount = Substitute.For<IAccount>();
        cachedAccount.Username.Returns("user@contoso.com");
        var silentAcquirer = new FakeMsalTokenAcquirer(
            accounts: [cachedAccount],
            silentToken: new AccessToken("silent-token", DateTimeOffset.UtcNow.AddHours(1)));

        var silentCredential = new MsalBrowserCredential(
            ValidClientAppId,
            ValidTenantId,
            MsalBrowserCredential.InteractiveAuthenticationMode.DeviceCode,
            silentAcquirer,
            authThrottle: throttle);

        for (int i = 0; i < 3; i++)
        {
            var token = await silentCredential.GetTokenAsync(new TokenRequestContext(["User.Read"]), CancellationToken.None);
            token.Token.Should().Be("silent-token");
        }

        // Actual device-code invocations ARE counted and hard-blocked once quota (1) is exhausted.
        var deviceCodeAcquirer = new FakeMsalTokenAcquirer(
            accounts: [],
            deviceCodeToken: new AccessToken("dc-token", DateTimeOffset.UtcNow.AddHours(1)));

        var dcCredential = new MsalBrowserCredential(
            ValidClientAppId,
            ValidTenantId,
            MsalBrowserCredential.InteractiveAuthenticationMode.DeviceCode,
            deviceCodeAcquirer,
            authThrottle: throttle);

        var first = await dcCredential.GetTokenAsync(new TokenRequestContext(["User.Read"]), CancellationToken.None);
        first.Token.Should().Be("dc-token");

        var secondAct = async () => await dcCredential.GetTokenAsync(new TokenRequestContext(["User.Read"]), CancellationToken.None);
        await secondAct.Should().ThrowAsync<RateLimitExceededException>(
            because: "repeated interactive device-code prompts beyond the policy limit must be blocked");
        deviceCodeAcquirer.DeviceCodeCalls.Should().Be(1,
            because: "blocked device-code attempts must never invoke MSAL AcquireTokenWithDeviceCode");
    }

    [Fact]
    public async Task AuthenticationService_DeviceCodeFlow_PropagatesRateLimitExceededException()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                DeviceCodePolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        var fakeCredential1 = new FakeTokenCredential("eyJhbGciOiJub25lIn0.e30.");
        var authService1 = new TestAuthenticationService(
            NullLogger<AuthenticationService>.Instance,
            throttle,
            fakeCredential1);

        var token = await authService1.GetAccessTokenAsync(
            "https://graph.microsoft.com",
            tenantId: ValidTenantId,
            useInteractiveBrowser: false);
        token.Should().NotBeNullOrWhiteSpace();
        fakeCredential1.Calls.Should().Be(1);

        // A new invocation (or forceRefresh) sharing the same throttle must be blocked before calling Entra.
        var fakeCredential2 = new FakeTokenCredential("eyJhbGciOiJub25lIn0.e30.");
        var authService2 = new TestAuthenticationService(
            NullLogger<AuthenticationService>.Instance,
            throttle,
            fakeCredential2);

        var second = () => authService2.GetAccessTokenAsync(
            "https://graph.microsoft.com",
            tenantId: ValidTenantId,
            useInteractiveBrowser: false);

        await second.Should().ThrowAsync<RateLimitExceededException>(
            because: "AuthenticationService must propagate RateLimitExceededException rather than wrapping it as a generic auth error");
        fakeCredential2.Calls.Should().Be(0,
            because: "blocked device-code attempts must never invoke Entra ID");
    }

    [Fact]
    public async Task AuthenticationService_DeviceCodeFlow_ReusesCredentialAcrossAudiences_AndChargesActualInteractiveReprompt()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var recordedAttempts = 0;
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                DeviceCodePolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask,
            onSecurityEvent: evt =>
            {
                if (evt.Operation == AuthThrottleOperation.DeviceCodeSignIn && evt.Kind == AuthSecurityEventKind.AttemptRecorded)
                    recordedAttempts++;
            });

        var fakeCredential = new FakeTokenCredential("eyJhbGciOiJub25lIn0.e30.");
        var authService = new TestAuthenticationService(
            NullLogger<AuthenticationService>.Instance,
            throttle,
            fakeCredential);

        await authService.GetAccessTokenAsync("00000000-0000-0000-0000-000000000001", tenantId: ValidTenantId, useInteractiveBrowser: false);
        await authService.GetAccessTokenAsync("00000000-0000-0000-0000-000000000002", tenantId: ValidTenantId, useInteractiveBrowser: false);

        authService.DeviceCodeCredentialCreations.Should().Be(1,
            because: "multi-audience device-code runs must reuse the authenticated DeviceCodeCredential so subsequent audiences acquire silently");
        recordedAttempts.Should().Be(1,
            because: "silent token acquisition on the reused credential must not charge an extra device-code prompt");

        // If MSAL later invokes DeviceCodeCallback for an unexpected interactive re-prompt, it MUST be charged and blocked!
        var repromptAct = () => authService.OnDeviceCodePromptAsync(ValidTenantId, CancellationToken.None);
        await repromptAct.Should().ThrowAsync<RateLimitExceededException>(
            because: "every actual interactive DeviceCodeCallback invocation must be charged and enforced by the throttle");
    }

    [Fact]
    public async Task AuthenticationService_DeviceCodeBatchScopeWithForceRefresh_ResetsPriorSessionOnceAndReusesAcrossAudiences()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var recordedAttempts = 0;
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                DeviceCodePolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 3,
                    MaxAttemptsPerWindow = 5
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask,
            onSecurityEvent: evt =>
            {
                if (evt.Operation == AuthThrottleOperation.DeviceCodeSignIn && evt.Kind == AuthSecurityEventKind.AttemptRecorded)
                    recordedAttempts++;
            });

        var fakeCredential = new FakeTokenCredential("eyJhbGciOiJub25lIn0.e30.");
        var authService = new TestAuthenticationService(
            NullLogger<AuthenticationService>.Instance,
            throttle,
            fakeCredential);

        // Warm an initial session first.
        await authService.GetAccessTokenAsync("00000000-0000-0000-0000-000000000001", tenantId: ValidTenantId, useInteractiveBrowser: false);
        authService.DeviceCodeCredentialCreations.Should().Be(1);
        recordedAttempts.Should().Be(1);

        // Now run a 7-audience forced refresh batch: it must reset the prior session ONCE and reuse the fresh session for all 7 audiences.
        using (authService.BeginDeviceCodeBatchScope())
        {
            for (int i = 1; i <= 7; i++)
            {
                await authService.GetAccessTokenAsync(
                    $"00000000-0000-0000-0000-{i:D12}",
                    tenantId: ValidTenantId,
                    forceRefresh: true,
                    useInteractiveBrowser: false);
            }
        }

        authService.DeviceCodeCredentialCreations.Should().Be(2,
            because: "forceRefresh inside a multi-audience batch must reset the cached DeviceCodeCredential once rather than once per audience");
        recordedAttempts.Should().Be(2,
            because: "all 7 audiences in the forced-refresh batch must share one interactive device-code quota charge");
        fakeCredential.Calls.Should().Be(8,
            because: "1 initial call plus 7 audience token acquisitions must all execute against the credential");
    }

    [Fact]
    public async Task EnforceAsync_WithPreCanceledToken_ThrowsOperationCanceledWithoutConsumingQuota()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                DeviceCodePolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 1
                },
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();

        var canceledDeviceCode = () => throttle.EnforceDeviceCodeSignInAsync(ValidTenantId, "dc", canceledCts.Token);
        await canceledDeviceCode.Should().ThrowAsync<OperationCanceledException>(
            because: "pre-canceled auth requests must abort immediately before recording an attempt");

        var canceledBootstrap = () => throttle.EnforceBootstrapQueryAsync(ValidTenantId, "bq", canceledCts.Token);
        await canceledBootstrap.Should().ThrowAsync<OperationCanceledException>(
            because: "pre-canceled bootstrap requests must abort immediately before recording an attempt");

        // Full quota (1 each) must still be available because canceled calls consumed nothing.
        await throttle.EnforceDeviceCodeSignInAsync(ValidTenantId, "dc-real");
        await throttle.EnforceBootstrapQueryAsync(ValidTenantId, "bq-real");
    }

    [Fact]
    public async Task EnforceAsync_WhenCrossProcessLockHeldByAnotherProcess_FailsClosedWithBenignMessageWithoutTouchingStateFile()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var statePath = Path.Combine(_tempStateDir, AuthThrottleAndMonitorService.StateFileName);
        var lockPath = Path.Combine(_tempStateDir, AuthThrottleAndMonitorService.LockFileName);
        const string sentinelJson = """{"DeviceCodeSignInsByTenant":{},"BootstrapQueriesByTenant":{}}""";
        await File.WriteAllTextAsync(statePath, sentinelJson);

        // Hold the cross-process lock exclusively to simulate another process inside the critical section.
        using var heldLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var logger = new RecordingLogger();
        var emittedEvents = new List<AuthSecurityEvent>();
        using var throttle = new AuthThrottleAndMonitorService(
            logger,
            new AuthThrottleOptions
            {
                PersistToDisk = true,
                StateDirectory = _tempStateDir,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 5,
                    MaxAttemptsPerWindow = 5
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask,
            onSecurityEvent: emittedEvents.Add,
            maxCrossProcessLockAttempts: 2);

        var act = () => throttle.EnforceBootstrapQueryAsync(ValidTenantId, "contended-lookup");

        var ex = (await act.Should().ThrowAsync<RateLimitExceededException>(
            because: "when cross-process lock acquisition times out under contention the service must fail closed rather than touching shared state unlocked")).Which;
        ex.IsLockContention.Should().BeTrue(
            because: "lock contention must be distinguished from a quota violation");
        ex.IssueDescription.Should().Contain("Another 'a365' CLI process",
            because: "lock contention from a concurrent CLI invocation must report a benign contention message");
        ex.IssueDescription.Should().NotContain("rate limit exceeded",
            because: "lock contention is not a rate-limit abuse event");
        emittedEvents.Should().BeEmpty(
            because: "benign lock contention must not emit a RateLimitExceeded security alert");
        logger.Entries.Should().NotContain(e => e.Message.Contains("Security alert", StringComparison.OrdinalIgnoreCase),
            because: "concurrent CLI lock contention must not log a Security alert");
        (await File.ReadAllTextAsync(statePath)).Should().Be(sentinelJson,
            because: "the persisted state file must never be overwritten without holding the cross-process lock");
    }

    [Fact]
    public async Task EnforceAsync_WithSymlinkOrJunctionStateDirectory_RejectsBeforeCreatingOrChangingTargetPermissions()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var targetDir = Path.Combine(_tempStateDir, "real-target");
        Directory.CreateDirectory(targetDir);

        UnixFileMode? originalUnixMode = null;
        if (!OperatingSystem.IsWindows())
        {
            originalUnixMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            File.SetUnixFileMode(targetDir, originalUnixMode.Value);
        }

        var linkDir = Path.Combine(_tempStateDir, "linked-state");
        Directory.CreateDirectory(linkDir);
        FileSystemLinks.ReplaceWithDirectoryLink(linkDir, targetDir);

        // Direct symlink/junction state directory must be rejected before creating files or running chmod.
        AuthThrottleAndMonitorService.TryEnsureOwnerOnlyDirectory(linkDir).Should().BeFalse(
            because: "TryEnsureOwnerOnlyDirectory must reject a symbolic link or junction before creating or changing permissions");

        // Nested child below a symlink/junction parent must also be rejected before Directory.CreateDirectory traverses it.
        var nestedUnderLink = Path.Combine(linkDir, "nested", "state");
        AuthThrottleAndMonitorService.TryEnsureOwnerOnlyDirectory(nestedUnderLink).Should().BeFalse(
            because: "creating directories beneath a symlinked parent would write into the link target");
        Directory.Exists(Path.Combine(targetDir, "nested")).Should().BeFalse(
            because: "no directory may be created inside the symlink target");

        using var service = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = true,
                StateDirectory = linkDir,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 5,
                    MaxAttemptsPerWindow = 2
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        await service.EnforceBootstrapQueryAsync(ValidTenantId, "symlink-test-1");
        await service.EnforceBootstrapQueryAsync(ValidTenantId, "symlink-test-2");

        Directory.GetFileSystemEntries(targetDir).Should().BeEmpty(
            because: "neither lock files nor throttle state files may be created through a symlinked state directory");

        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(targetDir).Should().Be(originalUnixMode!.Value,
                because: "rejecting a symlinked state directory must happen before SetUnixFileMode so the target directory's permissions remain untouched");
        }

        // In-memory quota tracking must still enforce the cap even when disk persistence is rejected.
        var third = () => service.EnforceBootstrapQueryAsync(ValidTenantId, "symlink-test-3");
        await third.Should().ThrowAsync<RateLimitExceededException>(
            because: "rejecting a symlinked state directory must degrade cleanly to in-memory quota enforcement");

        // Pre-existing descendant below a symlinked grandparent (linked-grandparent/existing/state) must also be rejected.
        var existingTargetChild = Path.Combine(targetDir, "existing", "state");
        Directory.CreateDirectory(existingTargetChild);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(existingTargetChild, originalUnixMode!.Value);
        }

        var existingUnderLinkedGrandparent = Path.Combine(linkDir, "existing", "state");
        Directory.Exists(existingUnderLinkedGrandparent).Should().BeTrue(
            because: "this regression case specifically targets an already-existing directory two levels below a symlinked grandparent");

        AuthThrottleAndMonitorService.TryEnsureOwnerOnlyDirectory(existingUnderLinkedGrandparent).Should().BeFalse(
            because: "walking every ancestor up to root must catch a symlinked grandparent even when all descendant directories already exist");

        using var grandparentService = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = true,
                StateDirectory = existingUnderLinkedGrandparent,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 5,
                    MaxAttemptsPerWindow = 2
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        await grandparentService.EnforceBootstrapQueryAsync(ValidTenantId, "grandparent-link-1");

        Directory.GetFileSystemEntries(existingTargetChild).Should().BeEmpty(
            because: "no lock or state files may be written through an existing descendant below a symlinked grandparent");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(existingTargetChild).Should().Be(originalUnixMode!.Value,
                because: "rejecting a symlinked grandparent must prevent SetUnixFileMode from altering the pre-existing target descendant");
        }
    }

    [Fact]
    public async Task EnforceAsync_WithMaxAttemptsAboveDefaultHistoryTrim_EnforcesConfiguredCapAt205()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        using var service = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = true,
                StateDirectory = _tempStateDir,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 200,
                    MaxAttemptsPerWindow = 205
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        for (int i = 0; i < 205; i++)
        {
            await service.EnforceBootstrapQueryAsync(ValidTenantId, $"cap-{i}");
        }

        var act = () => service.EnforceBootstrapQueryAsync(ValidTenantId, "cap-206");
        var ex = (await act.Should().ThrowAsync<RateLimitExceededException>(
            because: "retained timestamp history must scale with MaxAttemptsPerWindow so policies above 200 still enforce their configured cap")).Which;
        ex.AttemptCount.Should().Be(205);
        ex.MaxAttempts.Should().Be(205);
    }

    [Fact]
    public void Constructor_WithMaxAttemptsExceedingUpperBound_ThrowsArgumentOutOfRangeException()
    {
        var act = () => new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 100,
                    MaxAttemptsPerWindow = 10_001
                }
            });

        act.Should().Throw<ArgumentOutOfRangeException>(
            because: "unreasonably large MaxAttemptsPerWindow ceilings must be rejected by ValidatePolicy");
    }

    [Fact]
    public async Task GraphApiService_AmbientSpLookup200_DoesNotMaskResolvedClientApp403Validation()
    {
        var callCount = 0;
        using var handler = new StaticResponseHandler(_ =>
        {
            callCount++;
            if (callCount == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"value":[{"id":"sp-ambient"}]}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"error":{"code":"Authorization_RequestDenied"}}""", Encoding.UTF8, "application/json")
            };
        });

        var auth = Substitute.For<IAuthenticationService>();
        auth.GetAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(Task.FromResult("ambient-token"));

        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(Task.FromResult<string?>("resolved-client-token"));

        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graph = new GraphApiService(
            NullLogger<GraphApiService>.Instance,
            executor,
            auth,
            handler,
            tokenProvider: tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            graphBaseUrl: null,
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0),
            agentRegistryRetryDelay: TimeSpan.Zero,
            authThrottle: AuthThrottleAndMonitorService.CreateInMemory())
        {
            CustomClientAppId = ValidClientAppId
        };

        var ambient = await graph.LookupServicePrincipalByAppIdWithResponseAsync(
            ValidTenantId, ValidClientAppId, CancellationToken.None, GraphAuthenticationMode.Ambient);
        ambient.IsSuccess.Should().BeTrue();
        ambient.ServicePrincipalId.Should().Be("sp-ambient");

        var resolved = await graph.LookupServicePrincipalByAppIdWithResponseAsync(
            ValidTenantId, ValidClientAppId, CancellationToken.None, GraphAuthenticationMode.ResolvedClientApp);

        resolved.IsSuccess.Should().BeFalse(
            because: "an earlier Ambient SP lookup cache entry must never satisfy or mask a ResolvedClientApp Graph authorization check");
        resolved.StatusCode.Should().Be(403);
        callCount.Should().Be(2);
    }

    [Fact]
    public async Task GraphApiService_BootstrapLookups_EnforceRateLimitAndPropagateException()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 2,
                    MaxAttemptsPerWindow = 2
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        using var handler = new StaticResponseHandler(() =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"value":[{"id":"sp-1","appId":"22222222-2222-2222-2222-222222222222"}]}""", Encoding.UTF8, "application/json")
            });

        var auth = Substitute.For<IAuthenticationService>();
        auth.GetAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(Task.FromResult("fake-token"));

        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graphService = new GraphApiService(
            NullLogger<GraphApiService>.Instance,
            executor,
            auth,
            handler,
            tokenProvider: null,
            loginHintResolver: () => Task.FromResult<string?>(null),
            graphBaseUrl: null,
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0),
            agentRegistryRetryDelay: TimeSpan.Zero,
            authThrottle: throttle);

        var sp = await graphService.LookupServicePrincipalByAppIdWithResponseAsync(ValidTenantId, ValidClientAppId);
        sp.IsSuccess.Should().BeTrue();

        var app = await graphService.LookupApplicationByAppIdWithResponseAsync(ValidTenantId, ValidClientAppId);
        app.IsSuccess.Should().BeTrue();

        var third = () => graphService.FindApplicationByDisplayNameAsync(ValidTenantId, "Agent 365 CLI");
        await third.Should().ThrowAsync<RateLimitExceededException>(
            because: "bootstrap SP and application queries in GraphApiService must enforce the shared rate limit and propagate RateLimitExceededException");
    }

    [Fact]
    public async Task BlueprintLookupService_EnforcesBootstrapQueryRateLimit_WithoutSwallowingException()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        var graph = Substitute.ForPartsOf<GraphApiService>();
        graph.GraphGetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((System.Text.Json.JsonDocument?)null);

        var lookupService = new BlueprintLookupService(
            NullLogger<BlueprintLookupService>.Instance,
            graph,
            throttle);

        var first = await lookupService.GetApplicationByObjectIdAsync(ValidTenantId, "obj-1");
        first.Found.Should().BeFalse();

        var second = () => lookupService.GetServicePrincipalByObjectIdAsync(ValidTenantId, "sp-1");
        await second.Should().ThrowAsync<RateLimitExceededException>(
            because: "BlueprintLookupService must not swallow RateLimitExceededException as a not-found lookup result");
    }

    [Fact]
    public async Task BootstrapConfigResolver_EnforcesBootstrapQueryRateLimit()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        var configService = Substitute.For<IConfigService>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        executor.ExecuteAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "AzureCloud", StandardError = string.Empty }));

        var graph = Substitute.ForPartsOf<GraphApiService>();
        graph.LookupServicePrincipalByAppIdWithResponseAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.ServicePrincipalLookupResult
            {
                IsSuccess = true,
                ServicePrincipalId = "sp-1",
                StatusCode = 200
            });

        var resolver = new BootstrapConfigResolver(
            configService,
            executor,
            graph,
            NullLoggerFactory.Instance,
            throttle);

        var nonExistentConfig = new FileInfo(Path.Combine(_tempStateDir, "a365.config.json"));
        var first = await resolver.ResolveAsync("TestAgent", ValidTenantId, nonExistentConfig);
        first.Should().NotBeNull();

        var second = () => resolver.ResolveAsync("TestAgent", ValidTenantId, nonExistentConfig);
        await second.Should().ThrowAsync<RateLimitExceededException>(
            because: "repeated bootstrap config resolutions must be hard-blocked when the rolling-window limit is exceeded");
    }

    [Fact]
    public async Task EnforceAsync_ScopesRollingWindowByTenant_SoTenantADoesNotBlockTenantB()
    {
        const string tenantA = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string tenantB = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        using var service = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = true,
                StateDirectory = _tempStateDir,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        await service.EnforceBootstrapQueryAsync(tenantA, "lookup");

        var blockedTenantA = () => service.EnforceBootstrapQueryAsync(tenantA, "lookup");
        await blockedTenantA.Should().ThrowAsync<RateLimitExceededException>(
            because: "tenant A exhausted its rolling-window quota");

        await service.EnforceBootstrapQueryAsync(tenantB, "lookup");
    }

    [Fact]
    public async Task EnforceAsync_InvokesMonitoringCallbackOutsideGate_PreventingReentrancyDeadlock()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        AuthThrottleAndMonitorService? service = null;
        var reentrantCompleted = false;

        service = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                DeviceCodePolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 5
                },
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 5,
                    MaxAttemptsPerWindow = 5
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask,
            onSecurityEvent: evt =>
            {
                if (evt.Operation == AuthThrottleOperation.DeviceCodeSignIn && !reentrantCompleted)
                {
                    // Re-enter synchronously from callback; would deadlock if _gate were held.
                    service!.EnforceBootstrapQueryAsync(ValidTenantId, "reentrant-check").GetAwaiter().GetResult();
                    reentrantCompleted = true;
                }
            });

        using (service)
        {
            await service.EnforceDeviceCodeSignInAsync(ValidTenantId, "initial");
        }

        reentrantCompleted.Should().BeTrue(
            because: "security monitoring callbacks must execute after releasing _gate so reentrant handlers cannot deadlock");
    }

    [Fact]
    public async Task EnforceAsync_RechecksCooldownOnWakeUp_WhenAnotherCallerAdmittedDuringSleep()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var delays = new List<TimeSpan>();
        AuthThrottleAndMonitorService? service = null;
        var injectedInterloper = false;

        Task FakeDelay(TimeSpan wait, CancellationToken ct)
        {
            delays.Add(wait);
            clock.Advance(wait);
            if (!injectedInterloper)
            {
                // Simulate another caller sneaking in right as the first cooldown expires.
                injectedInterloper = true;
                service!.EnforceDeviceCodeSignInAsync(ValidTenantId, "interloper").GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromSeconds(2));
            }

            return Task.CompletedTask;
        }

        service = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                DeviceCodePolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.FromSeconds(10),
                    AnomalyThreshold = 5,
                    MaxAttemptsPerWindow = 5
                }
            },
            timeProvider: clock,
            delayAsync: FakeDelay);

        using (service)
        {
            await service.EnforceDeviceCodeSignInAsync(ValidTenantId, "attempt-1");
            clock.Advance(TimeSpan.FromSeconds(4));

            // Attempt 2 waits 6s; interloper enters at T+10s; attempt 2 wakes at T+12s and must wait remaining 8s!
            await service.EnforceDeviceCodeSignInAsync(ValidTenantId, "attempt-2");
        }

        delays.Should().Equal([TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(8)],
            because: "on wake-up the service must loop and re-check minimum cooldown, not admit immediately after a single sleep");
    }

    [Fact]
    public async Task EnforceAsync_CrossProcessLockFileSerializesConcurrentPersistentInstances()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var options = new AuthThrottleOptions
        {
            PersistToDisk = true,
            StateDirectory = _tempStateDir,
            BootstrapQueryPolicy = new AuthThrottlePolicy
            {
                Window = TimeSpan.FromMinutes(5),
                MinCooldown = TimeSpan.Zero,
                AnomalyThreshold = 10,
                MaxAttemptsPerWindow = 3
            }
        };

        var instances = Enumerable.Range(0, 8)
            .Select(_ => new AuthThrottleAndMonitorService(NullLogger.Instance, options, clock, (_, _) => Task.CompletedTask))
            .ToArray();

        try
        {
            using var startBarrier = new Barrier(instances.Length);
            var admitted = 0;
            var blocked = 0;
            var lockContentionFailures = 0;

            // Spawn dedicated OS threads gated behind a Barrier so all 8 instances truly race on the lock file.
            var tasks = instances.Select((svc, idx) => Task.Factory.StartNew(async () =>
            {
                startBarrier.SignalAndWait(TimeSpan.FromSeconds(10)).Should().BeTrue(
                    because: "all 8 concurrent workers must release together to create real cross-process lock contention");
                try
                {
                    await svc.EnforceBootstrapQueryAsync(ValidTenantId, $"proc-{idx}");
                    Interlocked.Increment(ref admitted);
                }
                catch (RateLimitExceededException ex)
                {
                    if (ex.IsLockContention)
                    {
                        Interlocked.Increment(ref lockContentionFailures);
                    }
                    else
                    {
                        Interlocked.Increment(ref blocked);
                    }
                }
            }, TaskCreationOptions.LongRunning).Unwrap()).ToArray();

            await Task.WhenAll(tasks);

            lockContentionFailures.Should().Be(0,
                because: "serialized cross-process lock acquisition should complete cleanly without timing out under 8-way contention");
            admitted.Should().Be(3,
                because: "the cross-process lock file must serialize read-check-reserve-write across concurrent instances so exact quota is never exceeded");
            blocked.Should().Be(5,
                because: "all attempts beyond MaxAttemptsPerWindow = 3 must be rejected by the quota cap");
            File.Exists(Path.Combine(_tempStateDir, AuthThrottleAndMonitorService.LockFileName)).Should().BeTrue(
                because: "cross-process synchronization must use the dedicated lock file");
        }
        finally
        {
            foreach (var svc in instances)
                svc.Dispose();
        }
    }

    [Fact]
    public async Task BootstrapConfigResolver_WithRealGraphApiService_ChargesSingleBootstrapQuery()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var recordedAttempts = 0;
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 10,
                    MaxAttemptsPerWindow = 10
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask,
            onSecurityEvent: evt =>
            {
                if (evt.Operation == AuthThrottleOperation.BootstrapQuery && evt.Kind == AuthSecurityEventKind.AttemptRecorded)
                    recordedAttempts++;
            });

        using var handler = new StaticResponseHandler(() =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"value":[{"id":"fp-sp-1"}]}""", Encoding.UTF8, "application/json")
            });

        var auth = Substitute.For<IAuthenticationService>();
        auth.GetAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(Task.FromResult("fake-token"));

        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        executor.ExecuteAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "AzureCloud", StandardError = string.Empty }));

        var graph = new GraphApiService(
            NullLogger<GraphApiService>.Instance,
            executor,
            auth,
            handler,
            tokenProvider: null,
            loginHintResolver: () => Task.FromResult<string?>(null),
            graphBaseUrl: null,
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0),
            agentRegistryRetryDelay: TimeSpan.Zero,
            authThrottle: throttle);

        var resolver = new BootstrapConfigResolver(
            Substitute.For<IConfigService>(),
            executor,
            graph,
            NullLoggerFactory.Instance,
            throttle);

        var result = await resolver.ResolveAsync("MyAgent", ValidTenantId, new FileInfo(Path.Combine(_tempStateDir, "missing.json")));

        result.Should().NotBeNull();
        recordedAttempts.Should().Be(1,
            because: "BootstrapConfigResolver and GraphApiService must not double-charge a single bootstrap resolution");
    }

    [Fact]
    public async Task GraphApiService_CachesPositiveSpLookups_AndSteadyStateBulkGrantsDoNotTriggerBootstrapAlerts()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var bootstrapEvents = new List<AuthSecurityEvent>();
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 3,
                    MaxAttemptsPerWindow = 5
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask,
            onSecurityEvent: bootstrapEvents.Add);

        var httpCalls = 0;
        using var handler = new StaticResponseHandler(req =>
        {
            var path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Contains("oauth2PermissionGrants", StringComparison.OrdinalIgnoreCase)
                || path.Contains("appRoleAssignments", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"value":[]}""", Encoding.UTF8, "application/json")
                };
            }

            var call = Interlocked.Increment(ref httpCalls);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"value":[{"id":"sp-{{call}}","appRoles":[]}]}""", Encoding.UTF8, "application/json")
            };
        });

        var auth = Substitute.For<IAuthenticationService>();
        auth.GetAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(Task.FromResult("fake-token"));

        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graph = new GraphApiService(
            NullLogger<GraphApiService>.Instance,
            executor,
            auth,
            handler,
            tokenProvider: null,
            loginHintResolver: () => Task.FromResult<string?>(null),
            graphBaseUrl: null,
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0),
            agentRegistryRetryDelay: TimeSpan.Zero,
            authThrottle: throttle);

        // Repeated identical Ambient lookups hit the Ambient partition (1 HTTP call, 1 throttle charge);
        // ResolvedClientApp uses its own partition and caches subsequent identical ResolvedClientApp lookups.
        var sp1 = await graph.LookupServicePrincipalByAppIdWithResponseAsync(ValidTenantId, ValidClientAppId);
        var sp2 = await graph.LookupServicePrincipalByAppIdWithResponseAsync(ValidTenantId, ValidClientAppId);
        var sp3 = await graph.LookupServicePrincipalByAppIdAsync(ValidTenantId, ValidClientAppId);
        var sp4 = await graph.LookupServicePrincipalByAppIdAsync(ValidTenantId, ValidClientAppId);

        sp1.ServicePrincipalId.Should().Be("sp-1");
        sp2.ServicePrincipalId.Should().Be("sp-1",
            because: "identical Ambient lookups for the same (tenantId, appId, endpoint) must reuse the Ambient cache entry");
        sp3.Should().Be("sp-2",
            because: "ResolvedClientApp lookups must be partitioned separately from Ambient lookups so auth modes never bleed");
        sp4.Should().Be("sp-2",
            because: "repeated identical ResolvedClientApp lookups must reuse the ResolvedClientApp cache entry");
        httpCalls.Should().Be(2,
            because: "each auth-mode partition makes one Graph call and serves subsequent identical lookups from cache");
        bootstrapEvents.Count(e => e.Kind == AuthSecurityEventKind.AttemptRecorded).Should().Be(2,
            because: "cached lookups make no Graph call and must not consume bootstrap query quota");

        // Steady-state bulk grant inspection across 12 resources must NOT trigger bootstrap anomaly alerts or rate limits.
        var blueprintService = new AgentBlueprintService(NullLogger<AgentBlueprintService>.Instance, graph);
        var resourceAppIds = Enumerable.Range(1, 12)
            .Select(i => $"00000000-0000-0000-0000-{i:D12}")
            .ToArray();

        var grants = await blueprintService.GetBlueprintSpGrantsAsync(ValidTenantId, ValidClientAppId, resourceAppIds);

        grants.Should().NotBeNull();
        bootstrapEvents.Should().NotContain(e => e.Kind == AuthSecurityEventKind.AnomalyDetected,
            because: "steady-state bulk permission-grant queries across 10+ MCP resources must not trigger false bootstrap security alerts");
    }

    [Fact]
    public async Task DownstreamServicesAndOrchestrators_PropagateRateLimitExceededExceptionWithoutSwallowing()
    {
        var exhaustedThrottle = Substitute.For<IAuthThrottleAndMonitorService>();
        exhaustedThrottle.EnforceBootstrapQueryAsync(Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new RateLimitExceededException(
                AuthThrottleOperation.BootstrapQuery, 30, 30, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(60)));

        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graph = new GraphApiService(
            NullLogger<GraphApiService>.Instance,
            executor,
            Substitute.For<IAuthenticationService>(),
            handler: null,
            tokenProvider: null,
            loginHintResolver: () => Task.FromResult<string?>(null),
            graphBaseUrl: null,
            retryHelper: null,
            agentRegistryRetryDelay: TimeSpan.Zero,
            authThrottle: exhaustedThrottle);

        // ClientAppValidator (first-party path) must propagate RateLimitExceededException.
        var validator = new ClientAppValidator(NullLogger<ClientAppValidator>.Instance, graph);
        var validatorAct = () => validator.EnsureValidClientAppAsync(
            AuthenticationConstants.WellKnownClientAppId, ValidTenantId);
        await validatorAct.Should().ThrowAsync<RateLimitExceededException>(
            because: "ClientAppValidator must propagate RateLimitExceededException rather than wrapping it into ClientAppValidationException");

        // AgentBlueprintService.GrantAppRoleAssignmentsAsync must propagate RateLimitExceededException.
        var throwingGraph = Substitute.ForPartsOf<GraphApiService>();
        throwingGraph.LookupServicePrincipalByAppIdAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>())
            .Returns<Task<string?>>(_ => throw new RateLimitExceededException(
                AuthThrottleOperation.BootstrapQuery, 30, 30, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(60)));

        var blueprintService = new AgentBlueprintService(NullLogger<AgentBlueprintService>.Instance, throwingGraph);
        var grantAct = () => blueprintService.GrantAppRoleAssignmentAsync(
            ValidTenantId, "bp-sp-1", ValidClientAppId, ["Role.Read"], ["AppRoleAssignment.ReadWrite.All"]);
        await grantAct.Should().ThrowAsync<RateLimitExceededException>(
            because: "AgentBlueprintService must not swallow RateLimitExceededException into a failed grant result");

        // BatchPermissionsOrchestrator must propagate RateLimitExceededException.
        throwingGraph.GraphGetAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>())
            .Returns<Task<JsonDocument?>>(_ => throw new RateLimitExceededException(
                AuthThrottleOperation.DeviceCodeSignIn, 5, 5, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(60)));
        var batchAct = () => BatchPermissionsOrchestrator.ConfigureAllPermissionsAsync(
            throwingGraph,
            blueprintService,
            new Agent365Config { TenantId = ValidTenantId, ClientAppId = ValidClientAppId, AgentBlueprintId = ValidClientAppId },
            ValidClientAppId,
            ValidTenantId,
            [new ResourcePermissionSpec(ValidClientAppId, "TestResource", ["User.Read"], SetInheritable: true)],
            NullLogger.Instance,
            setupResults: null,
            ct: CancellationToken.None);
        await batchAct.Should().ThrowAsync<RateLimitExceededException>(
            because: "BatchPermissionsOrchestrator must propagate RateLimitExceededException instead of logging a warning and continuing");

        // DelegatedConsentService must propagate RateLimitExceededException.
        var consentGraph = Substitute.ForPartsOf<GraphApiService>();
        consentGraph.GetGraphAccessTokenAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
            .Returns<Task<string?>>(_ => throw new RateLimitExceededException(
                AuthThrottleOperation.DeviceCodeSignIn, 5, 5, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(60)));
        var consentService = new DelegatedConsentService(NullLogger.Instance, consentGraph);
        var consentAct = () => consentService.EnsureBlueprintPermissionGrantAsync(ValidClientAppId, ValidTenantId);
        await consentAct.Should().ThrowAsync<RateLimitExceededException>(
            because: "DelegatedConsentService must propagate RateLimitExceededException instead of returning false");

        // ClientAppValidator.ValidateFirstPartyTokenScopesAsync must propagate RateLimitExceededException.
        var firstPartyGraph = Substitute.ForPartsOf<GraphApiService>();
        firstPartyGraph.LookupServicePrincipalByAppIdWithResponseAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<GraphAuthenticationMode>())
            .Returns(new GraphApiService.ServicePrincipalLookupResult { IsSuccess = true, ServicePrincipalId = "fp-sp", StatusCode = 200 });
        firstPartyGraph.GetClientAppAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns<Task<string?>>(_ => throw new RateLimitExceededException(
                AuthThrottleOperation.DeviceCodeSignIn, 5, 5, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(60)));
        var scopeValidator = new ClientAppValidator(NullLogger<ClientAppValidator>.Instance, firstPartyGraph);
        var scopeValidatorAct = () => scopeValidator.EnsureValidClientAppAsync(
            AuthenticationConstants.WellKnownClientAppId, ValidTenantId);
        await scopeValidatorAct.Should().ThrowAsync<RateLimitExceededException>(
            because: "ClientAppValidator.ValidateFirstPartyTokenScopesAsync must propagate RateLimitExceededException without wrapping");

        // BlueprintSubcommand.EnsureAdminConsentAsync must propagate RateLimitExceededException.
        var adminConsentAct = () => BlueprintSubcommand.EnsureAdminConsentAsync(
            NullLogger.Instance,
            executor,
            throwingGraph,
            blueprintService,
            ValidTenantId,
            ValidClientAppId,
            "bp-sp-1",
            new Agent365Config { TenantId = ValidTenantId, ClientAppId = ValidClientAppId },
            CancellationToken.None);
        await adminConsentAct.Should().ThrowAsync<RateLimitExceededException>(
            because: "BlueprintSubcommand.EnsureAdminConsentAsync must propagate RateLimitExceededException rather than treating it as non-fatal");

        // PermissionsSubcommand.ConfigureCustomPermissionsAsync must propagate RateLimitExceededException.
        var customPermConfig = new Agent365Config
        {
            TenantId = ValidTenantId,
            ClientAppId = ValidClientAppId,
            AgentBlueprintId = ValidClientAppId,
            CustomBlueprintPermissions =
            [
                new CustomResourcePermission
                {
                    ResourceAppId = ValidClientAppId,
                    ResourceName = "CustomApi",
                    Scopes = ["Custom.Read"]
                }
            ]
        };
        var customPermAct = () => PermissionsSubcommand.ConfigureCustomPermissionsAsync(
            Path.Combine(_tempStateDir, "a365.config.json"),
            NullLogger.Instance,
            Substitute.For<IConfigService>(),
            executor,
            throwingGraph,
            blueprintService,
            customPermConfig,
            isSetupAll: false);
        await customPermAct.Should().ThrowAsync<RateLimitExceededException>(
            because: "PermissionsSubcommand.ConfigureCustomPermissionsAsync must propagate RateLimitExceededException instead of returning false");
    }

    [Fact]
    public void Program_ShouldSkipStartupClientAppResolution_SkipsLogsAndOfflineCommands()
    {
        Program.ShouldSkipStartupClientAppResolution(["logs", "export"], "logs").Should().BeTrue(
            because: "local diagnostic commands like 'a365 logs export' must never fail or call Graph during startup pre-resolution");
        Program.ShouldSkipStartupClientAppResolution(["--help"], "default").Should().BeTrue();
        Program.ShouldSkipStartupClientAppResolution(["setup", "blueprint", "--show-secret"], "setup").Should().BeTrue();
        Program.ShouldSkipStartupClientAppResolution(["setup", "all"], "setup").Should().BeFalse(
            because: "Graph-backed commands should still run best-effort startup client-app resolution");
    }

    [Fact]
    public async Task InteractiveGraphAuthService_PropagatesRateLimitExceededException()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                DeviceCodePolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        await throttle.EnforceDeviceCodeSignInAsync(ValidTenantId, "prior");

        var acquirer = new FakeMsalTokenAcquirer(accounts: [], deviceCodeToken: new AccessToken("tok", DateTimeOffset.UtcNow.AddHours(1)));
        using var service = new InteractiveGraphAuthService(
            NullLogger.Instance,
            ValidClientAppId,
            credentialFactory: (clientId, tenantId) => new MsalBrowserCredential(
                clientId,
                tenantId,
                MsalBrowserCredential.InteractiveAuthenticationMode.DeviceCode,
                acquirer,
                authThrottle: throttle),
            loginHintResolver: () => Task.FromResult<string?>(null),
            authThrottle: throttle);

        var act = () => service.GetAuthenticatedGraphClientAsync(ValidTenantId);

        await act.Should().ThrowAsync<RateLimitExceededException>(
            because: "InteractiveGraphAuthService must propagate RateLimitExceededException rather than wrapping it into GraphApiException");
    }

    [Fact]
    public async Task MicrosoftGraphTokenProvider_PowerShellDeviceCodeFallback_EnforcesRateLimit()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                DeviceCodePolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        await throttle.EnforceDeviceCodeSignInAsync(ValidTenantId, "prior");

        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        executor.ExecuteWithStreamingAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<Func<string, string?>?>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult
            {
                ExitCode = 1,
                StandardOutput = string.Empty,
                StandardError = "AADSTS53003: Access has been blocked by Conditional Access policies."
            }));

        using var provider = new MicrosoftGraphTokenProvider(
            executor,
            NullLogger<MicrosoftGraphTokenProvider>.Instance,
            throttle)
        {
            MsalTokenAcquirerOverride = (_, _, _, _) => Task.FromResult<string?>(null)
        };

        var act = () => provider.GetMgGraphAccessTokenAsync(
            ValidTenantId,
            ["User.Read"],
            useDeviceCode: false,
            clientAppId: null);

        await act.Should().ThrowAsync<RateLimitExceededException>(
            because: "PowerShell Connect-MgGraph -UseDeviceCode fallback must also be governed by the device-code rate limiter");
    }

    [Fact]
    public async Task SetupHelpers_EnsureResourcePermissionsAsync_SpPropagationRetryLoopDoesNotConsumeBootstrapQuota()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var bootstrapAttempts = 0;
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask,
            onSecurityEvent: evt =>
            {
                if (evt.Operation == AuthThrottleOperation.BootstrapQuery && evt.Kind == AuthSecurityEventKind.AttemptRecorded)
                    bootstrapAttempts++;
            });

        var bpSpLookupAttempts = 0;
        const string blueprintAppId = "33333333-3333-3333-3333-333333333333";
        const string resourceAppId = "44444444-4444-4444-4444-444444444444";

        using var handler = new StaticResponseHandler(req =>
        {
            var pathAndQuery = req.RequestUri!.PathAndQuery;
            if (pathAndQuery.Contains("/v1.0/me", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"user-1"}""", Encoding.UTF8, "application/json")
                };
            }

            if (pathAndQuery.Contains(blueprintAppId, StringComparison.OrdinalIgnoreCase))
            {
                bpSpLookupAttempts++;
                // Simulate Azure AD SP propagation lag: first 4 attempts return empty, 5th succeeds.
                var json = bpSpLookupAttempts < 5
                    ? """{"value":[]}"""
                    : """{"value":[{"id":"bp-sp-obj-1"}]}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }

            if (pathAndQuery.Contains(resourceAppId, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"value":[{"id":"res-sp-obj-1"}]}""", Encoding.UTF8, "application/json")
                };
            }

            if (pathAndQuery.Contains("/oauth2PermissionGrants", StringComparison.OrdinalIgnoreCase))
            {
                if (req.Method == HttpMethod.Get)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"value":[]}""", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{"id":"grant-1"}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"value":[]}""", Encoding.UTF8, "application/json")
            };
        });

        var auth = Substitute.For<IAuthenticationService>();
        auth.GetAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(Task.FromResult("fake-token"));
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(Task.FromResult<string?>("fake-token"));
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);

        var graph = new GraphApiService(
            NullLogger<GraphApiService>.Instance,
            executor,
            auth,
            handler,
            tokenProvider: tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            graphBaseUrl: null,
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0),
            agentRegistryRetryDelay: TimeSpan.Zero,
            authThrottle: throttle);
        var blueprintService = new AgentBlueprintService(NullLogger<AgentBlueprintService>.Instance, graph);
        var config = new Agent365Config
        {
            TenantId = ValidTenantId,
            ClientAppId = ValidClientAppId,
            AgentBlueprintId = blueprintAppId
        };

        await SetupHelpers.EnsureResourcePermissionsAsync(
            graph,
            blueprintService,
            config,
            resourceAppId,
            "TestResource",
            ["User.Read"],
            NullLogger.Instance,
            addToRequiredResourceAccess: false,
            setInheritablePermissions: false,
            setupResults: null,
            ct: CancellationToken.None,
            spPropagationBaseDelaySeconds: 0);

        bpSpLookupAttempts.Should().Be(5,
            because: "all 5 attempts of the SP propagation retry loop must execute until the blueprint SP appears");
        bootstrapAttempts.Should().Be(0,
            because: "steady-state SP propagation retries and resource SP resolution during setup must not burn the 30/5min bootstrap quota");
    }

    [Theory]
    [InlineData("get-client-sp")]
    [InlineData("create-client-sp")]
    [InlineData("get-existing-grants")]
    [InlineData("update-existing-grant")]
    [InlineData("create-new-grant")]
    public async Task DelegatedConsentService_HttpStageRateLimitExceeded_PropagatesAcrossAllConsentHelpers(string throttledStage)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var consentGraph = Substitute.ForPartsOf<GraphApiService>();
        consentGraph.GetGraphAccessTokenAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
            .Returns(Task.FromResult<string?>("fake-graph-token"));

        using var limiter = new ClientHttpRateLimiter(
            new HttpRateLimiterOptions { MaxCooldownWait = TimeSpan.FromSeconds(30) },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        if (throttledStage == "get-client-sp")
        {
            // Pre-seed a long host cooldown on the real RateLimitingHttpHandler to verify live HTTP cooldown fail-fast.
            limiter.RecordServerCooldown("graph.microsoft.com", TimeSpan.FromSeconds(120));
        }

        using var inner = new StaticResponseHandler(req =>
        {
            var pathAndQuery = req.RequestUri!.PathAndQuery;

            if (throttledStage == "create-client-sp"
                && req.Method == HttpMethod.Get
                && pathAndQuery.Contains(ValidClientAppId, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"value":[]}""", Encoding.UTF8, "application/json")
                };
            }

            if (throttledStage == "create-client-sp"
                && req.Method == HttpMethod.Post
                && pathAndQuery.Contains("/v1.0/servicePrincipals", StringComparison.OrdinalIgnoreCase))
            {
                throw RateLimitExceededException.ForHostCooldown("graph.microsoft.com", TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(60));
            }

            if (req.Method == HttpMethod.Get && pathAndQuery.Contains(ValidClientAppId, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"value":[{"id":"client-sp-1"}]}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && pathAndQuery.Contains(AuthenticationConstants.MicrosoftGraphResourceAppId, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"value":[{"id":"graph-sp-1"}]}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && pathAndQuery.Contains("/v1.0/oauth2PermissionGrants", StringComparison.OrdinalIgnoreCase))
            {
                if (throttledStage == "get-existing-grants")
                {
                    throw RateLimitExceededException.ForHostCooldown("graph.microsoft.com", TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(60));
                }

                var grantsJson = throttledStage == "update-existing-grant"
                    ? """{"value":[{"id":"grant-1","scope":"User.Read"}]}"""
                    : """{"value":[]}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(grantsJson, Encoding.UTF8, "application/json")
                };
            }

            if (throttledStage == "update-existing-grant"
                && req.Method == HttpMethod.Patch
                && pathAndQuery.Contains("/v1.0/oauth2PermissionGrants/grant-1", StringComparison.OrdinalIgnoreCase))
            {
                throw RateLimitExceededException.ForHostCooldown("graph.microsoft.com", TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(60));
            }

            if (throttledStage == "create-new-grant"
                && req.Method == HttpMethod.Post
                && pathAndQuery.Contains("/v1.0/oauth2PermissionGrants", StringComparison.OrdinalIgnoreCase))
            {
                throw RateLimitExceededException.ForHostCooldown("graph.microsoft.com", TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(60));
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"value":[]}""", Encoding.UTF8, "application/json")
            };
        });

        using var rateLimitingHandler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions { MaxRetryAfterDelay = TimeSpan.FromSeconds(30) },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        var consentService = new DelegatedConsentService(NullLogger.Instance, consentGraph, rateLimitingHandler);

        var act = () => consentService.EnsureBlueprintPermissionGrantAsync(ValidClientAppId, ValidTenantId);

        var ex = (await act.Should().ThrowAsync<RateLimitExceededException>(
            because: $"DelegatedConsentService must propagate RateLimitExceededException during HTTP stage '{throttledStage}' instead of returning false")).Which;
        ex.Host.Should().Be("graph.microsoft.com");
    }

    [Fact]
    public void ProgramConfigureServices_ResolvesSharedAuthThrottleIntoAllCoreServices()
    {
        var services = new ServiceCollection();
        Program.ConfigureServices(services, LogLevel.Warning, logFilePath: null);

        using var provider = services.BuildServiceProvider();

        var throttle = provider.GetRequiredService<IAuthThrottleAndMonitorService>();
        var graph = provider.GetRequiredService<GraphApiService>();
        var auth = provider.GetRequiredService<AuthenticationService>();
        var tokenProvider = provider.GetRequiredService<IMicrosoftGraphTokenProvider>();
        var lookup = provider.GetRequiredService<BlueprintLookupService>();
        var resolver = provider.GetRequiredService<IBootstrapConfigResolver>();

        graph.AuthThrottle.Should().BeSameAs(throttle,
            because: "production DI must inject the shared IAuthThrottleAndMonitorService singleton into GraphApiService");
        auth.Should().NotBeNull();
        tokenProvider.Should().NotBeNull();
        lookup.Should().NotBeNull();
        resolver.Should().NotBeNull();
    }
}

/// <summary>
/// Sequential collection for CLI command invocation tests that temporarily change working directory.
/// </summary>
[CollectionDefinition("AuthThrottleWorkingDirTests", DisableParallelization = true)]
public class AuthThrottleWorkingDirTestCollection { }

[Collection("AuthThrottleWorkingDirTests")]
public class AuthThrottleCommandInvocationTests : IDisposable
{
    private const string ValidTenantId = "11111111-1111-1111-1111-111111111111";
    private const string ValidClientAppId = "22222222-2222-2222-2222-222222222222";

    private readonly string _tempDir;
    private readonly string _originalCwd;

    public AuthThrottleCommandInvocationTests()
    {
        _originalCwd = Environment.CurrentDirectory;
        _tempDir = Path.Combine(Path.GetTempPath(), "A365ThrottleCmdTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        Environment.CurrentDirectory = _originalCwd;
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = startUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class TestAuthenticationService(
        ILogger<AuthenticationService> logger,
        IAuthThrottleAndMonitorService authThrottle,
        TokenCredential deviceCodeCredential)
        : AuthenticationService(logger, authThrottle)
    {
        public int DeviceCodeCredentialCreations { get; private set; }

        protected override TokenCredential CreateDeviceCodeCredential(string clientId, string tenantId)
        {
            DeviceCodeCredentialCreations++;
            return deviceCodeCredential;
        }
    }

    private sealed class ScriptedTokenCredential(Func<int, AccessToken> factory) : TokenCredential
    {
        public int Calls { get; private set; }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Calls++;
            return factory(Calls);
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult(factory(Calls));
        }
    }

    [Fact]
    public async Task GetTokenSubcommand_WhenDeviceCodeRateLimitExceeded_ReturnsNonZeroExitCode()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                DeviceCodePolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        // Exhaust the single allowed device-code attempt for ValidTenantId before invoking the CLI command.
        await throttle.EnforceDeviceCodeSignInAsync(ValidTenantId, "prior-attempt");

        var fakeCredential = new ScriptedTokenCredential(_ => new AccessToken("eyJhbGciOiJub25lIn0.e30.", DateTimeOffset.UtcNow.AddHours(1)));
        var authService = new TestAuthenticationService(
            NullLogger<AuthenticationService>.Instance,
            throttle,
            fakeCredential);

        await File.WriteAllTextAsync(Path.Combine(_tempDir, "a365.config.json"), "{}");
        var configService = Substitute.For<IConfigService>();
        configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
        {
            TenantId = ValidTenantId,
            ClientAppId = ValidClientAppId,
            Environment = "prod"
        });

        Environment.CurrentDirectory = _tempDir;
        var command = GetTokenSubcommand.CreateCommand(
            NullLogger.Instance,
            configService,
            authService);

        var exitCode = await command.InvokeAsync(
            ["--app-id", ValidClientAppId, "--resource-id", ValidClientAppId, "--scopes", ".default", "--device-code"]);

        exitCode.Should().Be(1,
            because: "exceeding the device-code rate limit for the target tenant must return exit code 1");
        fakeCredential.Calls.Should().Be(0,
            because: "the rate limit must block device-code invocation before reaching Entra ID");
    }

    [Fact]
    public async Task GetTokenSubcommand_MultiAudienceDeviceCode_SucceedsAcrossSevenAudiencesChargingOnce()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var recordedAttempts = 0;
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                DeviceCodePolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 3,
                    MaxAttemptsPerWindow = 5
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask,
            onSecurityEvent: evt =>
            {
                if (evt.Operation == AuthThrottleOperation.DeviceCodeSignIn && evt.Kind == AuthSecurityEventKind.AttemptRecorded)
                    recordedAttempts++;
            });

        var servers = Enumerable.Range(1, 7).Select(i => new
        {
            mcpServerName = $"mcp_Server{i}",
            mcpServerUniqueName = $"mcp_Server{i}",
            audience = $"00000000-0000-0000-0000-{i:D12}",
            scope = "McpServers.Read.All"
        }).ToArray();
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(new { mcpServers = servers }));
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "a365.config.json"), "{}");

        var fakeCredential = new ScriptedTokenCredential(n =>
            new AccessToken($"eyJhbGciOiJub25lIn0.e30.tok{n}", DateTimeOffset.UtcNow.AddHours(1)));
        var authService = new TestAuthenticationService(
            NullLogger<AuthenticationService>.Instance,
            throttle,
            fakeCredential);

        var configService = Substitute.For<IConfigService>();
        configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
        {
            TenantId = ValidTenantId,
            ClientAppId = ValidClientAppId,
            Environment = "prod"
        });

        Environment.CurrentDirectory = _tempDir;
        var command = GetTokenSubcommand.CreateCommand(
            NullLogger.Instance,
            configService,
            authService);

        var exitCode = await command.InvokeAsync(
            ["--manifest", manifestPath, "--device-code", "--output", "json"]);

        exitCode.Should().Be(0,
            because: "a legitimate multi-audience get-token --device-code run must not trip the 5-attempt device-code cap");
        fakeCredential.Calls.Should().BeGreaterThanOrEqualTo(7,
            because: "all 7 per-server manifest audiences (plus the shared ATG seed audience) must acquire tokens");
        recordedAttempts.Should().Be(1,
            because: "a successful multi-audience device-code run must be charged once per command");
    }

    [Fact]
    public async Task GetTokenSubcommand_MultiAudienceDeviceCodeWithForceRefresh_SucceedsAcrossSevenAudiencesChargingOnce()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var recordedAttempts = 0;
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                DeviceCodePolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 3,
                    MaxAttemptsPerWindow = 5
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask,
            onSecurityEvent: evt =>
            {
                if (evt.Operation == AuthThrottleOperation.DeviceCodeSignIn && evt.Kind == AuthSecurityEventKind.AttemptRecorded)
                    recordedAttempts++;
            });

        var servers = Enumerable.Range(1, 7).Select(i => new
        {
            mcpServerName = $"mcp_ForceServer{i}",
            mcpServerUniqueName = $"mcp_ForceServer{i}",
            audience = $"00000000-0000-0000-0000-{i:D12}",
            scope = "McpServers.Read.All"
        }).ToArray();
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(new { mcpServers = servers }));
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "a365.config.json"), "{}");

        var fakeCredential = new ScriptedTokenCredential(n =>
            new AccessToken($"eyJhbGciOiJub25lIn0.e30.force{n}", DateTimeOffset.UtcNow.AddHours(1)));
        var authService = new TestAuthenticationService(
            NullLogger<AuthenticationService>.Instance,
            throttle,
            fakeCredential);

        var configService = Substitute.For<IConfigService>();
        configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
        {
            TenantId = ValidTenantId,
            ClientAppId = ValidClientAppId,
            Environment = "prod"
        });

        Environment.CurrentDirectory = _tempDir;
        var command = GetTokenSubcommand.CreateCommand(
            NullLogger.Instance,
            configService,
            authService);

        var exitCode = await command.InvokeAsync(
            ["--manifest", manifestPath, "--device-code", "--force-refresh", "--output", "json"]);

        exitCode.Should().Be(0,
            because: "get-token --manifest --device-code --force-refresh with 7 audiences must not exhaust the 5-attempt device-code quota");
        authService.DeviceCodeCredentialCreations.Should().Be(1,
            because: "--force-refresh must reset the interactive device-code session once per batch, not once per audience");
        fakeCredential.Calls.Should().BeGreaterThanOrEqualTo(7,
            because: "all 7 per-server manifest audiences (plus the shared ATG seed audience) must acquire fresh tokens");
        recordedAttempts.Should().Be(1,
            because: "a forced-refresh multi-audience device-code batch must charge the interactive sign-in quota only once");
    }

    [Fact]
    public async Task ConfigService_StartupClientAppPreResolution_DoesNotConsumeBootstrapQueryQuota()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var bootstrapAttempts = 0;
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                BootstrapQueryPolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask,
            onSecurityEvent: evt =>
            {
                if (evt.Operation == AuthThrottleOperation.BootstrapQuery && evt.Kind == AuthSecurityEventKind.AttemptRecorded)
                    bootstrapAttempts++;
            });

        // Exhaust the bootstrap quota beforehand to verify startup pre-resolution is exempt and never warns/fails.
        await throttle.EnforceBootstrapQueryAsync(ValidTenantId, "prior-bootstrap");
        bootstrapAttempts.Should().Be(1);

        var configPath = Path.Combine(_tempDir, "a365.config.json");
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
        {
            tenantId = ValidTenantId,
            clientAppId = AuthenticationConstants.WellKnownClientAppId,
            environment = "prod"
        }));

        using var handler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"value":[{"id":"fp-sp-1"}]}""", Encoding.UTF8, "application/json")
            }));

        var auth = Substitute.For<IAuthenticationService>();
        auth.GetAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(Task.FromResult("fake-token"));
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);

        var graph = new GraphApiService(
            NullLogger<GraphApiService>.Instance,
            executor,
            auth,
            handler,
            tokenProvider: null,
            loginHintResolver: () => Task.FromResult<string?>(null),
            graphBaseUrl: null,
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0),
            agentRegistryRetryDelay: TimeSpan.Zero,
            authThrottle: throttle);

        Environment.CurrentDirectory = _tempDir;
        var configService = new ConfigService(NullLogger<ConfigService>.Instance);

        for (int i = 0; i < 5; i++)
        {
            await configService.TryResolveClientAppIdAsync(graph);
        }

        bootstrapAttempts.Should().Be(1,
            because: "startup client-app pre-resolution must run inside steady-state lookup scope so repeated CLI commands do not burn bootstrap quota");
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    [Fact]
    public async Task GetTokenSubcommand_WhenThrottledMidMultiAudienceRun_SavesAlreadyAcquiredTokensAndExits1()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        using var throttle = new AuthThrottleAndMonitorService(
            NullLogger.Instance,
            new AuthThrottleOptions
            {
                PersistToDisk = false,
                DeviceCodePolicy = new AuthThrottlePolicy
                {
                    Window = TimeSpan.FromMinutes(5),
                    MinCooldown = TimeSpan.Zero,
                    AnomalyThreshold = 1,
                    MaxAttemptsPerWindow = 1
                }
            },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);

        var servers = new[]
        {
            new { mcpServerName = "mcp_Alpha", mcpServerUniqueName = "mcp_Alpha", audience = "00000000-0000-0000-0000-000000000001", scope = "McpServers.Read.All" },
            new { mcpServerName = "mcp_Beta", mcpServerUniqueName = "mcp_Beta", audience = "00000000-0000-0000-0000-000000000002", scope = "McpServers.Read.All" }
        };
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(new { mcpServers = servers }));
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "a365.config.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "requirements.txt"), "agent365\n");
        var envFilePath = Path.Combine(_tempDir, ".env");
        await File.WriteAllTextAsync(envFilePath, "EXISTING=1\n");

        // Audience 1 succeeds; Audience 2 throws RateLimitExceededException directly (simulating mid-batch throttle).
        var fakeCredential = new ScriptedTokenCredential(n =>
        {
            if (n == 1)
                return new AccessToken("eyJhbGciOiJub25lIn0.e30.alpha", DateTimeOffset.UtcNow.AddHours(1));

            throw new RateLimitExceededException(
                AuthThrottleOperation.DeviceCodeSignIn, 5, 5, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(60));
        });
        var authService = new TestAuthenticationService(
            NullLogger<AuthenticationService>.Instance,
            throttle,
            fakeCredential);

        var configService = Substitute.For<IConfigService>();
        configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
        {
            TenantId = ValidTenantId,
            ClientAppId = ValidClientAppId,
            Environment = "prod",
            DeploymentProjectPath = _tempDir
        });

        Environment.CurrentDirectory = _tempDir;
        var command = GetTokenSubcommand.CreateCommand(
            NullLogger.Instance,
            configService,
            authService);

        var exitCode = await command.InvokeAsync(
            ["--manifest", manifestPath, "--device-code", "--output", "json"]);

        exitCode.Should().Be(1,
            because: "hitting a rate limit mid-batch must still exit with non-zero exit code");
        var envContent = await File.ReadAllTextAsync(envFilePath);
        envContent.Should().Contain("eyJhbGciOiJub25lIn0.e30.alpha",
            because: "tokens already acquired before throttling must be persisted before rethrowing RateLimitExceededException");
    }

    [Fact]
    public async Task BlueprintSubcommand_WhenBlueprintCreationFails_SetsNonZeroExitCode()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        await File.WriteAllTextAsync(configPath, "{}");

        var configService = Substitute.For<IConfigService>();
        configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
        {
            TenantId = ValidTenantId,
            ClientAppId = "not-a-valid-guid", // Causes DelegatedConsentService to return false -> BlueprintCreated = false
            Environment = "prod",
            AgentBlueprintDisplayName = "Test Blueprint"
        });

        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var authValidator = Substitute.For<AzureAuthValidator>(NullLogger<AzureAuthValidator>.Instance, executor);
        var backend = Substitute.For<ITeamsGraphBackendConfigurator>();
        var platformDetector = new PlatformDetector(NullLogger<PlatformDetector>.Instance);
        var graph = Substitute.ForPartsOf<GraphApiService>();
        var blueprintService = Substitute.ForPartsOf<AgentBlueprintService>(NullLogger<AgentBlueprintService>.Instance, graph);
        var lookup = Substitute.ForPartsOf<BlueprintLookupService>(NullLogger<BlueprintLookupService>.Instance, graph);
        var fic = Substitute.ForPartsOf<FederatedCredentialService>(NullLogger<FederatedCredentialService>.Instance, graph);
        var clientAppValidator = Substitute.For<IClientAppValidator>();

        Environment.CurrentDirectory = _tempDir;
        var command = BlueprintSubcommand.CreateCommand(
            NullLogger.Instance,
            configService,
            executor,
            authValidator,
            platformDetector,
            backend,
            graph,
            blueprintService,
            clientAppValidator,
            lookup,
            fic);

        var exitCode = await command.InvokeAsync(["--skip-requirements"]);

        exitCode.Should().Be(1,
            because: "standalone 'a365 setup blueprint' must set exit code 1 whenever BlueprintCreated is false (Rule 4)");
    }

    [Fact]
    public async Task PermissionsSubcommand_Custom_WhenConfigureFails_SetsNonZeroExitCode()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        await File.WriteAllTextAsync(configPath, "{}");

        var configService = Substitute.For<IConfigService>();
        configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
        {
            TenantId = ValidTenantId,
            ClientAppId = ValidClientAppId,
            AgentBlueprintId = ValidClientAppId,
            Environment = "prod",
            CustomBlueprintPermissions =
            [
                new CustomResourcePermission
                {
                    ResourceAppId = "not-a-guid", // Triggers validation failure in ConfigureCustomPermissionsAsync -> returns false
                    ResourceName = "BadResource",
                    Scopes = ["Custom.Read"]
                }
            ]
        });

        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var authValidator = Substitute.For<AzureAuthValidator>(NullLogger<AzureAuthValidator>.Instance, executor);
        authValidator.ValidateAuthenticationAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));
        var graph = Substitute.ForPartsOf<GraphApiService>();
        var blueprintService = Substitute.ForPartsOf<AgentBlueprintService>(NullLogger<AgentBlueprintService>.Instance, graph);
        blueprintService.ListInheritablePermissionsAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<(string ResourceAppId, bool ScopesAllAllowed, bool RolesAllAllowed)>()));

        Environment.CurrentDirectory = _tempDir;
        var permissionsCommand = PermissionsSubcommand.CreateCommand(
            NullLogger.Instance,
            authValidator,
            configService,
            executor,
            graph,
            blueprintService,
            Substitute.For<IConfirmationProvider>());

        var exitCode = await permissionsCommand.InvokeAsync(["custom"]);

        exitCode.Should().Be(1,
            because: "standalone 'a365 setup permissions custom' must set exit code 1 when ConfigureCustomPermissionsAsync fails (Rule 4)");
    }
}
