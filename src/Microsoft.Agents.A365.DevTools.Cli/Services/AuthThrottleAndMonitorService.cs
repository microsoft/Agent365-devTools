// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.Agents.A365.DevTools.Cli.Services;

/// <summary>
/// Enforces per-process and local rolling-window rate limits and emits structured security alerts
/// for device-code sign-ins and bootstrap directory queries.
/// </summary>
public sealed class AuthThrottleAndMonitorService : IAuthThrottleAndMonitorService, IDisposable
{
    internal const string StateFileName = "auth-throttle-state.json";
    internal const string LockFileName = "auth-throttle-state.lock";
    private const int DefaultMaxPersistedEntriesPerKey = 200;
    private const int MaxAllowedAttemptsPerWindow = 10_000;
    private const int DefaultMaxCrossProcessLockAttempts = 25;
    private static readonly TimeSpan MaxAllowedFutureSkew = TimeSpan.FromMinutes(1);
    private static readonly Regex SafeDomainTenantRegex = new(@"^[a-zA-Z0-9.-]{1,128}$", RegexOptions.Compiled);

    private enum CrossProcessLockOutcome
    {
        NotApplicable,
        Acquired,
        ContentionTimeout,
        FilesystemUnavailable
    }

    private readonly ILogger _logger;
    private readonly AuthThrottleOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Action<AuthSecurityEvent>? _onSecurityEvent;
    private readonly int _maxCrossProcessLockAttempts;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<(AuthThrottleOperation Operation, string TenantScope), List<DateTimeOffset>> _inMemoryHistory = new();

    private bool _disposed;

    public AuthThrottleAndMonitorService(
        ILogger? logger = null,
        AuthThrottleOptions? options = null,
        TimeProvider? timeProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        Action<AuthSecurityEvent>? onSecurityEvent = null)
        : this(logger, options, timeProvider, delayAsync, onSecurityEvent, DefaultMaxCrossProcessLockAttempts)
    {
    }

    internal AuthThrottleAndMonitorService(
        ILogger? logger,
        AuthThrottleOptions? options,
        TimeProvider? timeProvider,
        Func<TimeSpan, CancellationToken, Task>? delayAsync,
        Action<AuthSecurityEvent>? onSecurityEvent,
        int maxCrossProcessLockAttempts)
    {
        _logger = logger ?? NullLogger.Instance;
        _options = options ?? new AuthThrottleOptions { PersistToDisk = false };
        ValidatePolicy(_options.DeviceCodePolicy, nameof(AuthThrottleOptions.DeviceCodePolicy));
        ValidatePolicy(_options.BootstrapQueryPolicy, nameof(AuthThrottleOptions.BootstrapQueryPolicy));
        if (maxCrossProcessLockAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(maxCrossProcessLockAttempts), "Must be at least 1.");

        _timeProvider = timeProvider ?? TimeProvider.System;
        _delayAsync = delayAsync ?? ((delay, ct) => Task.Delay(delay, _timeProvider, ct));
        _onSecurityEvent = onSecurityEvent;
        _maxCrossProcessLockAttempts = maxCrossProcessLockAttempts;
    }

    /// <summary>
    /// Creates a production instance backed by the user's owner-only CLI state directory.
    /// </summary>
    public static AuthThrottleAndMonitorService CreatePersistent(ILogger<AuthThrottleAndMonitorService> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        var stateDir = Path.Combine(ConfigService.GetGlobalConfigDirectory(), "state");
        return new AuthThrottleAndMonitorService(
            logger,
            new AuthThrottleOptions
            {
                PersistToDisk = true,
                StateDirectory = stateDir
            });
    }

    /// <summary>
    /// Creates an isolated in-memory instance used when DI does not provide a shared persistent instance.
    /// </summary>
    internal static AuthThrottleAndMonitorService CreateInMemory(ILogger? logger = null) =>
        new(logger, new AuthThrottleOptions { PersistToDisk = false });

