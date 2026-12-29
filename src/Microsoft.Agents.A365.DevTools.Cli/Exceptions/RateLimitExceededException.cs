// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Services;

namespace Microsoft.Agents.A365.DevTools.Cli.Exceptions;

/// <summary>
/// Thrown when client-side HTTP, authentication, or bootstrap query rate limits are exceeded.
/// </summary>
public sealed class RateLimitExceededException : Agent365Exception
{
    public AuthThrottleOperation Operation { get; }
    public int AttemptCount { get; }
    public int MaxAttempts { get; }
    public TimeSpan Window { get; }
    public TimeSpan RetryAfter { get; }
    public string? Host { get; }
    public bool IsLockContention { get; }

    public RateLimitExceededException(
        AuthThrottleOperation operation,
        int attemptCount,
        int maxAttempts,
        TimeSpan window,
        TimeSpan retryAfter)
        : this(
            issueDescription: operation == AuthThrottleOperation.DeviceCodeSignIn
                ? ErrorMessages.DeviceCodeRateLimitExceeded
                : ErrorMessages.BootstrapQueryRateLimitExceeded,
            errorDetails:
            [
                $"Recorded {attemptCount} of {maxAttempts} allowed {FormatOperation(operation)} attempts within {(int)Math.Ceiling(window.TotalSeconds)} seconds."
            ],
            mitigationSteps: BuildMitigationSteps(operation, retryAfter),
            operation: operation,
            attemptCount: attemptCount,
            maxAttempts: maxAttempts,
            window: window,
            retryAfter: retryAfter)
    {
    }

    private RateLimitExceededException(
        string issueDescription,
        List<string> errorDetails,
        List<string> mitigationSteps,
        AuthThrottleOperation operation,
        int attemptCount,
        int maxAttempts,
        TimeSpan window,
        TimeSpan retryAfter,
        string? host = null,
        bool isLockContention = false)
        : base(
            errorCode: ErrorCodes.RateLimitExceeded,
            issueDescription: issueDescription,
            errorDetails: errorDetails,
            mitigationSteps: mitigationSteps)
    {
        Operation = operation;
        AttemptCount = attemptCount;
        MaxAttempts = maxAttempts;
        Window = window;
        RetryAfter = retryAfter < TimeSpan.Zero ? TimeSpan.Zero : retryAfter;
        Host = host;
        IsLockContention = isLockContention;
    }

    /// <summary>
    /// Creates an exception when a host's remaining server Retry-After cooldown exceeds the maximum CLI wait.
    /// </summary>
    public static RateLimitExceededException ForHostCooldown(
        string host,
        TimeSpan remainingCooldown,
        TimeSpan maxWait)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        var clampedRemaining = remainingCooldown < TimeSpan.Zero ? TimeSpan.Zero : remainingCooldown;
        var waitSeconds = Math.Max(1, (int)Math.Ceiling(clampedRemaining.TotalSeconds));
        var maxWaitSeconds = Math.Max(1, (int)Math.Ceiling(maxWait.TotalSeconds));

        return new RateLimitExceededException(
            issueDescription: $"Server rate-limit cooldown for '{host}' has {waitSeconds}s remaining, exceeding the {maxWaitSeconds}s maximum CLI wait.",
            errorDetails:
            [
                $"Host '{host}' previously returned HTTP 429/503 with a Retry-After cooldown ({waitSeconds}s remaining; maximum automatic wait is {maxWaitSeconds}s)."
            ],
            mitigationSteps:
            [
                $"Wait at least {waitSeconds} seconds before retrying requests to '{host}'.",
                "Check for automated scripts or concurrent 'a365' commands targeting the same service."
            ],
            operation: AuthThrottleOperation.BootstrapQuery,
            attemptCount: 0,
            maxAttempts: 0,
            window: TimeSpan.Zero,
            retryAfter: clampedRemaining,
            host: host);
    }

    /// <summary>
    /// Creates a benign exception when another local 'a365' process holds the throttle state lock.
    /// </summary>
    public static RateLimitExceededException ForLockContention(
        AuthThrottleOperation operation,
        TimeSpan retryAfter)
    {
        var clampedRetry = retryAfter < TimeSpan.Zero ? TimeSpan.Zero : retryAfter;
        var waitSeconds = Math.Max(1, (int)Math.Ceiling(clampedRetry.TotalSeconds));

        return new RateLimitExceededException(
            issueDescription: ErrorMessages.AuthThrottleLockContention,
            errorDetails:
            [
                $"Timed out waiting for another 'a365' CLI process to release the local state lock before running {FormatOperation(operation)}."
            ],
            mitigationSteps:
            [
                "Wait for the other 'a365' CLI command to finish, then retry.",
                $"Retry after at least {waitSeconds} seconds."
            ],
            operation: operation,
            attemptCount: 0,
            maxAttempts: 0,
            window: TimeSpan.Zero,
            retryAfter: clampedRetry,
            isLockContention: true);
    }

    public override int ExitCode => 1;
    public override bool IsUserError => true;

    private static string FormatOperation(AuthThrottleOperation operation) =>
        operation == AuthThrottleOperation.DeviceCodeSignIn
            ? "device-code sign-in"
            : "bootstrap directory lookup";

    private static List<string> BuildMitigationSteps(AuthThrottleOperation operation, TimeSpan retryAfter)
    {
        var waitSeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
        var steps = new List<string>
        {
            $"Wait at least {waitSeconds} seconds before retrying the command.",
            "Check for automated scripts or loops invoking 'a365' repeatedly."
        };

        if (operation == AuthThrottleOperation.DeviceCodeSignIn)
        {
            steps.Add("Verify your signed-in account and tenant before starting another device-code flow.");
        }

        return steps;
    }
}
