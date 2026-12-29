// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Extensions.Logging;
using NSubstitute;
using System.Runtime.InteropServices;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Helpers;

public class SecretProtectionHelperTests
{
    private readonly ILogger _logger;

    public SecretProtectionHelperTests()
    {
        _logger = Substitute.For<ILogger>();
    }

    [Fact]
    public void ProtectSecret_WithNullOrEmpty_ReturnsInput()
    {
        // Arrange & Act
        var resultNull = SecretProtectionHelper.ProtectSecret(null!, _logger);
        var resultEmpty = SecretProtectionHelper.ProtectSecret("", _logger);
        var resultWhitespace = SecretProtectionHelper.ProtectSecret("   ", _logger);

        // Assert
        resultNull.Should().BeNull();
        resultEmpty.Should().BeEmpty();
        resultWhitespace.Should().Be("   ");
    }

    [Fact]
    public void UnprotectSecret_WithNullOrEmpty_ReturnsInput()
    {
        // Arrange & Act
        var resultNull = SecretProtectionHelper.UnprotectSecret(null!, false, _logger);
        var resultEmpty = SecretProtectionHelper.UnprotectSecret("", false, _logger);
        var resultWhitespace = SecretProtectionHelper.UnprotectSecret("   ", false, _logger);

        // Assert
        resultNull.Should().BeNull();
        resultEmpty.Should().BeEmpty();
        resultWhitespace.Should().Be("   ");
    }

    [Fact]
    public void IsProtectionAvailable_ReturnsTrueOnAllSupportedPlatforms()
    {
        // Act
        var actual = SecretProtectionHelper.IsProtectionAvailable();

        // Assert
        actual.Should().BeTrue(
            because: "secret protection is supported across Windows (DPAPI), macOS (Keychain), and Linux/WSL (Secret Service / AES-256-GCM)");
    }

    [Fact]
    public void ProtectAndUnprotectSecret_OnWindows_RoundTripsCorrectly()
    {
        // This test only runs on Windows where DPAPI is available
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // Skip on non-Windows platforms
            return;
        }

        // Arrange
        var plaintext = "MySecretPassword123!@#";

        // Act
        var protectedSecret = SecretProtectionHelper.ProtectSecret(plaintext, _logger);
        var unprotectedSecret = SecretProtectionHelper.UnprotectSecret(protectedSecret, true, _logger);