    public Task EnforceDeviceCodeSignInAsync(
        string? tenantId,
        string action,
        CancellationToken cancellationToken = default) =>
        EnforceAsync(AuthThrottleOperation.DeviceCodeSignIn, tenantId, action, cancellationToken);

    public Task EnforceBootstrapQueryAsync(
        string? tenantId,
        string action,
        CancellationToken cancellationToken = default) =>
        EnforceAsync(AuthThrottleOperation.BootstrapQuery, tenantId, action, cancellationToken);

    public async Task EnforceAsync(
        AuthThrottleOperation operation,
        string? tenantId,
        string action,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        // Never consume authentication or bootstrap quota for already-canceled requests.
        cancellationToken.ThrowIfCancellationRequested();

        var policy = GetPolicy(operation);
        var tenantScope = SanitizeTenantForLog(tenantId);
        var historyKey = (operation, tenantScope);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

            AuthSecurityEvent? eventToEmit = null;
            AuthSecurityEvent? anomalyToEmit = null;
            RateLimitExceededException? rateLimitEx = null;
            var lockContentionTimedOut = false;
            TimeSpan cooldownWait = TimeSpan.Zero;
            var admitted = false;

            FileStream? crossProcessLock = null;
            try
            {
                var (lockOutcome, lockStream) = await TryAcquireCrossProcessLockAsync(cancellationToken).ConfigureAwait(false);
                crossProcessLock = lockStream;

                var now = _timeProvider.GetUtcNow();

                // Never read or overwrite shared disk state unlocked when another process holds the lock.
                if (lockOutcome == CrossProcessLockOutcome.ContentionTimeout)
                {
                    var retryAfter = TimeSpan.FromSeconds(2);
                    lockContentionTimedOut = true;
                    rateLimitEx = RateLimitExceededException.ForLockContention(operation, retryAfter);
                }
                else
                {
                    // Only touch disk state when holding the cross-process lock; degrade cleanly to pure in-memory otherwise.
                    var useDisk = lockOutcome == CrossProcessLockOutcome.Acquired;
                    var diskState = useDisk ? TryReadDiskStateLocked() : null;
                    var timestamps = MergeAndPruneKeyLocked(historyKey, policy.Window, now, diskState);

                    if (timestamps.Count >= policy.MaxAttemptsPerWindow)
                    {
                        var retryAfter = (timestamps[0] + policy.Window) - now;
                        if (retryAfter < TimeSpan.Zero)
                            retryAfter = TimeSpan.Zero;

                        eventToEmit = new AuthSecurityEvent(
                            operation,
                            AuthSecurityEventKind.RateLimitExceeded,
                            action,
                            tenantScope,
                            timestamps.Count,
                            policy.MaxAttemptsPerWindow,
                            policy.Window,
                            retryAfter,
                            now);

                        rateLimitEx = new RateLimitExceededException(
                            operation,
                            timestamps.Count,
                            policy.MaxAttemptsPerWindow,
                            policy.Window,
                            retryAfter);
                    }
                    else if (policy.MinCooldown > TimeSpan.Zero && timestamps.Count > 0)
                    {
                        var elapsed = now - timestamps[^1];
                        if (elapsed < policy.MinCooldown)
                        {
                            cooldownWait = policy.MinCooldown - elapsed;
                            eventToEmit = new AuthSecurityEvent(
                                operation,
                                AuthSecurityEventKind.Throttled,
                                action,
                                tenantScope,
                                timestamps.Count,
                                policy.MaxAttemptsPerWindow,
                                policy.Window,
                                cooldownWait,
                                now);
                        }
                    }

                    if (rateLimitEx is null && cooldownWait <= TimeSpan.Zero)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        timestamps.Add(now);
                        var maxRetained = GetMaxRetainedEntries(operation);
                        if (timestamps.Count > maxRetained)
                        {
                            timestamps.RemoveRange(0, timestamps.Count - maxRetained);
                        }

                        _inMemoryHistory[historyKey] = timestamps;
                        if (useDisk)
                        {
                            TryPersistStateLocked(now, diskState);
                        }

                        eventToEmit = new AuthSecurityEvent(
                            operation,
                            AuthSecurityEventKind.AttemptRecorded,
                            action,
                            tenantScope,
                            timestamps.Count,
                            policy.MaxAttemptsPerWindow,
                            policy.Window,
                            TimeSpan.Zero,
                            now);

                        if (timestamps.Count >= policy.AnomalyThreshold)
                        {
                            anomalyToEmit = new AuthSecurityEvent(
                                operation,
                                AuthSecurityEventKind.AnomalyDetected,
                                action,
                                tenantScope,
                                timestamps.Count,
                                policy.MaxAttemptsPerWindow,
                                policy.Window,
                                TimeSpan.Zero,
                                now);
                        }

                        admitted = true;
                    }
                }
            }
            finally
            {
                crossProcessLock?.Dispose();
                if (!_disposed)
                {
                    _gate.Release();
                }
            }

