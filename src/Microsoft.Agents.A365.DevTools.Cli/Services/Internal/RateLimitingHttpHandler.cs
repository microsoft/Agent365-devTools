// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.Agents.A365.DevTools.Cli.Services.Internal;

/// <summary>
/// Configuration for <see cref="RateLimitingHttpHandler"/>.
/// </summary>
public sealed record RateLimitingHttpHandlerOptions
{
    public int MaxRetries { get; init; } = 4;
    public TimeSpan BaseBackoffDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MinRetryDelay { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan MaxRetryAfterDelay { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan MaxJitter { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan PerAttemptTimeout { get; init; } = TimeSpan.FromMinutes(2);
    public long MaxResponseContentBufferSize { get; init; } = int.MaxValue;
}

/// <summary>
/// DelegatingHandler that applies client-side rate limiting via <see cref="ClientHttpRateLimiter"/>,
/// enforces per-attempt timeouts, and performs bounded retries for HTTP 429, 503, and idempotent 504 responses.
/// </summary>
public sealed class RateLimitingHttpHandler : DelegatingHandler
{
    private readonly ClientHttpRateLimiter _rateLimiter;
    private readonly bool _ownsLimiter;
    private readonly RateLimitingHttpHandlerOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<double> _jitterProvider;
    private readonly ILogger _logger;

    public RateLimitingHttpHandler(
        HttpMessageHandler? innerHandler = null,
        ClientHttpRateLimiter? rateLimiter = null,
        bool ownsLimiter = false,
        RateLimitingHttpHandlerOptions? options = null,
        TimeProvider? timeProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        Func<double>? jitterProvider = null,
        ILogger? logger = null)
    {
        if (innerHandler is not null)
        {
            InnerHandler = innerHandler;
        }

        _options = options ?? new RateLimitingHttpHandlerOptions();
        ValidateOptions(_options);

        _timeProvider = timeProvider ?? TimeProvider.System;
        _delayAsync = delayAsync ?? ((delay, ct) => Task.Delay(delay, _timeProvider, ct));
        _jitterProvider = jitterProvider ?? (() => Random.Shared.NextDouble());
        _logger = logger ?? NullLogger.Instance;

        if (rateLimiter is null)
        {
            _rateLimiter = new ClientHttpRateLimiter(timeProvider: _timeProvider, delayAsync: _delayAsync);
            _ownsLimiter = true;
        }
        else
        {
            _rateLimiter = rateLimiter;
            _ownsLimiter = ownsLimiter;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var host = request.RequestUri?.Host;
        var isWriteRequest = IsWriteMethod(request.Method);

        // Buffer content once up front under PerAttemptTimeout so 429/503 retries can replay bodies safely.
        byte[]? bufferedBody = null;
        List<KeyValuePair<string, IEnumerable<string>>>? contentHeaders = null;
        if (_options.MaxRetries > 0 && request.Content is not null)
        {
            bufferedBody = await BufferRequestBodyWithTimeoutAsync(request.Content, cancellationToken).ConfigureAwait(false);
            contentHeaders = SnapshotContentHeaders(request.Content);
        }

        for (int attempt = 0; ; attempt++)
        {
            HttpResponseMessage? response = null;
            var ownershipTransferred = false;
            (TimeSpan Delay, bool FromRetryAfter, bool ExceedsMaxBound, TimeSpan RawDelay) throttleDecision = default;

            var useClone = attempt > 0 || bufferedBody is not null;
            HttpRequestMessage? clonedRequest = useClone
                ? CloneRequest(request, bufferedBody, contentHeaders)
                : null;

            try
            {
                var attemptRequest = clonedRequest ?? request;
                using (await _rateLimiter.AcquireAsync(
                    host,
                    isWriteRequest,
                    cancellationToken,
                    maxCooldownWait: _options.MaxRetryAfterDelay,
                    logger: _logger).ConfigureAwait(false))
                {
                    response = await SendAttemptWithTimeoutAsync(
                        attemptRequest,
                        headersResponse =>
                        {
                            // Publish server Retry-After cooldown immediately from headers before body buffering can stall or fail.
                            var isThrottle = IsThrottleStatus(headersResponse.StatusCode);
                            var isRetryableGatewayTimeout = headersResponse.StatusCode == HttpStatusCode.GatewayTimeout
                                && IsRetryableResponse(request.Method, headersResponse.StatusCode, hasRetryAfter: false);

                            if (!isThrottle && !isRetryableGatewayTimeout)
                                return;

                            throttleDecision = ResolveRetryDelay(headersResponse, attempt);
                            if (!string.IsNullOrWhiteSpace(host) && (isThrottle || throttleDecision.FromRetryAfter))
                            {
                                var cooldownToRecord = throttleDecision.FromRetryAfter
                                    ? throttleDecision.RawDelay
                                    : throttleDecision.Delay;
                                if (cooldownToRecord > TimeSpan.Zero)
                                {
                                    _rateLimiter.RecordServerCooldown(host, cooldownToRecord);
                                }
                            }
                        },
                        cancellationToken).ConfigureAwait(false);
                }

                // Reattach caller's original request reference so cloned request can always be disposed.
                if (clonedRequest is not null)
                {
                    response.RequestMessage = request;
                }

                if (!IsRetryableResponse(request.Method, response.StatusCode, throttleDecision.FromRetryAfter))
                {
                    ownershipTransferred = true;
                    return response;
                }

                // Never violate server Retry-After guidance by clamping and retrying early.
                if (throttleDecision.ExceedsMaxBound)
                {
                    _logger.LogWarning(
                        "Server Retry-After value ({RequestedSeconds:F1}s) from {Host} exceeds maximum wait bound ({MaxSeconds:F1}s); returning HTTP {StatusCode} without retrying early.",
                        throttleDecision.RawDelay.TotalSeconds,
                        host ?? "unknown",
                        _options.MaxRetryAfterDelay.TotalSeconds,
                        (int)response.StatusCode);

                    ownershipTransferred = true;
                    return response;
                }

                if (attempt >= _options.MaxRetries)
                {
                    if (_options.MaxRetries > 0)
                    {
                        _logger.LogWarning(
                            "HTTP {StatusCode} from {Host} persisted after {MaxRetries} retries.",
                            (int)response.StatusCode,
                            host ?? "unknown",
                            _options.MaxRetries);
                    }

                    ownershipTransferred = true;
                    return response;
                }

                var statusCode = (int)response.StatusCode;
                response.Dispose();
                response = null;

                _logger.LogWarning(
                    "HTTP {StatusCode} from {Host}; waiting {DelaySeconds:F1}s ({DelaySource}) before retry {Attempt}/{MaxRetries}.",
                    statusCode,
                    host ?? "unknown",
                    throttleDecision.Delay.TotalSeconds,
                    throttleDecision.FromRetryAfter ? "Retry-After" : "exponential backoff",
                    attempt + 1,
                    _options.MaxRetries);

                if (throttleDecision.Delay > TimeSpan.Zero)
                {
                    await _delayAsync(throttleDecision.Delay, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                clonedRequest?.Dispose();
                if (!ownershipTransferred)
                {
                    response?.Dispose();
                }
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _ownsLimiter)
        {
            _rateLimiter.Dispose();
        }

        base.Dispose(disposing);
    }

    internal static bool IsWriteMethod(HttpMethod method) =>
        method == HttpMethod.Post
        || method == HttpMethod.Put
        || method == HttpMethod.Patch
        || method == HttpMethod.Delete;

    internal static bool IsNonIdempotentMethod(HttpMethod method) =>
        method == HttpMethod.Post
        || method == HttpMethod.Patch
        || method == HttpMethod.Delete;

    internal static bool IsThrottleStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;

    internal static bool IsRetryableResponse(
        HttpMethod method,
        HttpStatusCode statusCode,
        bool hasRetryAfter)
    {
        if (statusCode == HttpStatusCode.TooManyRequests)
            return true;

        // Avoid duplicating applied writes: retry non-idempotent 503 only when Retry-After is explicit.
        if (statusCode == HttpStatusCode.ServiceUnavailable)
            return !IsNonIdempotentMethod(method) || hasRetryAfter;

        // Preserve bounded 504 retry parity for safe read requests when replacing Kiota's RetryHandler.
        if (statusCode == HttpStatusCode.GatewayTimeout)
            return method == HttpMethod.Get || method == HttpMethod.Head;

        return false;
    }

    internal (TimeSpan Delay, bool FromRetryAfter, bool ExceedsMaxBound, TimeSpan RawDelay) ResolveRetryDelay(
        HttpResponseMessage response,
        int attempt)
    {
        if (TryParseRetryAfter(response, _timeProvider.GetUtcNow(), out var parsedDelay))
        {
            if (parsedDelay > _options.MaxRetryAfterDelay)
                return (_options.MaxRetryAfterDelay, true, true, parsedDelay);

            // Apply a small floor so Retry-After: 0 or past HTTP-dates never tight-spin retries at 0ms.
            var effectiveDelay = parsedDelay < _options.MinRetryDelay ? _options.MinRetryDelay : parsedDelay;
            return (effectiveDelay, true, false, effectiveDelay);
        }

        var backoff = CalculateExponentialBackoff(attempt);
        return (backoff, false, false, backoff);
    }

    internal static bool TryParseRetryAfter(
        HttpResponseMessage response,
        DateTimeOffset nowUtc,
        out TimeSpan delay)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is not null)
        {
            if (retryAfter.Delta.HasValue)
            {
                if (retryAfter.Delta.Value < TimeSpan.Zero)
                {
                    delay = TimeSpan.Zero;
                    return false;
                }

                delay = retryAfter.Delta.Value;
                return true;
            }

            if (retryAfter.Date.HasValue)
            {
                delay = ComputeSafeDateDelta(retryAfter.Date.Value, nowUtc);
                return true;
            }
        }

        // Fallback for non-standard raw Retry-After values (e.g., fractional seconds or oversized integers).
        if (response.Headers.TryGetValues("Retry-After", out var values))
        {
            var raw = values.FirstOrDefault()?.Trim();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                    && !double.IsNaN(seconds)
                    && !double.IsInfinity(seconds))
                {
                    // RFC 9110 requires non-negative delay-seconds; treat negative values as malformed.
                    if (seconds < 0)
                    {
                        delay = TimeSpan.Zero;
                        return false;
                    }

                    const double maxRepresentableSeconds = 365 * 24 * 3600;
                    delay = TimeSpan.FromSeconds(Math.Min(seconds, maxRepresentableSeconds));
                    return true;
                }

                if (DateTimeOffset.TryParse(
                        raw,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var date))
                {
                    delay = ComputeSafeDateDelta(date, nowUtc);
                    return true;
                }
            }
        }

        delay = TimeSpan.Zero;
        return false;
    }

    private async Task<byte[]> BufferRequestBodyWithTimeoutAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        if (_options.PerAttemptTimeout == Timeout.InfiniteTimeSpan)
        {
            return await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }

        using var timeoutCts = new CancellationTokenSource(_options.PerAttemptTimeout, _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            return await content.ReadAsByteArrayAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TaskCanceledException(
                $"Buffering the HTTP request body timed out after {_options.PerAttemptTimeout.TotalSeconds:F1} seconds.",
                new TimeoutException("HTTP request-body buffering timeout elapsed.", ex),
                timeoutCts.Token);
        }
    }

    private async Task<HttpResponseMessage> SendAttemptWithTimeoutAsync(
        HttpRequestMessage attemptRequest,
        Action<HttpResponseMessage>? onHeadersReceived,
        CancellationToken cancellationToken)
    {
        var hasFiniteTimeout = _options.PerAttemptTimeout != Timeout.InfiniteTimeSpan;
        using var timeoutCts = hasFiniteTimeout
            ? new CancellationTokenSource(_options.PerAttemptTimeout, _timeProvider)
            : new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        HttpResponseMessage? response = null;
        try
        {
            response = await base.SendAsync(attemptRequest, linkedCts.Token).ConfigureAwait(false);
            onHeadersReceived?.Invoke(response);
            if (response.Content is not null)
            {
                // Keep buffer ceiling enforcement active even when PerAttemptTimeout is infinite.
                await response.Content.LoadIntoBufferAsync(_options.MaxResponseContentBufferSize, linkedCts.Token).ConfigureAwait(false);
            }

            var completed = response;
            response = null;
            return completed;
        }
        catch (OperationCanceledException ex) when (hasFiniteTimeout && !cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            response?.Dispose();
            throw new TaskCanceledException(
                $"The HTTP request attempt timed out after {_options.PerAttemptTimeout.TotalSeconds:F1} seconds.",
                new TimeoutException("HTTP attempt timeout elapsed.", ex),
                timeoutCts.Token);
        }
        catch
        {
            response?.Dispose();
            throw;
        }
    }

    private static TimeSpan ComputeSafeDateDelta(DateTimeOffset retryAtUtc, DateTimeOffset nowUtc)
    {
        if (retryAtUtc <= nowUtc)
            return TimeSpan.Zero;

        var delta = retryAtUtc - nowUtc;
        return delta > TimeSpan.FromDays(365) ? TimeSpan.FromDays(365) : delta;
    }

    private TimeSpan CalculateExponentialBackoff(int attempt)
    {
        var factor = Math.Pow(2, Math.Min(attempt, 10));
        var baseMs = _options.BaseBackoffDelay.TotalMilliseconds * factor;
        var clampedJitterRatio = Math.Clamp(_jitterProvider(), 0.0, 1.0);
        var jitterMs = _options.MaxJitter.TotalMilliseconds * clampedJitterRatio;
        var totalMs = Math.Min(baseMs + jitterMs, _options.MaxRetryAfterDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(Math.Max(0.0, totalMs));
    }

    private static List<KeyValuePair<string, IEnumerable<string>>> SnapshotContentHeaders(HttpContent content)
    {
        var snapshot = new List<KeyValuePair<string, IEnumerable<string>>>();
        foreach (var header in content.Headers)
        {
            if (string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;

            snapshot.Add(new KeyValuePair<string, IEnumerable<string>>(header.Key, header.Value.ToArray()));
        }

        return snapshot;
    }

    private static HttpRequestMessage CloneRequest(
        HttpRequestMessage source,
        byte[]? bufferedBody,
        List<KeyValuePair<string, IEnumerable<string>>>? contentHeaders)
    {
        var clone = new HttpRequestMessage(source.Method, source.RequestUri)
        {
            Version = source.Version,
            VersionPolicy = source.VersionPolicy
        };

        foreach (var header in source.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        IDictionary<string, object?> cloneOptions = clone.Options;
        foreach (var option in source.Options)
        {
            cloneOptions[option.Key] = option.Value;
        }

        if (bufferedBody is not null)
        {
            var content = new ByteArrayContent(bufferedBody);
            if (contentHeaders is not null)
            {
                foreach (var header in contentHeaders)
                {
                    content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }
            clone.Content = content;
        }

        return clone;
    }

    private static void ValidateOptions(RateLimitingHttpHandlerOptions options)
    {
        if (options.MaxRetries < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxRetries cannot be negative.");
        if (options.BaseBackoffDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "BaseBackoffDelay cannot be negative.");
        if (options.MinRetryDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "MinRetryDelay cannot be negative.");
        if (options.MaxRetryAfterDelay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxRetryAfterDelay must be positive.");
        if (options.MinRetryDelay > options.MaxRetryAfterDelay)
            throw new ArgumentOutOfRangeException(nameof(options), "MinRetryDelay cannot exceed MaxRetryAfterDelay.");
        if (options.MaxJitter < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxJitter cannot be negative.");
        if (options.PerAttemptTimeout != Timeout.InfiniteTimeSpan && options.PerAttemptTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "PerAttemptTimeout must be positive or Timeout.InfiniteTimeSpan.");
        if (options.MaxResponseContentBufferSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxResponseContentBufferSize must be positive.");
    }
}
