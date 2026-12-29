// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;

namespace Microsoft.Agents.A365.DevTools.Cli.Services;

/// <summary>
/// Categories of sensitive authentication and directory bootstrap operations tracked for rate limiting and monitoring.
/// </summary>
public enum AuthThrottleOperation
{
    DeviceCodeSignIn,
    BootstrapQuery
}

/// <summary>
/// Severity/kind of structured security monitoring event emitted by <see cref="IAuthThrottleAndMonitorService"/>.
/// </summary>
public enum AuthSecurityEventKind
{
    AttemptRecorded,
    Throttled,
    AnomalyDetected,
    RateLimitExceeded
}

/// <summary>
/// Structured security telemetry event for authentication and bootstrap query monitoring.
/// Contains only non-sensitive metadata (no tokens, user codes, UPNs, or secrets).
/// </summary>
public sealed record AuthSecurityEvent(
    AuthThrottleOperation Operation,
    AuthSecurityEventKind Kind,
    string Action,
    string TenantScope,
    int AttemptCount,
    int MaxAttempts,
    TimeSpan Window,
    TimeSpan DelayOrRetryAfter,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Stable <see cref="EventId"/> values for structured security logging and log-based alerting.
/// </summary>
public static class AuthSecurityEventIds
{
    public static readonly EventId DeviceCodeAttemptRecorded = new(47301, "DeviceCodeSignInAttempt");
    public static readonly EventId DeviceCodeThrottled = new(47302, "DeviceCodeSignInThrottled");
    public static readonly EventId DeviceCodeAnomalyDetected = new(47303, "DeviceCodeSignInAnomalyDetected");
    public static readonly EventId DeviceCodeRateLimitExceeded = new(47304, "DeviceCodeSignInRateLimitExceeded");

    public static readonly EventId BootstrapQueryRecorded = new(47311, "BootstrapQueryAttempt");
    public static readonly EventId BootstrapQueryThrottled = new(47312, "BootstrapQueryThrottled");
    public static readonly EventId BootstrapQueryAnomalyDetected = new(47313, "BootstrapQueryAnomalyDetected");
    public static readonly EventId BootstrapQueryRateLimitExceeded = new(47314, "BootstrapQueryRateLimitExceeded");
}

/// <summary>
/// Rolling-window rate-limit and anomaly-detection policy for a single operation category.
/// </summary>
public sealed record AuthThrottlePolicy
{
    public required TimeSpan Window { get; init; }
    public required TimeSpan MinCooldown { get; init; }
    public required int AnomalyThreshold { get; init; }
    public required int MaxAttemptsPerWindow { get; init; }
}

/// <summary>
/// Options controlling <see cref="AuthThrottleAndMonitorService"/> policies and optional disk persistence.
/// </summary>
public sealed record AuthThrottleOptions
{
    public AuthThrottlePolicy DeviceCodePolicy { get; init; } = new()
    {
        Window = TimeSpan.FromMinutes(5),
        MinCooldown = TimeSpan.FromSeconds(5),
        AnomalyThreshold = 3,
        MaxAttemptsPerWindow = 5
    };

    public AuthThrottlePolicy BootstrapQueryPolicy { get; init; } = new()
    {
        Window = TimeSpan.FromMinutes(5),
        MinCooldown = TimeSpan.FromMilliseconds(200),
        AnomalyThreshold = 15,
        MaxAttemptsPerWindow = 30
    };

    public bool PersistToDisk { get; init; } = true;
    public string? StateDirectory { get; init; }
}

/// <summary>
/// Rate-limits and monitors device-code sign-in invocations and bootstrap service principal / application queries.
/// </summary>
public interface IAuthThrottleAndMonitorService
{
    Task EnforceDeviceCodeSignInAsync(
        string? tenantId,
        string action,
        CancellationToken cancellationToken = default);

    Task EnforceBootstrapQueryAsync(
        string? tenantId,
        string action,
        CancellationToken cancellationToken = default);

    Task EnforceAsync(
        AuthThrottleOperation operation,
        string? tenantId,
        string action,
        CancellationToken cancellationToken = default);
}