            // Emit logs and external monitoring callbacks strictly OUTSIDE _gate and file lock to prevent reentrancy deadlocks.
            if (lockContentionTimedOut)
            {
                _logger.LogWarning(
                    "Another 'a365' CLI process currently holds the local authentication state lock; skipping {Operation} for action {Action}. Retry in {RetryAfterSeconds}s.",
                    operation,
                    action,
                    (int)Math.Ceiling(rateLimitEx!.RetryAfter.TotalSeconds));
            }

            if (eventToEmit is not null)
            {
                EmitSecurityEvent(eventToEmit);
            }

            if (anomalyToEmit is not null)
            {
                EmitSecurityEvent(anomalyToEmit);
            }

            if (rateLimitEx is not null)
            {
                throw rateLimitEx;
            }

            if (admitted)
            {
                return;
            }

            await _delayAsync(cooldownWait, cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _gate.Dispose();
    }

    internal static string SanitizeTenantForLog(string? tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
            return "unknown";

        var trimmed = tenantId.Trim();
        if (Guid.TryParse(trimmed, out var guid))
            return guid.ToString("D").ToLowerInvariant();

        // Never log email addresses / UPNs or arbitrary strings containing '@'.
        if (trimmed.Contains('@', StringComparison.Ordinal))
            return "redacted";

        return SafeDomainTenantRegex.IsMatch(trimmed) ? trimmed.ToLowerInvariant() : "redacted";
    }

    private AuthThrottlePolicy GetPolicy(AuthThrottleOperation operation) =>
        operation == AuthThrottleOperation.DeviceCodeSignIn
            ? _options.DeviceCodePolicy
            : _options.BootstrapQueryPolicy;

    private int GetMaxRetainedEntries(AuthThrottleOperation operation) =>
        Math.Max(DefaultMaxPersistedEntriesPerKey, GetPolicy(operation).MaxAttemptsPerWindow + 10);