        // Assert
        protectedSecret.Should().NotBeNullOrEmpty();
        protectedSecret.Should().NotBe(plaintext, "secret should be encrypted");
        unprotectedSecret.Should().Be(plaintext, "decrypted secret should match original");
    }

    [Fact]
    public void ProtectSecret_OnWindows_ProducesBase64EncodedString()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        // Arrange
        var plaintext = "TestSecret";

        // Act
        var protectedSecret = SecretProtectionHelper.ProtectSecret(plaintext, _logger);

        // Assert
        protectedSecret.Should().NotBeNullOrEmpty();
        
        // Should be valid Base64
        var isBase64 = IsBase64String(protectedSecret);
        isBase64.Should().BeTrue("protected secret should be Base64 encoded on Windows");
    }

    [Fact]
    public void ProtectSecret_OnNonWindows_EncryptsWithVersionedEnvelope()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        // Arrange — isolate the fallback key path so parallel CI tests never contend on the user's real key file.
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-nonwin-sec-{Guid.NewGuid():N}");
        var tempKeyPath = Path.Combine(tempDir, "secret.key");
        try
        {
            using var _ = SecretProtectionHelper.UseTestFallbackKeyPath(tempKeyPath);
            var plaintext = "MySecret";

            // Act
            var result = SecretProtectionHelper.ProtectSecret(plaintext, _logger);
            var roundTripped = SecretProtectionHelper.UnprotectSecret(result, true, _logger);

            // Assert
            result.Should().NotBe(plaintext,
                because: "secrets must never be stored in plaintext on macOS, Linux, or WSL");
            SecretProtectionHelper.IsProtectedEnvelope(result).Should().BeTrue(
                because: "non-Windows protection must use the versioned enc:v1: envelope format");
            roundTripped.Should().Be(plaintext,
                because: "protected secrets must round-trip cleanly on non-Windows platforms");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void UnprotectSecret_WithIsProtectedFalse_ReturnsPlaintext()
    {
        // Arrange
        var plaintext = "MyPlaintextSecret";

        // Act
        var result = SecretProtectionHelper.UnprotectSecret(plaintext, false, _logger);

        // Assert
        result.Should().Be(plaintext, "when isProtected is false, should return input as-is");
    }

    [Fact]
    public void UnprotectSecret_OnNonWindows_ReturnsInput()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        // Arrange
        var input = "SomeData";

        // Act
        var result = SecretProtectionHelper.UnprotectSecret(input, true, _logger);

        // Assert
        result.Should().Be(input, "on non-Windows platforms, should return input as-is");
    }

    [Fact]
    public void UnprotectSecret_WithInvalidBase64_ReturnsInput()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        // Arrange
        var invalidBase64 = "This is not valid base64!!!";

        // Act
        var result = SecretProtectionHelper.UnprotectSecret(invalidBase64, true, _logger);

        // Assert - should return input as-is when decryption fails
        result.Should().Be(invalidBase64, "should return input as-is when decryption fails");
    }

    [Theory]
    [InlineData("SimplePassword")]
    [InlineData("Complex!@#$%Password123")]
    [InlineData("")]
    [InlineData("Unicode-测试-🔒")]
    public void ProtectAndUnprotect_WithVariousInputs_HandlesCorrectly(string input)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        // Act
        var protectedSecret = SecretProtectionHelper.ProtectSecret(input, _logger);
        var unprotectedSecret = SecretProtectionHelper.UnprotectSecret(protectedSecret, true, _logger);

        // Assert
        if (string.IsNullOrWhiteSpace(input))
        {
            unprotectedSecret.Should().Be(input);
        }
        else
        {
            protectedSecret.Should().NotBe(input, "should be encrypted");
            unprotectedSecret.Should().Be(input, "should decrypt back to original");
        }
    }

    private sealed class FakeProcessRunner(
        Func<string, IReadOnlyList<string>, string?, (int ExitCode, string StdOut, string StdErr)> handler) : IProcessRunner
    {
        public (int ExitCode, string StandardOutput, string StandardError) Run(
            string fileName,
            IReadOnlyList<string> arguments,
            string? standardInput = null,
            int timeoutMs = 5000) => handler(fileName, arguments, standardInput);
    }

    [Fact]
    public void ProtectAndUnprotect_SimulatedMacOSKeychain_UsesStdinAndRoundTrips()
    {
        var storedKeys = new Dictionary<string, string>();
        var invocations = new List<(string FileName, IReadOnlyList<string> Args, string? Stdin)>();
        var runner = new FakeProcessRunner((file, args, stdin) =>
        {
            invocations.Add((file, args, stdin));

            if (args.Count > 0 && args[0] == "find-generic-password")
            {
                return storedKeys.TryGetValue("k", out var existing)
                    ? (0, existing + "\n", string.Empty)
                    : (44, string.Empty, "security: SecKeychainSearchCopyNext: item not found");
            }

            if (args.Count == 1 && args[0] == "-i" && stdin is not null)
            {
                var parts = stdin.Trim().Split(' ');
                var wIndex = Array.IndexOf(parts, "-w");
                if (wIndex >= 0 && wIndex + 1 < parts.Length)
                {
                    storedKeys["k"] = parts[wIndex + 1];
                    return (0, string.Empty, string.Empty);
                }
            }

            return (1, string.Empty, "error");
        });

        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-test-key-{Guid.NewGuid():N}");
        var tempKeyPath = Path.Combine(tempDir, "secret.key");
        try
        {
            var backend = new SecretProtectionHelper.PlatformSecretProtectionBackend(
                runner, SecretPlatform.MacOS, tempKeyPath);

            const string plaintext = "MacOS-Blueprint-Secret!@#";
            var protectedValue = SecretProtectionHelper.ProtectSecret(plaintext, _logger, backend);
            var decrypted = SecretProtectionHelper.UnprotectSecret(protectedValue, isProtected: true, _logger, backend);

            protectedValue.Should().StartWith("enc:v1:keychain:",
                because: "macOS Keychain protection must emit the versioned keychain envelope prefix");
            protectedValue.Should().NotContain(plaintext,
                because: "encrypted secrets must never include plaintext");
            decrypted.Should().Be(plaintext,
                because: "macOS Keychain AES-256-GCM envelope must round-trip cleanly");
            File.Exists(Path.Combine(tempDir, SecretProtectionHelper.KeyringMarkerFileName)).Should().BeTrue(
                because: "initializing a keyring key must record a non-secret owner-only marker to guard against future locked-keyring overwrites");

            var writeCall = invocations.Single(i => i.Args.Count == 1 && i.Args[0] == "-i");
            writeCall.FileName.Should().Be("/usr/bin/security",
                because: "macOS Keychain must invoke /usr/bin/security directly without a shell");
            writeCall.Args.Should().NotContain(a => a.Contains(storedKeys["k"], StringComparison.Ordinal),
                because: "encryption keys must never be passed as command-line arguments visible to ps");
            writeCall.Stdin.Should().Contain(storedKeys["k"],
                because: "keys must be supplied over stdin in interactive mode");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ProtectAndUnprotect_SimulatedMacOSKeychainInteractiveError_FallsBackToAesGcmFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-mac-fallback-{Guid.NewGuid():N}");
        var tempKeyPath = Path.Combine(tempDir, "secret.key");
        try
        {
            // Simulate headless macOS where security -i exits 0 but prints an error on stderr and stores nothing.
            var runner = new FakeProcessRunner((_, args, _) =>
            {
                if (args.Count == 1 && args[0] == "-i")
                    return (0, string.Empty, "security: User interaction is not allowed.");
                return (44, string.Empty, "not found");
            });

            var backend = new SecretProtectionHelper.PlatformSecretProtectionBackend(
                runner, SecretPlatform.MacOS, tempKeyPath);

            const string plaintext = "HeadlessMacSecret123";
            var protectedValue = SecretProtectionHelper.ProtectSecret(plaintext, _logger, backend);
            var decrypted = SecretProtectionHelper.UnprotectSecret(protectedValue, isProtected: true, _logger, backend);

            protectedValue.Should().StartWith("enc:v1:aesgcm:",
                because: "when macOS Keychain is locked or unavailable, protection must fall back to an owner-only AES-256-GCM key file");
            File.Exists(tempKeyPath).Should().BeTrue(
                because: "the fallback encryption key must be persisted in the user's private config directory");
            FileSecurityHelper.WarnIfOverlyPermissive(tempKeyPath, _logger).Should().BeFalse(
                because: "the fallback key file must be written with owner-only permissions");
            decrypted.Should().Be(plaintext,
                because: "secrets protected with the fallback key file must decrypt back to the original plaintext");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ProtectAndUnprotect_SimulatedLinuxSecretService_UsesStdinAndRoundTrips()
    {
        var storedKeys = new Dictionary<string, string>();
        var invocations = new List<(string FileName, IReadOnlyList<string> Args, string? Stdin)>();
        var runner = new FakeProcessRunner((file, args, stdin) =>
        {
            invocations.Add((file, args, stdin));

            if (args.Count > 0 && args[0] == "lookup")
            {
                return storedKeys.TryGetValue("k", out var existing)
                    ? (0, existing, string.Empty)
                    : (1, string.Empty, string.Empty);
            }

            if (args.Count > 0 && args[0] == "store" && stdin is not null)
            {
                storedKeys["k"] = stdin;
                return (0, string.Empty, string.Empty);
            }

            return (1, string.Empty, "error");
        });

        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-linux-ss-{Guid.NewGuid():N}");
        var tempKeyPath = Path.Combine(tempDir, "secret.key");
        try
        {
            var backend = new SecretProtectionHelper.PlatformSecretProtectionBackend(
                runner, SecretPlatform.Linux, tempKeyPath);

            const string plaintext = "Linux-SecretService-Value!42";
            var protectedValue = SecretProtectionHelper.ProtectSecret(plaintext, _logger, backend);
            var decrypted = SecretProtectionHelper.UnprotectSecret(protectedValue, isProtected: true, _logger, backend);

            protectedValue.Should().StartWith("enc:v1:secretservice:",
                because: "Linux Secret Service protection must emit the versioned secretservice envelope prefix");
            decrypted.Should().Be(plaintext,
                because: "Linux Secret Service AES-256-GCM envelope must round-trip cleanly");
            File.Exists(Path.Combine(tempDir, SecretProtectionHelper.KeyringMarkerFileName)).Should().BeTrue(
                because: "initializing a Linux Secret Service key must persist a non-secret owner-only marker");

            var storeCall = invocations.Single(i => i.Args.Count > 0 && i.Args[0] == "store");
            storeCall.FileName.Should().Be("secret-tool",
                because: "Linux Secret Service must invoke secret-tool directly via ArgumentList without sh -c");
            storeCall.Args.Should().NotContain(a => a.Contains(storedKeys["k"], StringComparison.Ordinal),
                because: "secret-tool store must receive the key over stdin rather than CLI arguments");
            storeCall.Stdin.Should().Be(storedKeys["k"],
                because: "secret-tool store reads the key from stdin");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ProtectAndUnprotect_SimulatedLinuxWslWithoutSecretTool_UsesAesGcmFallbackAndDetectsTampering()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-wsl-fallback-{Guid.NewGuid():N}");
        var tempKeyPath = Path.Combine(tempDir, "secret.key");
        try
        {
            var runner = new FakeProcessRunner((_, _, _) =>
                throw new System.ComponentModel.Win32Exception("secret-tool not found"));

            var backend = new SecretProtectionHelper.PlatformSecretProtectionBackend(
                runner, SecretPlatform.Linux, tempKeyPath);

            const string plaintext = "WSL-Blueprint-Secret-99";
            var protected1 = SecretProtectionHelper.ProtectSecret(plaintext, _logger, backend);
            var protected2 = SecretProtectionHelper.ProtectSecret(plaintext, _logger, backend);

            protected1.Should().StartWith("enc:v1:aesgcm:",
                because: "WSL/Linux without secret-tool must use the owner-only AES-256-GCM fallback");
            protected1.Should().NotBe(protected2,
                because: "AES-256-GCM must use a fresh random 96-bit nonce for every encryption call");

            // Defense in depth: envelope decrypts even if caller passes isProtected: false.
            SecretProtectionHelper.UnprotectSecret(protected1, isProtected: false, _logger, backend)
                .Should().Be(plaintext,
                    because: "versioned envelopes are self-describing and must decrypt regardless of the boolean flag");

            // Already-encrypted envelopes must not be double-encrypted.
            SecretProtectionHelper.ProtectSecret(protected1, _logger, backend)
                .Should().Be(protected1,
                    because: "re-protecting an existing enc:v1: envelope must be idempotent");

            // Tamper with a byte in the ciphertext payload -> GCM tag verification must reject it.
            var payloadStart = "enc:v1:aesgcm:".Length;
            var rawBytes = Convert.FromBase64String(protected1[payloadStart..]);
            rawBytes[^1] ^= 0xFF;
            var tampered = "enc:v1:aesgcm:" + Convert.ToBase64String(rawBytes);

            SecretProtectionHelper.UnprotectSecret(tampered, isProtected: true, _logger, backend)
                .Should().Be(tampered,
                    because: "tampered AES-GCM ciphertext must fail authentication and return the raw input without leaking corrupted plaintext");

            // Scheme prefix swap must also fail AAD authentication.
            var swappedScheme = "enc:v1:keychain:" + protected1[payloadStart..];
            SecretProtectionHelper.UnprotectSecret(swappedScheme, isProtected: true, _logger, backend)
                .Should().Be(swappedScheme,
                    because: "swapping the envelope scheme must fail decryption");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ProtectSecret_SimulatedMacOSKeyringErrorOrTimeout_FallsBackWithoutOverwritingKeyring()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-mac-err-{Guid.NewGuid():N}");
        var tempKeyPath = Path.Combine(tempDir, "secret.key");
        try
        {
            var writeCalled = false;
            var runner = new FakeProcessRunner((_, args, _) =>
            {
                if (args.Count == 1 && args[0] == "-i")
                {
                    writeCalled = true;
                    return (0, string.Empty, string.Empty);
                }

                // Exit 36 (locked keychain) or -1 (timeout) is Error, NOT NotFound (44).
                return (36, string.Empty, "security: SecKeychainSearchCopyNext: Interaction is not allowed.");
            });

            var backend = new SecretProtectionHelper.PlatformSecretProtectionBackend(
                runner, SecretPlatform.MacOS, tempKeyPath);

            var protectedValue = SecretProtectionHelper.ProtectSecret("DoNotOverwriteKeyring", _logger, backend);

            protectedValue.Should().StartWith("enc:v1:aesgcm:",
                because: "transient or locked keyring errors must fall back to the local owner-only AES-256-GCM key file");
            writeCalled.Should().BeFalse(
                because: "a keyring error or timeout must never overwrite an existing shared encryption key in Keychain");
            SecretProtectionHelper.UnprotectSecret(protectedValue, isProtected: true, _logger, backend)
                .Should().Be("DoNotOverwriteKeyring");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ProtectSecret_SimulatedLinuxKeyringErrorWithStderr_FallsBackWithoutOverwritingKeyring()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-linux-err-{Guid.NewGuid():N}");
        var tempKeyPath = Path.Combine(tempDir, "secret.key");
        try
        {
            var storeCalled = false;
            var runner = new FakeProcessRunner((_, args, _) =>
            {
                if (args.Count > 0 && args[0] == "store")
                {
                    storeCalled = true;
                    return (0, string.Empty, string.Empty);
                }

                // Exit 1 WITH stderr (e.g. D-Bus unreachable) is Error, NOT definite NotFound.
                return (1, string.Empty, "secret-tool: Cannot autolaunch D-Bus without X11 $DISPLAY");
            });

            var backend = new SecretProtectionHelper.PlatformSecretProtectionBackend(
                runner, SecretPlatform.Linux, tempKeyPath);

            var protectedValue = SecretProtectionHelper.ProtectSecret("LinuxDbusErrorSecret", _logger, backend);

            protectedValue.Should().StartWith("enc:v1:aesgcm:",
                because: "Linux Secret Service errors must fall back to the owner-only key file");
            storeCalled.Should().BeFalse(
                because: "a Secret Service lookup error must never overwrite an existing shared key");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ProtectSecret_SimulatedLinuxSecretServiceReadbackMismatch_FallsBackToAesGcm()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-linux-readback-{Guid.NewGuid():N}");
        var tempKeyPath = Path.Combine(tempDir, "secret.key");
        try
        {
            var runner = new FakeProcessRunner((_, args, _) =>
            {
                if (args.Count > 0 && args[0] == "store")
                    return (0, string.Empty, string.Empty);

                // Lookup always returns NotFound (exit 1, empty stderr) even after store -> readback fails.
                return (1, string.Empty, string.Empty);
            });

            var backend = new SecretProtectionHelper.PlatformSecretProtectionBackend(
                runner, SecretPlatform.Linux, tempKeyPath);

            var protectedValue = SecretProtectionHelper.ProtectSecret("VerifyReadbackSecret", _logger, backend);

            protectedValue.Should().StartWith("enc:v1:aesgcm:",
                because: "if Linux secret-tool store cannot be verified by readback, protection must fall back rather than produce an undecryptable envelope");
            SecretProtectionHelper.UnprotectSecret(protectedValue, isProtected: true, _logger, backend)
                .Should().Be("VerifyReadbackSecret");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("Linux")]
    [InlineData("MacOS")]
    [InlineData("Windows")]
    public void ResolveUserKeyDirectory_WhenAllUserPathsUnavailable_ThrowsInsteadOfFallingBackToCwd(string platformName)
    {
        var platform = Enum.Parse<SecretPlatform>(platformName);
        var act = () => SecretProtectionHelper.ResolveUserKeyDirectory(
            platform,
            _ => null,
            _ => string.Empty);

        act.Should().Throw<InvalidOperationException>(
            because: "secret.key must never fall back to Environment.CurrentDirectory (which may be a shared or version-controlled project folder)");
    }

    [Fact]
    public void ResolveUserKeyDirectory_OnUnixWithoutEnvVars_UsesUserProfileSpecialFolder()
    {
        var resolved = SecretProtectionHelper.ResolveUserKeyDirectory(
            SecretPlatform.Linux,
            _ => null,
            folder => folder == Environment.SpecialFolder.UserProfile ? "/home/devuser" : string.Empty);

        resolved.Should().Be(Path.Combine("/home/devuser", ".config", "a365"),
            because: "when XDG_CONFIG_HOME and HOME are unset, secret key storage should fall back to SpecialFolder.UserProfile rather than cwd");
    }

    [Fact]
    public void ResolveUserKeyDirectory_IgnoresRelativeXdgAndHomePaths()
    {
        var resolved = SecretProtectionHelper.ResolveUserKeyDirectory(
            SecretPlatform.Linux,
            name => name switch
            {
                "XDG_CONFIG_HOME" => "relative/xdg",
                "HOME" => "./relative-home",
                _ => null
            },
            folder => folder == Environment.SpecialFolder.UserProfile ? "/home/devuser" : string.Empty);

        resolved.Should().Be(Path.Combine("/home/devuser", ".config", "a365"),
            because: "per the XDG Base Directory Specification, relative XDG_CONFIG_HOME and HOME values must be ignored");

        var actAllRelative = () => SecretProtectionHelper.ResolveUserKeyDirectory(
            SecretPlatform.Linux,
            name => name == "XDG_CONFIG_HOME" ? "relative/xdg" : null,
            _ => "relative/profile");

        actAllRelative.Should().Throw<InvalidOperationException>(
            because: "when no absolute user directory exists, secret key resolution must fail explicitly rather than use a relative path");
    }

    [Fact]
    public void ProtectSecret_SimulatedLinuxDismissedUnlockPromptWithMarker_DoesNotOverwriteKeyring()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-linux-marker-{Guid.NewGuid():N}");
        var tempKeyPath = Path.Combine(tempDir, "secret.key");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Simulate a machine where a keyring key was previously provisioned (marker exists),
            // then the user dismisses the libsecret unlock prompt (exit 1 with empty stderr).
            File.WriteAllText(Path.Combine(tempDir, SecretProtectionHelper.KeyringMarkerFileName), "v1");

            var storeCalled = false;
            var runner = new FakeProcessRunner((_, args, _) =>
            {
                if (args.Count > 0 && args[0] == "store")
                {
                    storeCalled = true;
                    return (0, string.Empty, string.Empty);
                }

                return (1, string.Empty, string.Empty);
            });

            var backend = new SecretProtectionHelper.PlatformSecretProtectionBackend(
                runner, SecretPlatform.Linux, tempKeyPath);

            var protectedValue = SecretProtectionHelper.ProtectSecret("LockedPromptSecret", _logger, backend);

            protectedValue.Should().StartWith("enc:v1:aesgcm:",
                because: "when a keyring marker exists and lookup returns NotFound, protection must fall back cleanly");
            storeCalled.Should().BeFalse(
                because: "a dismissed Linux unlock prompt must never overwrite an existing keyring key when a marker is present");
            SecretProtectionHelper.UnprotectSecret(protectedValue, isProtected: true, _logger, backend)
                .Should().Be("LockedPromptSecret");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProtectSecret_ConcurrentFallbackKeyInitialization_UsesExclusiveLockAndSharesOneKey()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-key-race-{Guid.NewGuid():N}");
        var tempKeyPath = Path.Combine(tempDir, "secret.key");
        try
        {
            var runner = new FakeProcessRunner((_, _, _) =>
                throw new System.ComponentModel.Win32Exception("secret-tool not found"));
            var backend = new SecretProtectionHelper.PlatformSecretProtectionBackend(
                runner, SecretPlatform.Linux, tempKeyPath);

            var tasks = Enumerable.Range(0, 8)
                .Select(i => Task.Run(() =>
                    SecretProtectionHelper.ProtectSecret($"secret-{i}", _logger, backend)))
                .ToArray();

            var ciphertexts = await Task.WhenAll(tasks);

            File.Exists(tempKeyPath).Should().BeTrue();
            File.Exists(Path.Combine(tempDir, SecretProtectionHelper.FallbackKeyLockFileName)).Should().BeTrue(
                because: "fallback key initialization must serialize concurrent callers with an exclusive lock file");

            for (var i = 0; i < ciphertexts.Length; i++)
            {
                SecretProtectionHelper.UnprotectSecret(ciphertexts[i], isProtected: true, _logger, backend)
                    .Should().Be($"secret-{i}",
                        because: "every concurrent caller must encrypt with the single winning fallback key rather than overwriting it");
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("valid-token_123.+/=", true)]
    [InlineData("bad token with space", false)]
    [InlineData("bad;token", false)]
    [InlineData("bad\ntoken", false)]
    [InlineData("", false)]
    public void IsSafeKeyringToken_EnforcesStrictAllowlist(string token, bool expected)
    {
        SecretProtectionHelper.IsSafeKeyringToken(token).Should().Be(expected,
            because: "keyring tokens passed to OS credential tools must never contain whitespace, newlines, or command metacharacters");
    }

    [Fact]
    public void EnsureProtectionReady_WhenBackendWorks_SucceedsAndWhenBroken_ThrowsBeforeProvisioning()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-preflight-{Guid.NewGuid():N}");
        var tempKeyPath = Path.Combine(tempDir, "secret.key");
        try
        {
            var workingRunner = new FakeProcessRunner((_, _, _) => (-1, string.Empty, "unavailable"));
            var workingBackend = new SecretProtectionHelper.PlatformSecretProtectionBackend(
                workingRunner, SecretPlatform.Linux, tempKeyPath);

            var okAct = () => SecretProtectionHelper.EnsureProtectionReady(_logger, workingBackend);
            okAct.Should().NotThrow(
                because: "pre-flight verification must succeed when local secret protection can encrypt and decrypt");

            var failingBackend = new ThrowingSecretProtectionBackend();
            var failAct = () => SecretProtectionHelper.EnsureProtectionReady(_logger, failingBackend);
            failAct.Should().Throw<InvalidOperationException>(
                because: "pre-flight verification must fail fast before calling addPassword when key storage is broken");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProtectSecret_ConcurrentFirstTimeKeyringProvisioning_SerializesAndWritesKeyOnce()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-keyring-race-{Guid.NewGuid():N}");
        var tempKeyPath = Path.Combine(tempDir, "secret.key");
        try
        {
            string? storedKey = null;
            int writeCount = 0;
            var gate = new object();

            var runner = new FakeProcessRunner((_, args, stdin) =>
            {
                if (args.Count > 0 && args[0] == "find-generic-password")
                {
                    lock (gate)
                    {
                        return storedKey is not null
                            ? (0, storedKey, string.Empty)
                            : (44, string.Empty, "not found");
                    }
                }

                if (args.Count == 1 && args[0] == "-i")
                {
                    // Delay inside write to maximize contention if locking were missing.
                    Thread.Sleep(50);
                    var tokenPrefix = " -w ";
                    var idx = stdin!.IndexOf(tokenPrefix, StringComparison.Ordinal);
                    var key = stdin[(idx + tokenPrefix.Length)..].Trim();
                    lock (gate)
                    {
                        Interlocked.Increment(ref writeCount);
                        storedKey = key;
                    }
                    return (0, string.Empty, string.Empty);
                }

                return (-1, string.Empty, "unexpected");
            });

            var backend = new SecretProtectionHelper.PlatformSecretProtectionBackend(
                runner, SecretPlatform.MacOS, tempKeyPath);

            using var barrier = new Barrier(6);
            var tasks = Enumerable.Range(0, 6)
                .Select(i => Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    return SecretProtectionHelper.ProtectSecret($"concurrent-keyring-secret-{i}", _logger, backend);
                }))
                .ToArray();

            var ciphertexts = await Task.WhenAll(tasks);

            writeCount.Should().Be(1,
                because: "cross-process locking and post-lock keyring re-read must ensure only one process provisions the keyring key");
            for (var i = 0; i < ciphertexts.Length; i++)
            {
                ciphertexts[i].Should().StartWith("enc:v1:keychain:");
                SecretProtectionHelper.UnprotectSecret(ciphertexts[i], isProtected: true, _logger, backend)
                    .Should().Be($"concurrent-keyring-secret-{i}",
                        because: "every concurrent process must encrypt with the single provisioned keyring key");
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void UseTestFallbackKeyPath_KeepsInjectedFakeRunnerWorkingWhileIsolatingDefaultBackend()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-test-iso-{Guid.NewGuid():N}");
        var tempKeyPath = Path.Combine(tempDir, "secret.key");
        try
        {
            using var _ = SecretProtectionHelper.UseTestFallbackKeyPath(tempKeyPath);

            // Default backend must round-trip cleanly without touching real OS keyrings.
            var protectedByDefault = SecretProtectionHelper.ProtectSecret("IsolatedTestSecret", _logger);
            SecretProtectionHelper.UnprotectSecret(protectedByDefault, isProtected: true, _logger)
                .Should().Be("IsolatedTestSecret");
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                protectedByDefault.Should().StartWith("enc:v1:aesgcm:",
                    because: "UseTestFallbackKeyPath must disable real OS keyring processes on non-Windows hosts");
            }

            // Explicitly injected fake IProcessRunner must still execute when UseTestFallbackKeyPath is active.
            string? fakeKey = null;
            var fakeRunner = new FakeProcessRunner((_, args, stdin) =>
            {
                if (args.Count > 0 && args[0] == "lookup")
                    return fakeKey is not null ? (0, fakeKey, string.Empty) : (1, string.Empty, string.Empty);
                if (args.Count > 0 && args[0] == "store")
                {
                    fakeKey = stdin!.Trim();
                    return (0, string.Empty, string.Empty);
                }
                return (-1, string.Empty, string.Empty);
            });

            var fakeBackend = new SecretProtectionHelper.PlatformSecretProtectionBackend(
                fakeRunner, SecretPlatform.Linux, tempKeyPath);
            var protectedByFake = SecretProtectionHelper.ProtectSecret("FakeRunnerSecret", _logger, fakeBackend);
            protectedByFake.Should().StartWith("enc:v1:secretservice:",
                because: "explicitly injected fake process runners must remain active inside test fallback scopes");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ProtectSecret_WhenKeyringProvisioningLockIsContended_NeverWritesKeyringUnlocked()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-lock-contended-{Guid.NewGuid():N}");
        var tempKeyPath = Path.Combine(tempDir, "secret.key");
        var lockPath = Path.Combine(tempDir, SecretProtectionHelper.FallbackKeyLockFileName);
        Directory.CreateDirectory(tempDir);

        try
        {
            var writeCalled = false;
            var runner = new FakeProcessRunner((_, args, _) =>
            {
                if (args.Count == 1 && args[0] == "-i")
                {
                    writeCalled = true;
                    return (0, string.Empty, string.Empty);
                }

                // macOS exit 44 = definite NotFound.
                return (44, string.Empty, "not found");
            });

            var backend = new SecretProtectionHelper.PlatformSecretProtectionBackend(
                runner, SecretPlatform.MacOS, tempKeyPath);

            using var fastLockTiming = SecretProtectionHelper.UseTestLockTiming(maxRetries: 3, retryDelayMs: 10);
            using (var heldLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                // Case 1: no fallback secret.key yet -> must fail closed on lock contention without writing keyring unlocked.
                var actWithoutFallbackKey = () => SecretProtectionHelper.ProtectSecret("ContendedSecret1", _logger, backend);
                actWithoutFallbackKey.Should().Throw<IOException>(
                    because: "when neither the provisioning lock nor an existing fallback key is available, secret protection must fail closed");
                writeCalled.Should().BeFalse(
                    because: "OS keyring provisioning must never write a key without holding the exclusive provisioning lock");

                // Case 2: fallback secret.key already exists -> skips unlocked keyring write and uses existing fallback key cleanly.
                var existingKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                FileSecurityHelper.WriteAllTextRestricted(tempKeyPath, existingKey, _logger);

                var protectedValue = SecretProtectionHelper.ProtectSecret("ContendedSecret2", _logger, backend);
                protectedValue.Should().StartWith("enc:v1:aesgcm:",
                    because: "when the provisioning lock is contended and a fallback key exists, protection must fall back without touching the keyring");
                writeCalled.Should().BeFalse(
                    because: "OS keyring must never be written when the exclusive provisioning lock could not be acquired");
                SecretProtectionHelper.UnprotectSecret(protectedValue, isProtected: true, _logger, backend)
                    .Should().Be("ContendedSecret2");
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProtectSecret_WhenKeyringMarkerCannotBeWritten_DoesNotReturnKeyringEnvelope(bool keyAlreadyInKeyring)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-marker-fail-{Guid.NewGuid():N}");
        var tempKeyPath = Path.Combine(tempDir, "secret.key");
        var blockingMarkerDir = Path.Combine(tempDir, SecretProtectionHelper.KeyringMarkerFileName);
        Directory.CreateDirectory(tempDir);
        // A directory at the marker file path guarantees WriteAllTextRestricted fails cross-platform without requiring special ACLs.
        Directory.CreateDirectory(blockingMarkerDir);

        try
        {
            string? storedKey = keyAlreadyInKeyring
                ? Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
                : null;

            var runner = new FakeProcessRunner((_, args, stdin) =>
            {
                if (args.Count > 0 && args[0] == "lookup")
                    return storedKey is not null ? (0, storedKey, string.Empty) : (1, string.Empty, string.Empty);
                if (args.Count > 0 && args[0] == "store")
                {
                    storedKey = stdin!.Trim();
                    return (0, string.Empty, string.Empty);
                }
                return (-1, string.Empty, string.Empty);
            });

            var backend = new SecretProtectionHelper.PlatformSecretProtectionBackend(
                runner, SecretPlatform.Linux, tempKeyPath);

            var protectedValue = SecretProtectionHelper.ProtectSecret("MarkerFailSecret", _logger, backend);

            protectedValue.Should().NotStartWith("enc:v1:secretservice:",
                because: "when the keyring marker cannot be persisted, secret protection must fail closed and not emit a keyring-encrypted envelope");
            protectedValue.Should().StartWith("enc:v1:aesgcm:",
                because: "when keyring marker persistence fails, protection must fall back to the owner-only AES-256-GCM key file");
            SecretProtectionHelper.UnprotectSecret(protectedValue, isProtected: true, _logger, backend)
                .Should().Be("MarkerFailSecret");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class ThrowingSecretProtectionBackend : ISecretProtectionBackend
    {
        public SecretPlatform Platform => SecretPlatform.Windows;
        public byte[] ProtectDpapi(byte[] plaintextBytes) => throw new InvalidOperationException("Simulated key store failure");
        public byte[] UnprotectDpapi(byte[] protectedBytes) => throw new InvalidOperationException("Simulated key store failure");
        public KeyringReadResult ReadOsKeyringKey(string serviceName, string accountName, ILogger logger) => new(KeyringReadStatus.Error);
        public bool TryWriteOsKeyringKey(string serviceName, string accountName, string base64Key, ILogger logger) => false;
        public string GetFallbackKeyFilePath() => throw new InvalidOperationException("Simulated key directory failure");
    }

    private static bool IsBase64String(string value)
    {
        if (string.IsNullOrEmpty(value))
            return false;

        try
        {
            Convert.FromBase64String(value);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
