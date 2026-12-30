// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Extensions.Logging;

namespace Microsoft.Agents.A365.DevTools.Cli.Helpers;

internal enum SecretPlatform
{
    Windows,
    MacOS,
    Linux
}

internal enum KeyringReadStatus
{
    Found,
    NotFound,
    Error
}

internal readonly record struct KeyringReadResult(KeyringReadStatus Status, string? Value = null);

internal interface IProcessRunner
{
    (int ExitCode, string StandardOutput, string StandardError) Run(
        string fileName,
        IReadOnlyList<string> arguments,
        string? standardInput = null,
        int timeoutMs = 5000);
}

internal interface ISecretProtectionBackend
{
    SecretPlatform Platform { get; }

    byte[] ProtectDpapi(byte[] plaintextBytes);

    byte[] UnprotectDpapi(byte[] protectedBytes);

    KeyringReadResult ReadOsKeyringKey(string serviceName, string accountName, ILogger logger);

    bool TryWriteOsKeyringKey(string serviceName, string accountName, string base64Key, ILogger logger);

    string GetFallbackKeyFilePath();
}

/// <summary>
/// Protects and unprotects sensitive secrets across Windows (DPAPI), macOS (Keychain),
/// and Linux/WSL (Secret Service with owner-only AES-256-GCM key-file fallback).
/// </summary>
public static class SecretProtectionHelper
{
    internal const string EnvelopePrefix = "enc:v1:";
    internal const string SchemeKeychain = "keychain";
    internal const string SchemeSecretService = "secretservice";
    internal const string SchemeAesGcm = "aesgcm";
    internal const string SchemeDpapi = "dpapi";

    internal const string KeyringServiceName = "Microsoft.Agents.A365.DevTools.Cli";
    internal const string KeyringAccountName = "secret-protection-key-v1";
    internal const string FallbackKeyFileName = "secret.key";
    internal const string FallbackKeyLockFileName = "secret.key.lock";
    internal const string KeyringMarkerFileName = "secret-keyring.marker";

    private const int KeySizeBytes = 32;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const int KeyFileRaceMaxRetries = 5;
    private const int KeyFileRaceRetryDelayMs = 25;
    // Wait up to 7.5s for the per-user lock so it covers a 5s OS keyring subprocess call.
    private const int KeyFileLockMaxRetries = 150;
    private const int KeyFileLockRetryDelayMs = 50;

    private static readonly Regex SafeKeyringTokenPattern = new(@"^[A-Za-z0-9._+/=-]+$", RegexOptions.Compiled);
    private static readonly ISecretProtectionBackend DefaultBackend = new PlatformSecretProtectionBackend(new SystemProcessRunner());
    private static readonly AsyncLocal<string?> TestFallbackKeyPathOverride = new();
    private static readonly AsyncLocal<ISecretProtectionBackend?> TestBackendOverride = new();
    private static readonly AsyncLocal<(int MaxRetries, int RetryDelayMs)?> TestLockTimingOverride = new();