    private void EmitSecurityEvent(AuthSecurityEvent securityEvent)
    {
        var windowSeconds = (int)securityEvent.Window.TotalSeconds;
        switch (securityEvent.Kind)
        {
            case AuthSecurityEventKind.AttemptRecorded:
                _logger.LogDebug(
                    securityEvent.Operation == AuthThrottleOperation.DeviceCodeSignIn
                        ? AuthSecurityEventIds.DeviceCodeAttemptRecorded
                        : AuthSecurityEventIds.BootstrapQueryRecorded,
                    "Recorded {Operation} attempt {AttemptCount}/{MaxAttempts} within {WindowSeconds}s for action {Action} in tenant {TenantScope}.",
                    securityEvent.Operation,
                    securityEvent.AttemptCount,
                    securityEvent.MaxAttempts,
                    windowSeconds,
                    securityEvent.Action,
                    securityEvent.TenantScope);
                break;

            case AuthSecurityEventKind.Throttled:
                _logger.LogWarning(
                    securityEvent.Operation == AuthThrottleOperation.DeviceCodeSignIn
                        ? AuthSecurityEventIds.DeviceCodeThrottled
                        : AuthSecurityEventIds.BootstrapQueryThrottled,
                    "Security throttle: Delaying {Operation} for action {Action} in tenant {TenantScope} by {CooldownSeconds:F1}s " +
                    "({AttemptCount}/{MaxAttempts} attempts in {WindowSeconds}s).",
                    securityEvent.Operation,
                    securityEvent.Action,
                    securityEvent.TenantScope,
                    securityEvent.DelayOrRetryAfter.TotalSeconds,
                    securityEvent.AttemptCount,
                    securityEvent.MaxAttempts,
                    windowSeconds);
                break;

            case AuthSecurityEventKind.AnomalyDetected:
                _logger.LogWarning(
                    securityEvent.Operation == AuthThrottleOperation.DeviceCodeSignIn
                        ? AuthSecurityEventIds.DeviceCodeAnomalyDetected
                        : AuthSecurityEventIds.BootstrapQueryAnomalyDetected,
                    "Security alert: Abnormal {Operation} frequency detected ({AttemptCount}/{MaxAttempts} attempts in {WindowSeconds}s) " +
                    "for action {Action} in tenant {TenantScope}.",
                    securityEvent.Operation,
                    securityEvent.AttemptCount,
                    securityEvent.MaxAttempts,
                    windowSeconds,
                    securityEvent.Action,
                    securityEvent.TenantScope);
                break;

            case AuthSecurityEventKind.RateLimitExceeded:
                _logger.LogError(
                    securityEvent.Operation == AuthThrottleOperation.DeviceCodeSignIn
                        ? AuthSecurityEventIds.DeviceCodeRateLimitExceeded
                        : AuthSecurityEventIds.BootstrapQueryRateLimitExceeded,
                    "Security alert: {Operation} rate limit exceeded ({AttemptCount}/{MaxAttempts} attempts in {WindowSeconds}s) " +
                    "for action {Action} in tenant {TenantScope}. Retry after {RetryAfterSeconds}s.",
                    securityEvent.Operation,
                    securityEvent.AttemptCount,
                    securityEvent.MaxAttempts,
                    windowSeconds,
                    securityEvent.Action,
                    securityEvent.TenantScope,
                    (int)Math.Ceiling(securityEvent.DelayOrRetryAfter.TotalSeconds));
                break;
        }

        _onSecurityEvent?.Invoke(securityEvent);
    }

    private List<DateTimeOffset> MergeAndPruneKeyLocked(
        (AuthThrottleOperation Operation, string TenantScope) key,
        TimeSpan window,
        DateTimeOffset now,
        PersistedThrottleState? diskState)
    {
        var cutoff = now - window;
        var maxAllowed = now + MaxAllowedFutureSkew;

        var counts = new Dictionary<long, int>();
        if (_inMemoryHistory.TryGetValue(key, out var existingList))
        {
            foreach (var ts in existingList)
            {
                if (ts < cutoff || ts > maxAllowed)
                    continue;

                var ticks = ts.UtcTicks;
                counts[ticks] = counts.TryGetValue(ticks, out var c) ? c + 1 : 1;
            }
        }

        var diskList = GetDiskTicksForKey(diskState, key);
        if (diskList is not null)
        {
            var diskCounts = new Dictionary<long, int>();
            foreach (var ticks in diskList)
            {
                if (ticks < DateTimeOffset.MinValue.Ticks || ticks > DateTimeOffset.MaxValue.Ticks)
                    continue;

                var ts = new DateTimeOffset(ticks, TimeSpan.Zero);
                if (ts < cutoff || ts > maxAllowed)
                    continue;

                diskCounts[ticks] = diskCounts.TryGetValue(ticks, out var c) ? c + 1 : 1;
            }

            // Multiset max merge preserves identical-tick attempts without duplicating our own writes.
            foreach (var kvp in diskCounts)
            {
                var existing = counts.TryGetValue(kvp.Key, out var c) ? c : 0;
                if (kvp.Value > existing)
                {
                    counts[kvp.Key] = kvp.Value;
                }
            }
        }

        var merged = new List<DateTimeOffset>();
        foreach (var kvp in counts.OrderBy(k => k.Key))
        {
            var ts = new DateTimeOffset(kvp.Key, TimeSpan.Zero);
            for (int i = 0; i < kvp.Value; i++)
            {
                merged.Add(ts);
            }
        }

        var maxRetained = GetMaxRetainedEntries(key.Operation);
        if (merged.Count > maxRetained)
        {
            merged.RemoveRange(0, merged.Count - maxRetained);
        }

        _inMemoryHistory[key] = merged;
        return merged;
    }

