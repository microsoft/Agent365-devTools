// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.Agents.A365.DevTools.Cli.Services.Internal;

public static class HttpClientFactory
{
    public const string DefaultUserAgentPrefix = "Agent365CLI";
    public const string CorrelationIdHeaderName = "x-ms-correlation-id";
    public const string ClientRequestIdHeaderName = "client-request-id";

    // Process-wide limiter shared across all CLI HttpClient instances so looped client creation cannot bypass throttling.
    internal static ClientHttpRateLimiter SharedRateLimiter { get; } = new();
    private static volatile ILogger _rateLimiterLogger = NullLogger.Instance;

    /// <summary>
    /// Attaches the CLI logger factory to the HTTP rate-limiting pipeline for Retry-After diagnostics.
    /// </summary>
    public static void ConfigureLogging(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _rateLimiterLogger = loggerFactory.CreateLogger<RateLimitingHttpHandler>();
    }

    /// <summary>
    /// Creates a <see cref="RateLimitingHttpHandler"/> backed by the shared process-wide limiter.
    /// </summary>
    public static RateLimitingHttpHandler CreateRateLimitingHandler(
        HttpMessageHandler? innerHandler = null,
        RateLimitingHttpHandlerOptions? options = null) =>
        new(
            innerHandler: innerHandler,
            rateLimiter: SharedRateLimiter,
            ownsLimiter: false,
            options: options,
            logger: _rateLimiterLogger);

    /// <summary>
    /// Creates an authenticated HTTP client with standard headers and client-side rate limiting.
    /// </summary>
    /// <param name="authToken">Optional Bearer token for authentication.</param>
    /// <param name="userAgentPrefix">User-Agent prefix (defaults to Agent365CLI).</param>
    /// <param name="correlationId">
    /// Optional correlation ID for request tracing. If null, empty, or whitespace,
    /// a new GUID will be generated automatically.
    /// </param>
    /// <param name="handler">Optional custom message handler (primarily for unit tests).</param>
    /// <returns>A configured HttpClient instance with rate limiting, Retry-After handling, and correlation ID applied.</returns>
    public static HttpClient CreateAuthenticatedClient(
        string? authToken = null,
        string userAgentPrefix = DefaultUserAgentPrefix,
        string? correlationId = null,
        HttpMessageHandler? handler = null,
        TimeSpan? requestTimeout = null,
        long? maxResponseContentBufferSize = null)
    {
        var effectiveTimeout = requestTimeout ?? TimeSpan.FromMinutes(2);
        var effectiveMaxBufferSize = maxResponseContentBufferSize ?? int.MaxValue;
        HttpClient client;
        if (handler != null)
        {
            client = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = effectiveTimeout
            };
        }
        else
        {
            // Keep HttpClient.Timeout infinite so Retry-After waits are not aborted; enforce per-attempt timeout in the handler.
            var rateLimitingHandler = CreateRateLimitingHandler(
                new HttpClientHandler(),
                new RateLimitingHttpHandlerOptions
                {
                    PerAttemptTimeout = effectiveTimeout,
                    MaxResponseContentBufferSize = effectiveMaxBufferSize
                });
            client = new HttpClient(rateLimitingHandler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }

        if (maxResponseContentBufferSize.HasValue)
        {
            client.MaxResponseContentBufferSize = maxResponseContentBufferSize.Value;
        }

        if (!string.IsNullOrWhiteSpace(authToken))
        {
            client.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", authToken);
        }

        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.Add(
            new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

        // Set a custom User-Agent header
        var effectivePrefix = string.IsNullOrWhiteSpace(userAgentPrefix) ? DefaultUserAgentPrefix : userAgentPrefix;
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"{effectivePrefix}/{Assembly.GetExecutingAssembly().GetName().Version}");

        // Set correlation ID header - generate if not provided
        var effectiveCorrelationId = string.IsNullOrWhiteSpace(correlationId)
            ? Guid.NewGuid().ToString()
            : correlationId;
        client.DefaultRequestHeaders.Add(CorrelationIdHeaderName, effectiveCorrelationId);

        // Add CorrelationId as client-request-id header for Graph API tracing
        client.DefaultRequestHeaders.Add(ClientRequestIdHeaderName, effectiveCorrelationId);

        return client;
    }

    /// <summary>
    /// Generates a new correlation ID for use across multiple HTTP requests in a workflow.
    /// Call this at the start of a workflow and pass the returned value to all subsequent
    /// <see cref="CreateAuthenticatedClient"/> calls.
    /// </summary>
    /// <returns>A new GUID string suitable for use as a correlation ID.</returns>
    public static string GenerateCorrelationId() => Guid.NewGuid().ToString();
}