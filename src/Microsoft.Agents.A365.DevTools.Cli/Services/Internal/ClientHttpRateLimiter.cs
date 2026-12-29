// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.Agents.A365.DevTools.Cli.Services.Internal;

/// <summary>
/// Configuration for <see cref="ClientHttpRateLimiter"/>.
/// </summary>
public sealed record HttpRateLimiterOptions
{
    public int MaxConcurrentRequests { get; init; } = 4;
    public bool SerializeWriteRequests { get; init; } = true;
    public int TokenBucketCapacity { get; init; } = 10;
    public double TokensPerSecond { get; init; } = 5.0;
    public TimeSpan MinWriteInterval { get; init; } = TimeSpan.FromMilliseconds(100);
    public TimeSpan MaxServerCooldown { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan MaxCooldownWait { get; init; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// Process-wide client-side HTTP rate limiter enforcing bounded concurrency, write serialization,
/// token-bucket pacing, and cross-request server Retry-After cooldowns.
/// </summary>
public sealed class ClientHttpRateLimiter : IDisposable
{
    private readonly HttpRateLimiterOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly SemaphoreSlim _writeGate;
    private readonly object _bucketLock = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _hostCooldowns = new(StringComparer.OrdinalIgnoreCase);

    private double _availableTokens;
    private DateTimeOffset _lastRefillUtc;
    private DateTimeOffset _lastWriteUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public ClientHttpRateLimiter(
        HttpRateLimiterOptions? options = null,
        TimeProvider? timeProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        ILogger? logger = null)
    {
        _options = options ?? new HttpRateLimiterOptions();
        ValidateOptions(_options);

        _timeProvider = timeProvider ?? TimeProvider.System;
        _delayAsync = delayAsync ?? ((delay, ct) => Task.Delay(delay, _timeProvider, ct));
        _logger = logger ?? NullLogger.Instance;

        _concurrencyGate = new SemaphoreSlim(_options.MaxConcurrentRequests, _options.MaxConcurrentRequests);
        _writeGate = new SemaphoreSlim(1, 1);
        _availableTokens = _options.TokenBucketCapacity;
        _lastRefillUtc = _timeProvider.GetUtcNow();
    }

    /// <summary>
    /// Records a server-requested cooldown (e.g., from HTTP 429/503 Retry-After) for a host so
    /// subsequent requests in this process pause until the server window elapses.
    /// </summary>
    public void RecordServerCooldown(string host, TimeSpan delay)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (delay <= TimeSpan.Zero)
            return;

        var clamped = delay > _options.MaxServerCooldown ? _options.MaxServerCooldown : delay;
        var until = _timeProvider.GetUtcNow() + clamped;
        _hostCooldowns.AddOrUpdate(
            host,
            until,
            (_, existing) => until > existing ? until : existing);
    }

    /// <summary>
    /// Acquires rate-limit and concurrency permits for an outgoing HTTP attempt.
    /// Loops until host cooldown, write spacing, and token availability are all satisfied atomically.
    /// Fails fast with <see cref="RateLimitExceededException"/> when remaining host cooldown exceeds
    /// <paramref name="maxCooldownWait"/> (or <see cref="HttpRateLimiterOptions.MaxCooldownWait"/>).
    /// </summary>
    public async Task<IDisposable> AcquireAsync(
        string? host,
        bool isWriteRequest,
        CancellationToken cancellationToken = default,
        TimeSpan? maxCooldownWait = null,
        ILogger? logger = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (maxCooldownWait.HasValue && maxCooldownWait.Value <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxCooldownWait), "maxCooldownWait must be positive.");

        var effectiveMaxCooldownWait = maxCooldownWait ?? _options.MaxCooldownWait;
        var effectiveLogger = logger ?? _logger;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (TryGetRemainingHostCooldown(host, out var preGateCooldown))
            {
                if (preGateCooldown > effectiveMaxCooldownWait)
                {
                    throw RateLimitExceededException.ForHostCooldown(host!, preGateCooldown, effectiveMaxCooldownWait);
                }

                effectiveLogger.LogWarning(
                    "Host {Host} is in server-requested cooldown; waiting {WaitSeconds:F1}s before sending request.",
                    host,
                    preGateCooldown.TotalSeconds);
                await _delayAsync(preGateCooldown, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var acquiredWriteGate = false;
            var acquiredConcurrencyGate = false;
            var waitBeforeRetry = TimeSpan.Zero;
            var waitIsHostCooldown = false;
            try
            {
                if (isWriteRequest && _options.SerializeWriteRequests)
                {
                    await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    acquiredWriteGate = true;
                }

                await _concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquiredConcurrencyGate = true;

                // Revalidate host cooldown, write spacing, and token availability atomically before admission.
                if (TryGetRemainingHostCooldown(host, out var postGateCooldown))
                {
                    if (postGateCooldown > effectiveMaxCooldownWait)
                    {
                        throw RateLimitExceededException.ForHostCooldown(host!, postGateCooldown, effectiveMaxCooldownWait);
                    }

                    waitBeforeRetry = postGateCooldown;
                    waitIsHostCooldown = true;
                }
                else
                {
                    lock (_bucketLock)
                    {
                        var now = _timeProvider.GetUtcNow();
                        RefillLocked(now);

                        var writeWait = TimeSpan.Zero;
                        if (isWriteRequest
                            && _options.SerializeWriteRequests
                            && _options.MinWriteInterval > TimeSpan.Zero
                            && _lastWriteUtc != DateTimeOffset.MinValue)
                        {
                            var elapsed = now - _lastWriteUtc;
                            if (elapsed < _options.MinWriteInterval)
                            {
                                writeWait = _options.MinWriteInterval - elapsed;
                            }
                        }

                        var tokenWait = _availableTokens >= 1.0
                            ? TimeSpan.Zero
                            : TimeSpan.FromSeconds((1.0 - _availableTokens) / _options.TokensPerSecond);

                        waitBeforeRetry = writeWait > tokenWait ? writeWait : tokenWait;
                        if (waitBeforeRetry <= TimeSpan.Zero)
                        {
                            _availableTokens -= 1.0;
                            if (isWriteRequest)
                            {
                                _lastWriteUtc = now;
                            }

                            return new Lease(this, acquiredWriteGate);
                        }
                    }
                }
            }
            catch
            {
                if (acquiredConcurrencyGate)
                    _concurrencyGate.Release();
                if (acquiredWriteGate)
                    _writeGate.Release();
                throw;
            }

            // Release all gates before logging or sleeping so unrelated callers are never blocked during waits.
            if (acquiredConcurrencyGate)
                _concurrencyGate.Release();
            if (acquiredWriteGate)
                _writeGate.Release();

            if (waitIsHostCooldown)
            {
                effectiveLogger.LogWarning(
                    "Host {Host} is in server-requested cooldown; waiting {WaitSeconds:F1}s before sending request.",
                    host,
                    waitBeforeRetry.TotalSeconds);
            }

            await _delayAsync(waitBeforeRetry, cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _concurrencyGate.Dispose();
        _writeGate.Dispose();
    }

    private bool TryGetRemainingHostCooldown(string? host, out TimeSpan remaining)
    {
        remaining = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(host) || !_hostCooldowns.TryGetValue(host, out var until))
            return false;

        var now = _timeProvider.GetUtcNow();
        if (until <= now)
        {
            _hostCooldowns.TryRemove(new KeyValuePair<string, DateTimeOffset>(host, until));
            return false;
        }

        remaining = until - now;
        return true;
    }

    private void RefillLocked(DateTimeOffset now)
    {
        if (now <= _lastRefillUtc)
            return;

        var elapsedSeconds = (now - _lastRefillUtc).TotalSeconds;
        _availableTokens = Math.Min(
            _options.TokenBucketCapacity,
            _availableTokens + elapsedSeconds * _options.TokensPerSecond);
        _lastRefillUtc = now;
    }

    private void ReleaseLease(bool releaseWriteGate)
    {
        if (_disposed)
            return;

        _concurrencyGate.Release();
        if (releaseWriteGate)
            _writeGate.Release();
    }

    private static void ValidateOptions(HttpRateLimiterOptions options)
    {
        if (options.MaxConcurrentRequests < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrentRequests must be at least 1.");
        if (options.TokenBucketCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "TokenBucketCapacity must be at least 1.");
        if (options.TokensPerSecond <= 0 || double.IsNaN(options.TokensPerSecond) || double.IsInfinity(options.TokensPerSecond))
            throw new ArgumentOutOfRangeException(nameof(options), "TokensPerSecond must be a positive finite number.");
        if (options.MinWriteInterval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "MinWriteInterval cannot be negative.");
        if (options.MaxServerCooldown <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxServerCooldown must be positive.");
        if (options.MaxCooldownWait <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxCooldownWait must be positive.");
    }

    private sealed class Lease(ClientHttpRateLimiter owner, bool releaseWriteGate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.ReleaseLease(releaseWriteGate);
            }
        }
    }
}