    private static List<long>? GetDiskTicksForKey(
        PersistedThrottleState? diskState,
        (AuthThrottleOperation Operation, string TenantScope) key)
    {
        if (diskState is null)
            return null;

        var map = key.Operation == AuthThrottleOperation.DeviceCodeSignIn
            ? diskState.DeviceCodeSignInsByTenant
            : diskState.BootstrapQueriesByTenant;

        if (map is not null)
        {
            foreach (var kvp in map)
            {
                if (string.Equals(kvp.Key, key.TenantScope, StringComparison.OrdinalIgnoreCase))
                    return kvp.Value;
            }
        }

        // Backward compatibility with legacy flat-array state files.
        if (string.Equals(key.TenantScope, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            return key.Operation == AuthThrottleOperation.DeviceCodeSignIn
                ? diskState.DeviceCodeSignIns
                : diskState.BootstrapQueries;
        }

        return null;
    }

    private async Task<(CrossProcessLockOutcome Outcome, FileStream? LockStream)> TryAcquireCrossProcessLockAsync(
        CancellationToken cancellationToken)
    {
        if (!_options.PersistToDisk || string.IsNullOrWhiteSpace(_options.StateDirectory))
            return (CrossProcessLockOutcome.NotApplicable, null);

        string lockPath;
        try
        {
            var stateDir = _options.StateDirectory;
            if (!TryEnsureOwnerOnlyDirectory(stateDir))
                return (CrossProcessLockOutcome.FilesystemUnavailable, null);

            lockPath = Path.Combine(stateDir, LockFileName);
            if (File.Exists(lockPath) && IsSymlinkFile(lockPath))
                return (CrossProcessLockOutcome.FilesystemUnavailable, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.LogDebug(ex, "Auth throttle state directory unavailable; degrading to in-memory tracking.");
            return (CrossProcessLockOutcome.FilesystemUnavailable, null);
        }

        for (int attempt = 0; attempt < _maxCrossProcessLockAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return (CrossProcessLockOutcome.Acquired, OpenOwnerOnlyLockFile(lockPath));
            }
            catch (IOException ex) when (IsLockContentionException(ex, lockPath))
            {
                if (attempt >= _maxCrossProcessLockAttempts - 1)
                {
                    _logger.LogDebug("Timed out waiting for cross-process auth throttle lock held by another 'a365' CLI process.");
                    return (CrossProcessLockOutcome.ContentionTimeout, null);
                }

                var backoffMs = Math.Min(15 * (attempt + 1), 150);
                await Task.Delay(backoffMs, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _logger.LogDebug(ex, "Could not open auth throttle lock file; degrading to in-memory tracking.");
                return (CrossProcessLockOutcome.FilesystemUnavailable, null);
            }
        }

        return (CrossProcessLockOutcome.ContentionTimeout, null);
    }

    private static bool IsLockContentionException(IOException ex, string lockPath)
    {
        if (OperatingSystem.IsWindows())
        {
            // ERROR_SHARING_VIOLATION (32) or ERROR_LOCK_VIOLATION (33)
            const int errorSharingViolation = unchecked((int)0x80070020);
            const int errorLockViolation = unchecked((int)0x80070021);
            return ex.HResult is errorSharingViolation or errorLockViolation;
        }

        // On Unix, FileShare.None flock contention raises IOException on an existing lock file.
        return File.Exists(lockPath);
    }

    private PersistedThrottleState? TryReadDiskStateLocked()
    {
        if (!_options.PersistToDisk || string.IsNullOrWhiteSpace(_options.StateDirectory))
            return null;

        try
        {
            var stateDir = _options.StateDirectory;
            if (!Directory.Exists(stateDir) || HasSymlinkOrReparsePointInDirectoryPath(stateDir))
                return null;

            var statePath = Path.Combine(stateDir, StateFileName);
            if (!File.Exists(statePath) || IsSymlinkFile(statePath))
                return null;

            var json = File.ReadAllText(statePath);
            return JsonSerializer.Deserialize<PersistedThrottleState>(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            _logger.LogDebug(ex, "Could not read persisted auth throttle state; using in-memory history.");
            return null;
        }
    }

    private void TryPersistStateLocked(DateTimeOffset now, PersistedThrottleState? existingDiskState)
    {
        if (!_options.PersistToDisk || string.IsNullOrWhiteSpace(_options.StateDirectory))
            return;

        string? tempPath = null;
        try
        {
            var stateDir = _options.StateDirectory;
            if (!TryEnsureOwnerOnlyDirectory(stateDir))
            {
                _logger.LogDebug("Skipping auth throttle state persistence because state directory is a symbolic link.");
                return;
            }

            var statePath = Path.Combine(stateDir, StateFileName);
            if (File.Exists(statePath) && IsSymlinkFile(statePath))
            {
                _logger.LogDebug("Skipping auth throttle state persistence because state file is a symbolic link.");
                return;
            }

            // Collect all known (operation, tenant) keys across memory and disk so no tenant or operation is clobbered.
            var allKeys = new HashSet<(AuthThrottleOperation, string)>(_inMemoryHistory.Keys);
            if (existingDiskState?.DeviceCodeSignInsByTenant is not null)
            {
                foreach (var tenant in existingDiskState.DeviceCodeSignInsByTenant.Keys)
                    allKeys.Add((AuthThrottleOperation.DeviceCodeSignIn, SanitizeTenantForLog(tenant)));
            }

            if (existingDiskState?.BootstrapQueriesByTenant is not null)
            {
                foreach (var tenant in existingDiskState.BootstrapQueriesByTenant.Keys)
                    allKeys.Add((AuthThrottleOperation.BootstrapQuery, SanitizeTenantForLog(tenant)));
            }

            var deviceCodeMap = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
            var bootstrapMap = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in allKeys)
            {
                var window = GetPolicy(key.Item1).Window;
                var pruned = MergeAndPruneKeyLocked(key, window, now, existingDiskState);
                if (pruned.Count == 0)
                {
                    _inMemoryHistory.Remove(key);
                    continue;
                }

                var ticks = pruned.Select(t => t.UtcTicks).ToList();
                if (key.Item1 == AuthThrottleOperation.DeviceCodeSignIn)
                    deviceCodeMap[key.Item2] = ticks;
                else
                    bootstrapMap[key.Item2] = ticks;
            }

            var payload = new PersistedThrottleState
            {
                DeviceCodeSignInsByTenant = deviceCodeMap,
                BootstrapQueriesByTenant = bootstrapMap
            };

            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            tempPath = Path.Combine(stateDir, $"{StateFileName}.{Guid.NewGuid():N}.tmp");

            WriteOwnerOnlyFile(tempPath, bytes);
            File.Move(tempPath, statePath, overwrite: true);
            tempPath = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.LogDebug(ex, "Could not persist auth throttle state; continuing with in-memory history.");
        }
        finally
        {
            if (tempPath is not null)
            {
                try { File.Delete(tempPath); }
                catch { /* best-effort temp cleanup */ }
            }
        }
    }

    private static FileStream OpenOwnerOnlyLockFile(string lockPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return OpenUnixOwnerOnlyLockFile(lockPath);
        }

        return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    [UnsupportedOSPlatform("windows")]
    private static FileStream OpenUnixOwnerOnlyLockFile(string lockPath)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        };

        return new FileStream(lockPath, options);
    }