    /// <summary>
    /// Isolates the fallback key file path for the current async execution flow during tests
    /// and disables real OS keyring process invocation so tests never touch user credentials.
    /// </summary>
    internal static IDisposable UseTestFallbackKeyPath(string keyPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyPath);
        var previous = TestFallbackKeyPathOverride.Value;
        TestFallbackKeyPathOverride.Value = keyPath;
        return new TestFallbackKeyPathScope(previous);
    }

    /// <summary>
    /// Overrides the active secret protection backend for the current async execution flow during tests.
    /// </summary>
    internal static IDisposable UseTestBackend(ISecretProtectionBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        var previous = TestBackendOverride.Value;
        TestBackendOverride.Value = backend;
        return new TestBackendScope(previous);
    }

    internal static IDisposable UseTestLockTiming(int maxRetries, int retryDelayMs)
    {
        var previous = TestLockTimingOverride.Value;
        TestLockTimingOverride.Value = (maxRetries, retryDelayMs);
        return new TestLockTimingScope(previous);
    }

    private sealed class TestFallbackKeyPathScope(string? previous) : IDisposable
    {
        public void Dispose() => TestFallbackKeyPathOverride.Value = previous;
    }

    private sealed class TestBackendScope(ISecretProtectionBackend? previous) : IDisposable
    {
        public void Dispose() => TestBackendOverride.Value = previous;
    }

    private sealed class TestLockTimingScope((int MaxRetries, int RetryDelayMs)? previous) : IDisposable
    {
        public void Dispose() => TestLockTimingOverride.Value = previous;
    }

    /// <summary>
    /// Encrypts a plaintext secret using platform-specific protection.
    /// Windows uses DPAPI (CurrentUser); macOS uses Keychain; Linux/WSL uses Secret Service with an owner-only AES-256-GCM key-file fallback.
    /// </summary>
    public static string ProtectSecret(string plaintext, ILogger logger) =>
        ProtectSecret(plaintext, logger, TestBackendOverride.Value ?? DefaultBackend);

    /// <summary>
    /// Decrypts a protected secret across all supported schemes while remaining compatible with legacy plaintext configs.
    /// </summary>
    public static string UnprotectSecret(string protectedData, bool isProtected, ILogger logger) =>
        UnprotectSecret(protectedData, isProtected, logger, TestBackendOverride.Value ?? DefaultBackend);

    /// <summary>
    /// Verifies that local secret protection can encrypt and decrypt before provisioning credentials in Entra ID.
    /// </summary>
    public static void EnsureProtectionReady(ILogger logger) =>
        EnsureProtectionReady(logger, TestBackendOverride.Value ?? DefaultBackend);

    internal static void EnsureProtectionReady(ILogger logger, ISecretProtectionBackend backend)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(backend);

        const string probe = "a365-protection-preflight";
        var protectedProbe = ProtectSecret(probe, logger, backend);
        var roundTripped = UnprotectSecret(protectedProbe, isProtected: true, logger, backend);
        if (!string.Equals(roundTripped, probe, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Secret protection pre-flight verification failed: encrypted probe could not be decrypted.");
        }
    }

    /// <summary>
    /// Indicates whether secret protection is available on the current platform.
    /// </summary>
    public static bool IsProtectionAvailable() => true;

    /// <summary>
    /// Returns true when <paramref name="value"/> carries a versioned encrypted envelope prefix.
    /// </summary>
    public static bool IsProtectedEnvelope(string? value) =>
        !string.IsNullOrEmpty(value) && value.StartsWith(EnvelopePrefix, StringComparison.Ordinal);

    internal static string ProtectSecret(string plaintext, ILogger logger, ISecretProtectionBackend backend)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(backend);

        if (string.IsNullOrWhiteSpace(plaintext))
        {
            return plaintext;
        }

        if (IsProtectedEnvelope(plaintext))
        {
            return plaintext;
        }

        if (backend.Platform == SecretPlatform.Windows)
        {
            var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
            try
            {
                var protectedBytes = backend.ProtectDpapi(plaintextBytes);
                return Convert.ToBase64String(protectedBytes);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to encrypt secret with Windows DPAPI.");
                throw new InvalidOperationException("Failed to protect secret using Windows DPAPI.", ex);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintextBytes);
            }
        }

        var (scheme, keyBytes) = ResolveOrCreateEncryptionKey(backend, logger);
        try
        {
            var payload = EncryptAesGcm(plaintext, keyBytes, scheme);
            return $"{EnvelopePrefix}{scheme}:{payload}";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    internal static string UnprotectSecret(
        string protectedData,
        bool isProtected,
        ILogger logger,
        ISecretProtectionBackend backend)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(backend);

        if (string.IsNullOrWhiteSpace(protectedData))
        {
            return protectedData;
        }

        try
        {
            if (IsProtectedEnvelope(protectedData))
            {
                return UnprotectEnvelope(protectedData, logger, backend);
            }

            if (!isProtected)
            {
                return protectedData;
            }

            if (backend.Platform == SecretPlatform.Windows)
            {
                var protectedBytes = Convert.FromBase64String(protectedData);
                var plaintextBytes = backend.UnprotectDpapi(protectedBytes);
                try
                {
                    return Encoding.UTF8.GetString(plaintextBytes);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plaintextBytes);
                }
            }

            logger.LogWarning("Secret was protected with Windows DPAPI and cannot be decrypted on this platform.");
            return protectedData;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to decrypt protected secret: {Message}", ex.Message);
            return protectedData;
        }
    }

    private static string UnprotectEnvelope(
        string envelope,
        ILogger logger,
        ISecretProtectionBackend backend)
    {
        var remainder = envelope[EnvelopePrefix.Length..];
        var separatorIndex = remainder.IndexOf(':');
        if (separatorIndex <= 0 || separatorIndex == remainder.Length - 1)
        {
            throw new FormatException("Malformed encrypted secret envelope.");
        }

        var scheme = remainder[..separatorIndex];
        var payload = remainder[(separatorIndex + 1)..];

        if (string.Equals(scheme, SchemeDpapi, StringComparison.Ordinal))
        {
            if (backend.Platform != SecretPlatform.Windows)
            {
                throw new PlatformNotSupportedException("DPAPI-protected secrets can only be decrypted on Windows.");
            }

            var protectedBytes = Convert.FromBase64String(payload);
            var plaintextBytes = backend.UnprotectDpapi(protectedBytes);
            try
            {
                return Encoding.UTF8.GetString(plaintextBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintextBytes);
            }
        }

        var keyBytes = ResolveExistingDecryptionKey(scheme, backend, logger);
        try
        {
            return DecryptAesGcm(payload, keyBytes, scheme);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    private static (string Scheme, byte[] Key) ResolveOrCreateEncryptionKey(
        ISecretProtectionBackend backend,
        ILogger logger)
    {
        var osScheme = backend.Platform == SecretPlatform.MacOS
            ? SchemeKeychain
            : SchemeSecretService;

        var readResult = backend.ReadOsKeyringKey(KeyringServiceName, KeyringAccountName, logger);
        if (readResult.Status == KeyringReadStatus.Found)
        {
            if (TryDecodeKey(readResult.Value, out var osKeyBytes))
            {
                if (TryWriteKeyringMarker(backend, logger))
                {
                    return (osScheme, osKeyBytes);
                }

                // Fail closed on marker persistence failure so a later locked-keyring run cannot overwrite the key.
                CryptographicOperations.ZeroMemory(osKeyBytes);
                logger.LogWarning(
                    "Could not persist OS credential store marker for {Scheme}; falling back to owner-only AES-256-GCM key file.",
                    osScheme);
            }
            else
            {
                // Do not overwrite an existing keyring entry whose contents could not be decoded.
                logger.LogWarning(
                    "Existing key in OS credential store ({Scheme}) is invalid; using owner-only AES-256-GCM key file without modifying keyring.",
                    osScheme);
            }
        }
        else if (readResult.Status == KeyringReadStatus.NotFound)
        {
            // Linux libsecret returns exit 1 with empty stderr both on true absence and on a dismissed unlock prompt;
            // a local marker proves a keyring key was previously provisioned, so never overwrite it.
            if (HasKeyringMarker(backend))
            {
                logger.LogWarning(
                    "OS credential store ({Scheme}) reported key not found, but a prior keyring marker exists (keyring may be locked). " +
                    "Falling back to owner-only AES-256-GCM key file without overwriting the OS credential store.",
                    osScheme);
            }
            else
            {
                // Serialize first-time keyring provisioning across concurrent processes; never write to the keyring unlocked.
                using var keyringLock = TryAcquireKeyringProvisioningLock(backend, logger);
                if (keyringLock is null)
                {
                    logger.LogWarning(
                        "Could not acquire exclusive provisioning lock for OS credential store ({Scheme}); " +
                        "skipping unlocked keyring provisioning and falling back to owner-only AES-256-GCM key file.",
                        osScheme);
                }
                else
                {
                    var reReadResult = backend.ReadOsKeyringKey(KeyringServiceName, KeyringAccountName, logger);
                    if (reReadResult.Status == KeyringReadStatus.Found)
                    {
                        if (TryDecodeKey(reReadResult.Value, out var winningKeyBytes))
                        {
                            if (TryWriteKeyringMarker(backend, logger))
                            {
                                return (osScheme, winningKeyBytes);
                            }

                            CryptographicOperations.ZeroMemory(winningKeyBytes);
                            logger.LogWarning(
                                "Could not persist OS credential store marker for {Scheme}; falling back to owner-only AES-256-GCM key file.",
                                osScheme);
                        }
                        else
                        {
                            logger.LogWarning(
                                "Existing key in OS credential store ({Scheme}) is invalid; using owner-only AES-256-GCM key file without modifying keyring.",
                                osScheme);
                        }
                    }
                    else if (reReadResult.Status == KeyringReadStatus.NotFound && !HasKeyringMarker(backend))
                    {
                        var generatedKey = RandomNumberGenerator.GetBytes(KeySizeBytes);
                        var generatedBase64 = Convert.ToBase64String(generatedKey);
                        if (backend.TryWriteOsKeyringKey(KeyringServiceName, KeyringAccountName, generatedBase64, logger))
                        {
                            if (TryWriteKeyringMarker(backend, logger))
                            {
                                logger.LogDebug("Initialized secret encryption key in OS credential store ({Scheme}).", osScheme);
                                return (osScheme, generatedKey);
                            }

                            CryptographicOperations.ZeroMemory(generatedKey);
                            logger.LogWarning(
                                "Initialized key in OS credential store ({Scheme}), but could not persist the keyring marker; " +
                                "falling back to owner-only AES-256-GCM key file.",
                                osScheme);
                        }
                        else
                        {
                            CryptographicOperations.ZeroMemory(generatedKey);
                            logger.LogDebug("OS credential store write failed ({Scheme}); using owner-only AES-256-GCM key file.", osScheme);
                        }
                    }
                    else if (reReadResult.Status == KeyringReadStatus.NotFound)
                    {
                        logger.LogWarning(
                            "OS credential store ({Scheme}) reported key not found after lock acquisition, and a keyring marker exists. " +
                            "Falling back to owner-only AES-256-GCM key file without overwriting the OS credential store.",
                            osScheme);
                    }
                    else
                    {
                        logger.LogWarning(
                            "OS credential store ({Scheme}) returned an error during provisioning; using owner-only AES-256-GCM key file without modifying keyring.",
                            osScheme);
                    }
                }
            }
        }
        else
        {
            logger.LogWarning(
                "OS credential store ({Scheme}) returned an error or timed out; using owner-only AES-256-GCM key file without modifying keyring.",
                osScheme);
        }

        var fileKey = ReadOrCreateFallbackFileKey(backend.GetFallbackKeyFilePath(), logger);
        return (SchemeAesGcm, fileKey);
    }

    private static FileStream? TryAcquireKeyringProvisioningLock(ISecretProtectionBackend backend, ILogger logger)
    {
        try
        {
            var fallbackPath = backend.GetFallbackKeyFilePath();
            var dir = Path.GetDirectoryName(Path.GetFullPath(fallbackPath));
            if (string.IsNullOrEmpty(dir))
            {
                return null;
            }

            FileSecurityHelper.EnsureRestrictedDirectory(dir, logger);
            var lockPath = Path.Combine(dir, FallbackKeyLockFileName);
            return AcquireExclusiveKeyLock(lockPath, logger);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogDebug(ex, "Could not acquire keyring provisioning lock.");
            return null;
        }
    }

    private static string? TryGetKeyringMarkerPath(ISecretProtectionBackend backend)
    {
        try
        {
            var fallbackPath = backend.GetFallbackKeyFilePath();
            var dir = Path.GetDirectoryName(Path.GetFullPath(fallbackPath));
            return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, KeyringMarkerFileName);
        }
        catch
        {
            return null;
        }
    }

    private static bool HasKeyringMarker(ISecretProtectionBackend backend)
    {
        var markerPath = TryGetKeyringMarkerPath(backend);
        return !string.IsNullOrEmpty(markerPath) && File.Exists(markerPath);
    }

    private static bool TryWriteKeyringMarker(ISecretProtectionBackend backend, ILogger logger)
    {
        var markerPath = TryGetKeyringMarkerPath(backend);
        if (string.IsNullOrEmpty(markerPath))
        {
            return false;
        }

        if (File.Exists(markerPath))
        {
            return true;
        }

        try
        {
            var dir = Path.GetDirectoryName(markerPath);
            if (!string.IsNullOrEmpty(dir))
            {
                FileSecurityHelper.EnsureRestrictedDirectory(dir, logger);
            }

            FileSecurityHelper.WriteAllTextRestricted(markerPath, "v1", logger);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Could not write keyring marker file at '{Path}'.", markerPath);
            return false;
        }
    }

    private static byte[] ResolveExistingDecryptionKey(
        string scheme,
        ISecretProtectionBackend backend,
        ILogger logger)
    {
        if (string.Equals(scheme, SchemeKeychain, StringComparison.Ordinal) ||
            string.Equals(scheme, SchemeSecretService, StringComparison.Ordinal))
        {
            var readResult = backend.ReadOsKeyringKey(KeyringServiceName, KeyringAccountName, logger);
            if (readResult.Status != KeyringReadStatus.Found || !TryDecodeKey(readResult.Value, out var keyBytes))
            {
                throw new CryptographicException($"Encryption key for scheme '{scheme}' was not found in the OS credential store.");
            }

            return keyBytes;
        }

        if (string.Equals(scheme, SchemeAesGcm, StringComparison.Ordinal))
        {
            var keyPath = backend.GetFallbackKeyFilePath();
            if (!File.Exists(keyPath))
            {
                throw new CryptographicException($"Local encryption key file was not found at '{keyPath}'.");
            }

            FileSecurityHelper.WarnIfOverlyPermissive(keyPath, logger);
            var rawKey = File.ReadAllText(keyPath, Encoding.UTF8).Trim();
            if (!TryDecodeKey(rawKey, out var keyBytes))
            {
                throw new CryptographicException($"Local encryption key file at '{keyPath}' is invalid.");
            }

            return keyBytes;
        }

        throw new NotSupportedException($"Unsupported secret protection scheme '{scheme}'.");
    }

    private static byte[] ReadOrCreateFallbackFileKey(string keyPath, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyPath);

        var fullKeyPath = Path.GetFullPath(keyPath);
        var keyDir = Path.GetDirectoryName(fullKeyPath)
            ?? throw new InvalidOperationException("Cannot determine directory for fallback encryption key.");
        FileSecurityHelper.EnsureRestrictedDirectory(keyDir, logger);

        if (File.Exists(fullKeyPath))
        {
            return ReadWinningKeyWithRetry(fullKeyPath, logger);
        }

        // Hold an exclusive lock file around key creation so concurrent Unix processes cannot overwrite each other via File.Move.
        var lockPath = Path.Combine(keyDir, FallbackKeyLockFileName);
        using var keyLock = AcquireExclusiveKeyLock(lockPath, logger);

        if (File.Exists(fullKeyPath))
        {
            return ReadWinningKeyWithRetry(fullKeyPath, logger);
        }

        var newKey = RandomNumberGenerator.GetBytes(KeySizeBytes);
        var encoded = Encoding.UTF8.GetBytes(Convert.ToBase64String(newKey));
        var tempPath = Path.Combine(keyDir, $".{FallbackKeyFileName}.tmp.{Guid.NewGuid():N}");

        try
        {
            // Write to an owner-only temp file and atomically move without overwriting so partial keys are never visible.
            using (var stream = FileSecurityHelper.CreateRestrictedFileStream(tempPath, FileMode.CreateNew, FileAccess.Write, logger))
            {
                stream.Write(encoded, 0, encoded.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullKeyPath, overwrite: false);
            FileSecurityHelper.RestrictFilePermissions(fullKeyPath, logger);
            return newKey;
        }
        catch (IOException) when (File.Exists(fullKeyPath))
        {
            TryDeleteTempKeyQuietly(tempPath);
            CryptographicOperations.ZeroMemory(newKey);
            return ReadWinningKeyWithRetry(fullKeyPath, logger);
        }
        catch
        {
            TryDeleteTempKeyQuietly(tempPath);
            CryptographicOperations.ZeroMemory(newKey);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encoded);
        }
    }

    private static FileStream AcquireExclusiveKeyLock(string lockPath, ILogger logger)
    {
        var (maxRetries, retryDelayMs) = TestLockTimingOverride.Value ?? (KeyFileLockMaxRetries, KeyFileLockRetryDelayMs);
        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                return FileSecurityHelper.CreateRestrictedFileStream(
                    lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, logger);
            }
            catch (IOException) when (attempt < maxRetries - 1)
            {
                Thread.Sleep(retryDelayMs);
            }
        }

        throw new IOException($"Timed out acquiring exclusive lock on '{lockPath}' for secret key initialization.");
    }

    private static byte[] ReadWinningKeyWithRetry(string fullKeyPath, ILogger logger)
    {
        for (var attempt = 0; attempt < KeyFileRaceMaxRetries; attempt++)
        {
            try
            {
                FileSecurityHelper.WarnIfOverlyPermissive(fullKeyPath, logger);
                var winner = File.ReadAllText(fullKeyPath, Encoding.UTF8).Trim();
                if (TryDecodeKey(winner, out var winnerKey))
                {
                    return winnerKey;
                }

                throw new CryptographicException($"Local encryption key file at '{fullKeyPath}' is invalid.");
            }
            catch (IOException) when (attempt < KeyFileRaceMaxRetries - 1)
            {
                Thread.Sleep(KeyFileRaceRetryDelayMs);
            }
        }

        throw new CryptographicException($"Could not read local encryption key file at '{fullKeyPath}'.");
    }

    private static void TryDeleteTempKeyQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp key file.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp key file.
        }
    }

    internal static string ResolveUserKeyDirectory(
        SecretPlatform platform,
        Func<string, string?> getEnv,
        Func<Environment.SpecialFolder, string> getSpecialFolder)
    {
        if (platform == SecretPlatform.Windows)
        {
            var localAppData = getEnv("LocalAppData");
            if (IsFullyQualifiedForPlatform(localAppData, platform))
            {
                return Path.Combine(localAppData!, AuthenticationConstants.ApplicationName);
            }

            var specialLocalAppData = getSpecialFolder(Environment.SpecialFolder.LocalApplicationData);
            if (IsFullyQualifiedForPlatform(specialLocalAppData, platform))
            {
                return Path.Combine(specialLocalAppData, AuthenticationConstants.ApplicationName);
            }

            var userProfile = getSpecialFolder(Environment.SpecialFolder.UserProfile);
            if (IsFullyQualifiedForPlatform(userProfile, platform))
            {
                return Path.Combine(userProfile, ".a365");
            }
        }
        else
        {
            // Per the XDG Base Directory Specification, relative XDG_CONFIG_HOME / HOME values are invalid and must be ignored.
            var xdgConfigHome = getEnv("XDG_CONFIG_HOME");
            if (IsFullyQualifiedForPlatform(xdgConfigHome, platform))
            {
                return Path.Combine(xdgConfigHome!, "a365");
            }

            var home = getEnv("HOME");
            if (IsFullyQualifiedForPlatform(home, platform))
            {
                return Path.Combine(home!, ".config", "a365");
            }

            var userProfile = getSpecialFolder(Environment.SpecialFolder.UserProfile);
            if (IsFullyQualifiedForPlatform(userProfile, platform))
            {
                return Path.Combine(userProfile, ".config", "a365");
            }
        }

        // Never fall back to Environment.CurrentDirectory because the cwd is typically a shared or version-controlled project folder.
        throw new InvalidOperationException(
            "Unable to determine a private user configuration directory for secret key storage. Set an absolute HOME or XDG_CONFIG_HOME path.");
    }

    private static bool IsFullyQualifiedForPlatform(string? path, SecretPlatform platform)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (platform == SecretPlatform.Windows)
        {
            return Path.IsPathFullyQualified(path);
        }

        // On Unix platforms, absolute paths start with '/'; also accept Windows drive-qualified paths when tests run on Windows hosts.
        return path.StartsWith('/') || (OperatingSystem.IsWindows() && Path.IsPathFullyQualified(path));
    }

    private static string EncryptAesGcm(string plaintext, byte[] keyBytes, string scheme)
    {
        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var tag = new byte[TagSizeBytes];
        var ciphertext = new byte[plaintextBytes.Length];
        var associatedData = Encoding.UTF8.GetBytes($"a365:secret:v1:{scheme}");

        try
        {
            using var aesGcm = new AesGcm(keyBytes, TagSizeBytes);
            aesGcm.Encrypt(nonce, plaintextBytes, ciphertext, tag, associatedData);

            var combined = new byte[NonceSizeBytes + TagSizeBytes + ciphertext.Length];
            Buffer.BlockCopy(nonce, 0, combined, 0, NonceSizeBytes);
            Buffer.BlockCopy(tag, 0, combined, NonceSizeBytes, TagSizeBytes);
            Buffer.BlockCopy(ciphertext, 0, combined, NonceSizeBytes + TagSizeBytes, ciphertext.Length);
            return Convert.ToBase64String(combined);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }
    }

    private static string DecryptAesGcm(string base64Payload, byte[] keyBytes, string scheme)
    {
        var combined = Convert.FromBase64String(base64Payload);
        if (combined.Length < NonceSizeBytes + TagSizeBytes)
        {
            throw new CryptographicException("Encrypted secret payload is truncated.");
        }

        var nonce = combined.AsSpan(0, NonceSizeBytes);
        var tag = combined.AsSpan(NonceSizeBytes, TagSizeBytes);
        var ciphertext = combined.AsSpan(NonceSizeBytes + TagSizeBytes);
        var plaintextBytes = new byte[ciphertext.Length];
        var associatedData = Encoding.UTF8.GetBytes($"a365:secret:v1:{scheme}");

        try
        {
            using var aesGcm = new AesGcm(keyBytes, TagSizeBytes);
            aesGcm.Decrypt(nonce, ciphertext, tag, plaintextBytes, associatedData);
            return Encoding.UTF8.GetString(plaintextBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }
    }

    private static bool TryDecodeKey(string? base64Key, out byte[] keyBytes)
    {
        keyBytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(base64Key))
        {
            return false;
        }

        try
        {
            var decoded = Convert.FromBase64String(base64Key.Trim());
            if (decoded.Length != KeySizeBytes)
            {
                CryptographicOperations.ZeroMemory(decoded);
                return false;
            }

            keyBytes = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    internal static bool IsSafeKeyringToken(string value) =>
        !string.IsNullOrWhiteSpace(value) && SafeKeyringTokenPattern.IsMatch(value);

    internal sealed class PlatformSecretProtectionBackend : ISecretProtectionBackend
    {
        private readonly IProcessRunner _processRunner;
        private readonly SecretPlatform? _platformOverride;
        private readonly string? _fallbackKeyPathOverride;

        public PlatformSecretProtectionBackend(
            IProcessRunner processRunner,
            SecretPlatform? platformOverride = null,
            string? fallbackKeyPathOverride = null)
        {
            _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
            _platformOverride = platformOverride;
            _fallbackKeyPathOverride = fallbackKeyPathOverride;
        }

        public SecretPlatform Platform => _platformOverride ?? (
            OperatingSystem.IsWindows() ? SecretPlatform.Windows :
            OperatingSystem.IsMacOS() ? SecretPlatform.MacOS :
            SecretPlatform.Linux);

        public byte[] ProtectDpapi(byte[] plaintextBytes)
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("Windows DPAPI is only available on Windows.");
            }

            return ProtectedData.Protect(plaintextBytes, optionalEntropy: null, scope: DataProtectionScope.CurrentUser);
        }

        public byte[] UnprotectDpapi(byte[] protectedBytes)
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("Windows DPAPI is only available on Windows.");
            }

            return ProtectedData.Unprotect(protectedBytes, optionalEntropy: null, scope: DataProtectionScope.CurrentUser);
        }

        private bool IsRealOsKeyringDisabledForTests() =>
            _processRunner is SystemProcessRunner && !string.IsNullOrWhiteSpace(TestFallbackKeyPathOverride.Value);

        public KeyringReadResult ReadOsKeyringKey(string serviceName, string accountName, ILogger logger)
        {
            if (IsRealOsKeyringDisabledForTests())
            {
                return new KeyringReadResult(KeyringReadStatus.Error);
            }

            if (!IsSafeKeyringToken(serviceName) || !IsSafeKeyringToken(accountName))
            {
                return new KeyringReadResult(KeyringReadStatus.Error);
            }

            try
            {
                (int exitCode, string stdout, string stderr) = Platform switch
                {
                    SecretPlatform.MacOS => _processRunner.Run(
                        "/usr/bin/security",
                        ["find-generic-password", "-s", serviceName, "-a", accountName, "-w"]),
                    SecretPlatform.Linux => _processRunner.Run(
                        "secret-tool",
                        ["lookup", "service", serviceName, "account", accountName]),
                    _ => (-1, string.Empty, string.Empty)
                };

                if (exitCode == 0 && !string.IsNullOrWhiteSpace(stdout))
                {
                    return new KeyringReadResult(KeyringReadStatus.Found, stdout.Trim());
                }

                // Distinguish definite NotFound from transient/locked/timeout errors so we never overwrite an existing key.
                if (Platform == SecretPlatform.MacOS && exitCode == 44)
                {
                    return new KeyringReadResult(KeyringReadStatus.NotFound);
                }

                if (Platform == SecretPlatform.Linux && exitCode == 1 && string.IsNullOrWhiteSpace(stderr))
                {
                    return new KeyringReadResult(KeyringReadStatus.NotFound);
                }

                return new KeyringReadResult(KeyringReadStatus.Error);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "OS credential store lookup unavailable on {Platform}", Platform);
                return new KeyringReadResult(KeyringReadStatus.Error);
            }
        }

        public bool TryWriteOsKeyringKey(string serviceName, string accountName, string base64Key, ILogger logger)
        {
            if (IsRealOsKeyringDisabledForTests())
            {
                return false;
            }

            if (!IsSafeKeyringToken(serviceName) || !IsSafeKeyringToken(accountName) || !IsSafeKeyringToken(base64Key))
            {
                return false;
            }

            try
            {
                // Pass keys exclusively over stdin so secrets never appear in process argument lists.
                (int exitCode, _, string stderr) = Platform switch
                {
                    SecretPlatform.MacOS => _processRunner.Run(
                        "/usr/bin/security",
                        ["-i"],
                        standardInput: $"add-generic-password -U -s {serviceName} -a {accountName} -w {base64Key}\n"),
                    SecretPlatform.Linux => _processRunner.Run(
                        "secret-tool",
                        ["store", "--label=Agent 365 CLI Secret Key", "service", serviceName, "account", accountName],
                        standardInput: base64Key),
                    _ => (-1, string.Empty, string.Empty)
                };

                if (exitCode != 0)
                {
                    return false;
                }

                if (Platform == SecretPlatform.MacOS &&
                    !string.IsNullOrWhiteSpace(stderr) &&
                    stderr.Contains("security:", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                // Re-read after writing on both macOS and Linux to confirm the credential store persisted the key.
                var readBack = ReadOsKeyringKey(serviceName, accountName, logger);
                return readBack.Status == KeyringReadStatus.Found &&
                       string.Equals(readBack.Value, base64Key, StringComparison.Ordinal);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "OS credential store write unavailable on {Platform}", Platform);
                return false;
            }
        }

        public string GetFallbackKeyFilePath()
        {
            if (!string.IsNullOrWhiteSpace(_fallbackKeyPathOverride))
            {
                return _fallbackKeyPathOverride;
            }

            if (!string.IsNullOrWhiteSpace(TestFallbackKeyPathOverride.Value))
            {
                return TestFallbackKeyPathOverride.Value;
            }

            var userDir = ResolveUserKeyDirectory(
                Platform,
                Environment.GetEnvironmentVariable,
                Environment.GetFolderPath);
            return Path.Combine(userDir, FallbackKeyFileName);
        }
    }

    private sealed class SystemProcessRunner : IProcessRunner
    {
        public (int ExitCode, string StandardOutput, string StandardError) Run(
            string fileName,
            IReadOnlyList<string> arguments,
            string? standardInput = null,
            int timeoutMs = 5000)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardInput = standardInput is not null,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            foreach (var arg in arguments)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return (-1, string.Empty, "Process failed to start.");
            }

            using var cts = new CancellationTokenSource(timeoutMs);
            Task<string>? stdoutTask = null;
            Task<string>? stderrTask = null;

            try
            {
                stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
                stderrTask = process.StandardError.ReadToEndAsync(cts.Token);

                if (standardInput is not null)
                {
                    process.StandardInput.WriteAsync(standardInput.AsMemory(), cts.Token).GetAwaiter().GetResult();
                    process.StandardInput.FlushAsync(cts.Token).GetAwaiter().GetResult();
                    process.StandardInput.Close();
                }

                // Single deadline bounds both process exit and all redirected stdout/stderr reads.
                Task.WhenAll(process.WaitForExitAsync(cts.Token), stdoutTask, stderrTask)
                    .GetAwaiter()
                    .GetResult();

                return (
                    process.ExitCode,
                    stdoutTask.GetAwaiter().GetResult(),
                    stderrTask.GetAwaiter().GetResult());
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                return (-1, string.Empty, "Process timed out.");
            }
            catch
            {
                TryKillProcessTree(process);
                throw;
            }
            finally
            {
                if (standardInput is not null)
                {
                    try { process.StandardInput.Dispose(); } catch { /* best-effort */ }
                }

                try { process.StandardOutput.Dispose(); } catch { /* best-effort */ }
                try { process.StandardError.Dispose(); } catch { /* best-effort */ }

                ObserveQuietly(stdoutTask);
                ObserveQuietly(stderrTask);
            }
        }

        private static void TryKillProcessTree(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort process cleanup on timeout or error.
            }
        }

        private static void ObserveQuietly(Task? task)
        {
            if (task is null)
            {
                return;
            }

            if (task.IsCompleted)
            {
                _ = task.Exception;
            }
            else
            {
                _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
    }
}

