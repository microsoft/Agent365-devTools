// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Services;

namespace Microsoft.Agents.A365.DevTools.Cli.Exceptions;

/// <summary>
/// Thrown when client-side authentication or bootstrap query rate limits are exceeded.
/// </summary>
public sealed class RateLimitExceededException : Agent365Exception
{
    public AuthThrottleOperation Operation { get; }
    public int AttemptCount { get; }
    public int MaxAttempts { get; }
    public TimeSpan Window { get; }
    public TimeSpan RetryAfter { get; }

    public RateLimitExceededException(
        AuthThrottleOperation operation,
        int attemptCount,
        int maxAttempts,
        TimeSpan window,
        TimeSpan retryAfter)
        : base(
            errorCode: ErrorCodes.RateLimitExceeded,
            issueDescription: operation == AuthThrottleOperation.DeviceCodeSignIn
                ? ErrorMessages.DeviceCodeRateLimitExceeded
                : ErrorMessages.BootstrapQueryRateLimitExceeded,
            errorDetails:
            [
                $"Recorded {attemptCount} of {maxAttempts} allowed {FormatOperation(operation)} attempts within {(int)Math.Ceiling(window.TotalSeconds)} seconds."
            ],
            mitigationSteps: BuildMitigationSteps(operation, retryAfter))
    {
        Operation = operation;
        AttemptCount = attemptCount;
        MaxAttempts = maxAttempts;
        Window = window;
        RetryAfter = retryAfter < TimeSpan.Zero ? TimeSpan.Zero : retryAfter;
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