    internal static bool TryEnsureOwnerOnlyDirectory(string directoryPath)
    {
        // Reject symbolic links and junctions before creating directories or modifying Unix permissions.
        if (HasSymlinkOrReparsePointInDirectoryPath(directoryPath))
            return false;

        Directory.CreateDirectory(directoryPath);

        if (IsSymlinkDirectory(directoryPath))
            return false;

        if (!OperatingSystem.IsWindows())
        {
            SetUnixOwnerOnlyDirectoryMode(directoryPath);
        }

        return true;
    }

    [UnsupportedOSPlatform("windows")]
    private static void SetUnixOwnerOnlyDirectoryMode(string directoryPath)
    {
        File.SetUnixFileMode(
            directoryPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void WriteOwnerOnlyFile(string filePath, byte[] bytes)
    {
        if (!OperatingSystem.IsWindows())
        {
            WriteUnixOwnerOnlyFile(filePath, bytes);
            return;
        }

        using var stream = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    [UnsupportedOSPlatform("windows")]
    private static void WriteUnixOwnerOnlyFile(string filePath, byte[] bytes)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        };

        using var stream = new FileStream(filePath, options);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    private static bool HasSymlinkOrReparsePointInDirectoryPath(string directoryPath)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        if (IsSymlinkDirectory(normalized))
            return true;

        // Inspect missing ancestors up to the deepest existing directory so CreateDirectory cannot traverse a link.
        var current = normalized;
        while (!Directory.Exists(current))
        {
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                break;

            current = Path.TrimEndingDirectorySeparator(parent);
            if (IsSymlinkDirectory(current))
                return true;
        }

        // Also inspect the immediate parent when the directory exists.
        if (Directory.Exists(normalized))
        {
            var parent = Path.GetDirectoryName(normalized);
            if (!string.IsNullOrEmpty(parent))
            {
                var trimmedParent = Path.TrimEndingDirectorySeparator(parent);
                if (!string.Equals(trimmedParent, normalized, StringComparison.Ordinal)
                    && IsSymlinkDirectory(trimmedParent))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsSymlinkDirectory(string path) => IsSymlinkOrReparsePoint(path, isDirectory: true);

    private static bool IsSymlinkFile(string path) => IsSymlinkOrReparsePoint(path, isDirectory: false);

    private static bool IsSymlinkOrReparsePoint(string path, bool isDirectory)
    {
        try
        {
            FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
            if (info.LinkTarget is not null)
                return true;

            if (!Path.Exists(path))
                return false;

            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void ValidatePolicy(AuthThrottlePolicy policy, string paramName)
    {
        ArgumentNullException.ThrowIfNull(policy, paramName);
        if (policy.Window <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(paramName, "Window must be positive.");
        if (policy.MinCooldown < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(paramName, "MinCooldown cannot be negative.");
        if (policy.MaxAttemptsPerWindow < 1 || policy.MaxAttemptsPerWindow > MaxAllowedAttemptsPerWindow)
            throw new ArgumentOutOfRangeException(paramName, $"MaxAttemptsPerWindow must be between 1 and {MaxAllowedAttemptsPerWindow}.");
        if (policy.AnomalyThreshold < 1)
            throw new ArgumentOutOfRangeException(paramName, "AnomalyThreshold must be at least 1.");
    }

    private sealed class PersistedThrottleState
    {
        public Dictionary<string, List<long>>? DeviceCodeSignInsByTenant { get; set; }
        public Dictionary<string, List<long>>? BootstrapQueriesByTenant { get; set; }
        public List<long>? DeviceCodeSignIns { get; set; }
        public List<long>? BootstrapQueries { get; set; }
    }
}
