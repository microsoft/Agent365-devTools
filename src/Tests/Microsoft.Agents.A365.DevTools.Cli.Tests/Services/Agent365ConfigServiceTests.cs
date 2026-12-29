// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Services;

[CollectionDefinition("ConfigTests", DisableParallelization = true)]
public class ConfigTestCollection { }

/// <summary>
/// Unit tests for ConfigService class with the new Agent365Config two-file model.
/// Tests LoadAsync (merge), SaveStateAsync (split), validation, and file operations.
/// </summary>
[Collection("ConfigTests")]
public class Agent365ConfigServiceTests : IDisposable
{
    private readonly string _testDirectory;
    private readonly ConfigService _service;
    private readonly IDisposable _secretKeyScope;

    public Agent365ConfigServiceTests()
    {
        _testDirectory = Path.Combine(Path.GetTempPath(), $"agent365-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_testDirectory);
        _secretKeyScope = SecretProtectionHelper.UseTestFallbackKeyPath(Path.Combine(_testDirectory, "secret.key"));
        _service = new ConfigService();
    }

    public void Dispose()
    {
        _secretKeyScope.Dispose();
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }

    #region LoadAsync Tests

    [Fact]
    public async Task LoadAsync_ThrowsFileNotFoundException_WhenConfigFileDoesNotExist()
    {
        // Arrange
        var configPath = Path.Combine(_testDirectory, "nonexistent.json");

        // Act & Assert
        await Assert.ThrowsAsync<ConfigFileNotFoundException>(
            () => _service.LoadAsync(configPath));
    }

    [Fact]
    public async Task LoadAsync_LoadsStaticConfigOnly_WhenStateFileDoesNotExist()
    {
        // Arrange
        var configPath = Path.Combine(_testDirectory, "a365.config.json");
        var staticConfig = new
        {
            tenantId = "12345678-1234-1234-1234-123456789012",
            clientAppId = "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6",
            subscriptionId = "87654321-4321-4321-4321-210987654321",
            resourceGroup = "rg-test",
            location = "eastus",
            appServicePlanName = "asp-test",
            webAppName = "webapp-test",
            agentIdentityDisplayName = "Test Agent",
            // agentIdentityScopes are now hardcoded
            deploymentProjectPath = "./test"
        };
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(staticConfig, new JsonSerializerOptions { WriteIndented = true }));

        // Act
        var config = await _service.LoadAsync(configPath, Path.Combine(_testDirectory, "nonexistent.json"));

        // Assert
        Assert.NotNull(config);
        Assert.Equal("12345678-1234-1234-1234-123456789012", config.TenantId);
        Assert.Equal("Test Agent", config.AgentIdentityDisplayName);
        // Dynamic properties should be null
        Assert.Null(config.AgentBlueprintId);
        Assert.Null(config.BotId);
    }

    [Fact]
    public async Task LoadAsync_MergesStaticAndDynamicConfig_WhenBothFilesExist()
    {
        // Arrange
        var configPath = Path.Combine(_testDirectory, "a365.config.json");
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");

        var staticConfig = new
        {
            tenantId = "12345678-1234-1234-1234-123456789012",
            clientAppId = "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6",
            subscriptionId = "87654321-4321-4321-4321-210987654321",
            resourceGroup = "rg-test",
            location = "eastus",
            appServicePlanName = "asp-test",
            webAppName = "webapp-test",
            agentIdentityDisplayName = "Test Agent",
            // agentIdentityScopes are now hardcoded
            deploymentProjectPath = "./test"
        };

        var dynamicState = new
        {
            managedIdentityPrincipalId = "11111111-2222-3333-4444-555555555555",
            agentBlueprintId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
            botId = "99999999-8888-7777-6666-555555555555",
            lastUpdated = "2025-10-14T12:00:00Z",
            cliVersion = "1.0.0"
        };

        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(staticConfig, new JsonSerializerOptions { WriteIndented = true }));
        await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(dynamicState, new JsonSerializerOptions { WriteIndented = true }));

        // Act
        var config = await _service.LoadAsync(configPath, statePath);

        // Assert - static properties
        Assert.Equal("12345678-1234-1234-1234-123456789012", config.TenantId);
        Assert.Equal("Test Agent", config.AgentIdentityDisplayName);

        // Assert - dynamic properties
        Assert.Equal("11111111-2222-3333-4444-555555555555", config.ManagedIdentityPrincipalId);
        Assert.Equal("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", config.AgentBlueprintId);
        Assert.Equal("99999999-8888-7777-6666-555555555555", config.BotId);
        Assert.Equal("1.0.0", config.CliVersion);
    }

    #endregion

    #region SaveStateAsync Tests

    [Fact]
    public async Task SaveStateAsync_SavesOnlyDynamicProperties()
    {
        // Arrange
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");
        var config = new Agent365Config
        {
            // Static properties (init)
            TenantId = "12345678-1234-1234-1234-123456789012",
            AgentIdentityDisplayName = "Test Agent",
            // AgentIdentityScopes are now hardcoded
            DeploymentProjectPath = "./test"
        };

        // Set dynamic properties
        config.AgentBlueprintId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        config.BotId = "99999999-8888-7777-6666-555555555555";
        config.ResourceConsents.Add(new ResourceConsent
        {
            ResourceName = "Microsoft Graph",
            ResourceAppId = AuthenticationConstants.MicrosoftGraphResourceAppId,
            ConsentGranted = true
        });

        // Act
        await _service.SaveStateAsync(config, statePath);

        // Assert
        Assert.True(File.Exists(statePath));
        var json = await File.ReadAllTextAsync(statePath);
        var savedData = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);

        Assert.NotNull(savedData);

        // Should have dynamic properties
        Assert.True(savedData.ContainsKey("agentBlueprintId"));
        Assert.True(savedData.ContainsKey("botId"));
        Assert.True(savedData.ContainsKey("resourceConsents"));
        Assert.True(savedData.ContainsKey("lastUpdated")); // Added by SaveStateAsync
        Assert.True(savedData.ContainsKey("cliVersion")); // Added by SaveStateAsync

        // Should NOT have static properties
        Assert.False(savedData.ContainsKey("tenantId"));
        Assert.False(savedData.ContainsKey("subscriptionId"));
        Assert.False(savedData.ContainsKey("resourceGroup"));
        Assert.False(savedData.ContainsKey("appServicePlanName"));
    }

    [Fact]
    public async Task SaveStateAsync_OverwritesExistingFile()
    {
        // Arrange
        var statePath = Path.Combine(_testDirectory, "state.json");
        var config1 = new Agent365Config { TenantId = "12345678-1234-1234-1234-123456789012" };
        config1.AgentBlueprintId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

        var config2 = new Agent365Config { TenantId = "12345678-1234-1234-1234-123456789012" };
        config2.AgentBlueprintId = "bbbbbbbb-aaaa-cccc-dddd-eeeeeeeeeeee";

        // Act
        await _service.SaveStateAsync(config1, statePath);
        var firstContent = await File.ReadAllTextAsync(statePath);
        Assert.Contains("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", firstContent);

        await _service.SaveStateAsync(config2, statePath);
        var secondContent = await File.ReadAllTextAsync(statePath);

        // Assert
        Assert.Contains("bbbbbbbb-aaaa-cccc-dddd-eeeeeeeeeeee", secondContent);
        Assert.DoesNotContain("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", secondContent);
    }

    [Fact]
    public async Task SaveStateAsync_SavesLocallyWhenStaticConfigExists()
    {
        // Arrange - Create a project directory with a static config
        var projectDir = Path.Combine(Path.GetTempPath(), $"agent365-project-{Guid.NewGuid()}");
        Directory.CreateDirectory(projectDir);
        
        try
        {
            var originalDir = Environment.CurrentDirectory;
            Environment.CurrentDirectory = projectDir;
            
            try
            {
                // Create a static config file in the project directory
                var staticConfigPath = Path.Combine(projectDir, ConfigConstants.DefaultConfigFileName);
                var staticConfig = new
                {
                    tenantId = "12345678-1234-1234-1234-123456789012",
                    subscriptionId = "87654321-4321-4321-4321-210987654321",
                    resourceGroup = "rg-test",
                    location = "eastus",
                    appServicePlanName = "asp-test",
                    webAppName = "webapp-test",
                    agentIdentityDisplayName = "Test Agent"
                };
                await File.WriteAllTextAsync(staticConfigPath, JsonSerializer.Serialize(staticConfig, new JsonSerializerOptions { WriteIndented = true }));

                // Create a config to save
                var config = new Agent365Config { TenantId = "12345678-1234-1234-1234-123456789012" };
                config.AgentBlueprintId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

                // Get global config path to verify it's NOT written there
                var globalDir = ConfigService.GetGlobalConfigDirectory();
                var globalStatePath = Path.Combine(globalDir, ConfigConstants.DefaultStateFileName);
                
                // Delete global state if it exists to ensure clean test
                if (File.Exists(globalStatePath))
                {
                    File.Delete(globalStatePath);
                }

                // Act - Save state (should go to local directory, NOT global)
                await _service.SaveStateAsync(config, ConfigConstants.DefaultStateFileName);

                // Assert - State should be saved locally
                var localStatePath = Path.Combine(projectDir, ConfigConstants.DefaultStateFileName);
                Assert.True(File.Exists(localStatePath), "Local state file should exist in project directory");
                
                var localContent = await File.ReadAllTextAsync(localStatePath);
                Assert.Contains("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", localContent);

                // Assert - State should NOT be saved to global directory
                Assert.False(File.Exists(globalStatePath), "Global state file should NOT exist when saving in a project directory");
            }
            finally
            {
                Environment.CurrentDirectory = originalDir;
            }
        }
        finally
        {
            if (Directory.Exists(projectDir))
            {
                Directory.Delete(projectDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SaveStateAsync_SavesLocallyEvenWhenNoStaticConfigExists()
    {
        // Global config directory fallback was removed — SaveStateAsync always writes
        // to the current directory regardless of whether a static config exists there.
        var tempDir = Path.Combine(Path.GetTempPath(), $"agent365-noproj-{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var originalDir = Environment.CurrentDirectory;
            Environment.CurrentDirectory = tempDir;

            try
            {
                var config = new Agent365Config { TenantId = "12345678-1234-1234-1234-123456789012" };
                config.AgentBlueprintId = "bbbbbbbb-cccc-dddd-eeee-ffffffffffff";

                // Act
                await _service.SaveStateAsync(config, ConfigConstants.DefaultStateFileName);

                // Assert — state is always saved to the current directory
                var localStatePath = Path.Combine(tempDir, ConfigConstants.DefaultStateFileName);
                Assert.True(File.Exists(localStatePath),
                    "State file should always be saved to the current directory");
                var content = await File.ReadAllTextAsync(localStatePath);
                Assert.Contains("bbbbbbbb-cccc-dddd-eeee-ffffffffffff", content);
            }
            finally
            {
                Environment.CurrentDirectory = originalDir;
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SaveStateAsync_NullStringProperty_IsOmittedFromJson()
    {
        // Arrange — agentBlueprintClientSecret is null (the state before the secret is created).
        // SaveStateAsync must NOT write "agentBlueprintClientSecret": null because:
        //   (a) DefaultIgnoreCondition.WhenWritingNull does not apply to dictionary values
        //       (dotnet/runtime#30690), so the filter must be applied in ExtractDynamicProperties, and
        //   (b) an explicit null in the file causes MergeDynamicProperties to overwrite any previously
        //       written secret with null on the next LoadAsync — the self-reinforcing null cycle.
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");
        var config = new Agent365Config { AgentBlueprintId = "aaa-111" };
        // AgentBlueprintClientSecret is intentionally left null

        // Act
        await _service.SaveStateAsync(config, statePath);

        // Assert — key must be absent, not present with a null value.
        // Note: parse the JSON object and check keys directly rather than doing a substring search,
        // because "agentBlueprintClientSecretProtected" also contains "agentBlueprintClientSecret"
        // as a prefix and would produce a false positive on a raw string check.
        var json = await File.ReadAllTextAsync(statePath);
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)?.AsObject();
        Assert.NotNull(node);
        Assert.False(node!.ContainsKey("agentBlueprintClientSecret"),
            "agentBlueprintClientSecret must be omitted when null to prevent the self-reinforcing null cycle on re-run");
        Assert.Contains("aaa-111", json); // sanity: non-null values still written
    }

    [Fact]
    public async Task SaveStateAsync_NonNullStringProperty_IsWrittenProtectedToJson()
    {
        // Arrange — after CreateBlueprintClientSecretAsync sets the secret, SaveStateAsync must
        // persist it in protected form so secrets are never written to disk in plaintext (issue #408).
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");
        var config = new Agent365Config
        {
            AgentBlueprintId = "aaa-111",
            AgentBlueprintClientSecret = "super-secret-value",
            AgentBlueprintClientSecretProtected = false
        };

        // Act
        await _service.SaveStateAsync(config, statePath);

        // Assert — secret must be present, protected on disk, and round-trip cleanly via UnprotectSecret.
        var json = await File.ReadAllTextAsync(statePath);
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)?.AsObject();
        node.Should().NotBeNull();
        var storedSecret = node!["agentBlueprintClientSecret"]?.GetValue<string>();
        storedSecret.Should().NotBeNullOrWhiteSpace(
            because: "SaveStateAsync must persist the blueprint client secret when non-null");
        storedSecret.Should().NotBe("super-secret-value",
            because: "SaveStateAsync must encrypt unprotected blueprint client secrets before writing to disk");
        node["agentBlueprintClientSecretProtected"]?.GetValue<bool>().Should().BeTrue(
            because: "protected secrets must set agentBlueprintClientSecretProtected to true");
        SecretProtectionHelper.UnprotectSecret(storedSecret!, isProtected: true, NullLogger.Instance)
            .Should().Be("super-secret-value",
                because: "the encrypted secret persisted by SaveStateAsync must decrypt back to the original plaintext");
    }

    [Fact]
    public async Task SaveStateAsync_AppliesOwnerOnlyPermissions_AndLoadAsyncWarnsOnPermissiveFile()
    {
        var configPath = Path.Combine(_testDirectory, "a365.config.json");
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");
        await File.WriteAllTextAsync(configPath, """
            {
              "tenantId": "12345678-1234-1234-1234-123456789012",
              "clientAppId": "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6",
              "agentIdentityDisplayName": "Test Agent"
            }
            """);

        var logger = Substitute.For<ILogger<ConfigService>>();
        var service = new ConfigService(logger);
        var config = new Agent365Config
        {
            TenantId = "12345678-1234-1234-1234-123456789012",
            ClientAppId = "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6",
            AgentIdentityDisplayName = "Test Agent",
            AgentBlueprintId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"
        };

        await service.SaveStateAsync(config, statePath);

        FileSecurityHelper.WarnIfOverlyPermissive(statePath, NullLogger.Instance).Should().BeFalse(
            because: "SaveStateAsync must write a365.generated.config.json with owner-only file permissions");

        // Now relax permissions on statePath and verify LoadAsync actually emits a warning.
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(statePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        }
        else
        {
            var fileInfo = new FileInfo(statePath);
            var security = fileInfo.GetAccessControl(System.Security.AccessControl.AccessControlSections.Access);
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
                System.Security.AccessControl.FileSystemRights.Read,
                System.Security.AccessControl.AccessControlType.Allow));
            fileInfo.SetAccessControl(security);
        }

        await service.LoadAsync(configPath, statePath);

        logger.Received().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("a365.generated.config.json", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task LoadAsync_WithMalformedToolingManifestAndBaseline_SucceedsWithAdvisoryResilience()
    {
        var configPath = Path.Combine(_testDirectory, "a365.config.json");
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");
        var manifestPath = Path.Combine(_testDirectory, "ToolingManifest.json");

        await File.WriteAllTextAsync(configPath, $$"""
            {
              "tenantId": "12345678-1234-1234-1234-123456789012",
              "clientAppId": "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6",
              "agentIdentityDisplayName": "Test Agent",
              "deploymentProjectPath": "{{_testDirectory.Replace("\\", "\\\\")}}"
            }
            """);
        await File.WriteAllTextAsync(manifestPath, """{"mcpServers":[{"mcpServerName":"mcp_MailTools","scope":"McpServers.Mail.All"}]}""");

        var logger = Substitute.For<ILogger<ConfigService>>();
        var service = new ConfigService(logger);
        var initial = await service.LoadAsync(configPath, statePath);
        var diff = await PermissionIntegrityHelper.EvaluateAsync(initial, configPath, manifestPath);
        initial.PermissionBaseline = diff.CurrentSnapshot;
        await service.SaveStateAsync(initial, statePath);

        // Corrupt ToolingManifest.json; LoadAsync must NOT throw so unrelated commands (publish, cleanup) still work.
        await File.WriteAllTextAsync(manifestPath, "{ invalid json !!!");

        var loaded = await service.LoadAsync(configPath, statePath);

        loaded.Should().NotBeNull(
            because: "advisory load-time baseline evaluation must never break unrelated CLI commands on a malformed ToolingManifest.json");
        loaded.TenantId.Should().Be("12345678-1234-1234-1234-123456789012");
    }

    [Fact]
    public async Task LoadAsync_WithLegacyPlaintextSecret_LogsWarningAndReEncryptsOnNextSave()
    {
        var configPath = Path.Combine(_testDirectory, "a365.config.json");
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");
        await File.WriteAllTextAsync(configPath, """
            {
              "tenantId": "12345678-1234-1234-1234-123456789012",
              "clientAppId": "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6",
              "agentIdentityDisplayName": "Test Agent"
            }
            """);
        await File.WriteAllTextAsync(statePath, """
            {
              "agentBlueprintId": "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
              "agentBlueprintClientSecret": "legacy-plaintext-secret",
              "agentBlueprintClientSecretProtected": false
            }
            """);

        var logger = Substitute.For<ILogger<ConfigService>>();
        var service = new ConfigService(logger);

        var loaded = await service.LoadAsync(configPath, statePath);

        loaded.AgentBlueprintClientSecret.Should().Be("legacy-plaintext-secret",
            because: "legacy plaintext configs must remain readable before migration");
        logger.Received().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("stored in plaintext", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());

        await service.SaveStateAsync(loaded, statePath);

        var savedJson = await File.ReadAllTextAsync(statePath);
        savedJson.Should().NotContain("legacy-plaintext-secret",
            because: "saving a migrated config must re-encrypt legacy plaintext secrets");
        loaded.AgentBlueprintClientSecretProtected.Should().BeTrue(
            because: "in-memory protection state must match the encrypted file written to disk");
        SecretProtectionHelper.UnprotectSecret(loaded.AgentBlueprintClientSecret!, true, NullLogger.Instance)
            .Should().Be("legacy-plaintext-secret",
                because: "the re-encrypted secret must decrypt to the original value");
    }

    [Fact]
    public async Task LoadAsync_WhenPermissionFilesModifiedAfterBaseline_LogsTamperWarning()
    {
        var configPath = Path.Combine(_testDirectory, "a365.config.json");
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");
        await File.WriteAllTextAsync(configPath, """
            {
              "tenantId": "12345678-1234-1234-1234-123456789012",
              "clientAppId": "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6",
              "agentIdentityDisplayName": "Test Agent",
              "customBlueprintPermissions": [
                {
                  "resourceAppId": "00000003-0000-0000-c000-000000000000",
                  "scopes": ["User.Read"]
                }
              ]
            }
            """);

        var logger = Substitute.For<ILogger<ConfigService>>();
        var service = new ConfigService(logger);
        var initial = await service.LoadAsync(configPath, statePath);
        var baselineDiff = await PermissionIntegrityHelper.EvaluateAsync(initial, configPath, null);
        initial.PermissionBaseline = baselineDiff.CurrentSnapshot;
        await service.SaveStateAsync(initial, statePath);

        // Simulate unauthorized scope expansion in a365.config.json
        await File.WriteAllTextAsync(configPath, """
            {
              "tenantId": "12345678-1234-1234-1234-123456789012",
              "clientAppId": "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6",
              "agentIdentityDisplayName": "Test Agent",
              "customBlueprintPermissions": [
                {
                  "resourceAppId": "00000003-0000-0000-c000-000000000000",
                  "scopes": ["User.Read", "Directory.ReadWrite.All"]
                }
              ]
            }
            """);

        await service.LoadAsync(configPath, statePath);

        logger.Received().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("Directory.ReadWrite.All", StringComparison.Ordinal)),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    #endregion

    #region InvalidateGeneratedConfigAsync Tests

    [Fact]
    public async Task InvalidateGeneratedConfigAsync_BackupContainsOriginal_AndStateFileIsEmpty()
    {
        // Arrange — pre-seed a generated state file that mimics a prior blueprint's output
        // so we can prove the backup captures the pre-reset state and the new file is empty.
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");
        var config = new Agent365Config { TenantId = "12345678-1234-1234-1234-123456789012" };
        config.AgentBlueprintId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        config.AgenticAppId = "37fc1c47-5eda-46ca-93b2-76baba49e605";
        config.AgentBlueprintClientSecret = "secret-from-prior-blueprint";
        config.BotId = "99999999-8888-7777-6666-555555555555";
        config.ResourceConsents.Add(new ResourceConsent
        {
            ResourceName = "Microsoft Graph",
            ResourceAppId = AuthenticationConstants.MicrosoftGraphResourceAppId,
            ConsentGranted = true
        });
        await _service.SaveStateAsync(config, statePath);

        // Act
        var backupPath = await _service.InvalidateGeneratedConfigAsync(config, "newblueprint", statePath);

        // Assert — backup file must exist and still hold the prior identifiers, because the
        // invariant the feature must guarantee is: no data loss when invalidating; the user
        // can always recover their prior generated config from disk.
        backupPath.Should().NotBeNull(because: "an existing file must be backed up before invalidation to prevent data loss");
        File.Exists(backupPath!).Should().BeTrue(because: "the backup file path returned by InvalidateGeneratedConfigAsync must exist on disk");
        var backupJson = await File.ReadAllTextAsync(backupPath!);
        backupJson.Should().Contain("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", because: "the backup must preserve the blueprint id from the file that existed before invalidation");
        backupJson.Should().Contain("37fc1c47-5eda-46ca-93b2-76baba49e605", because: "the backup must preserve the agentic app id from the file that existed before invalidation");
        backupJson.Should().NotContain("secret-from-prior-blueprint",
            because: "backups of a365.generated.config.json must keep the client secret encrypted rather than storing plaintext on disk");
        var backupNode = System.Text.Json.Nodes.JsonNode.Parse(backupJson)!.AsObject();
        var backupSecret = backupNode["agentBlueprintClientSecret"]?.GetValue<string>();
        backupSecret.Should().NotBeNullOrWhiteSpace(
            because: "the backup must preserve the encrypted blueprint client secret so the user can recover credentials if needed");
        SecretProtectionHelper.UnprotectSecret(backupSecret!, isProtected: true, NullLogger.Instance)
            .Should().Be("secret-from-prior-blueprint",
                because: "the preserved encrypted secret in the backup must decrypt back to the prior blueprint secret");
        FileSecurityHelper.WarnIfOverlyPermissive(backupPath!, NullLogger.Instance).Should().BeFalse(
            because: "backups of a365.generated.config.json must also have owner-only permissions");

        // Assert — the live state file must be empty of every dynamic identifier so downstream
        // steps (agent identity creation, registration) cannot reuse anything that belongs to
        // the now-orphaned root resource.
        var liveJson = await File.ReadAllTextAsync(statePath);
        var liveNode = System.Text.Json.Nodes.JsonNode.Parse(liveJson)!.AsObject();
        liveNode.ContainsKey("agentBlueprintId").Should().BeFalse(because: "the agent blueprint id from the prior root must not survive invalidation");
        liveNode.ContainsKey("agenticAppId").Should().BeFalse(because: "the agentic app id is owned by the prior blueprint and would be orphaned");
        liveNode.ContainsKey("agentBlueprintClientSecret").Should().BeFalse(because: "the prior blueprint's client secret cannot authenticate the new blueprint and would mislead retries");
        liveNode.ContainsKey("botId").Should().BeFalse(because: "bot state was provisioned against the prior blueprint and must be re-derived");
        // resourceConsents is a non-nullable collection on Agent365Config; invalidation resets it
        // to an empty list (not null) so downstream code can keep its non-null invariant. The
        // serialized form must therefore be an empty array, not absent.
        liveNode["resourceConsents"]!.AsArray().Count.Should().Be(0, because: "consents granted against the prior blueprint's SP are no longer valid and the array must be empty after invalidation");
        // Only the metadata fields that SaveStateAsync always emits should remain.
        liveNode.ContainsKey("lastUpdated").Should().BeTrue(because: "SaveStateAsync writes the lastUpdated timestamp on every write, including the empty post-invalidation state");
        liveNode.ContainsKey("cliVersion").Should().BeTrue(because: "SaveStateAsync writes cliVersion on every write so the empty state still records which CLI produced it");
    }

    [Fact]
    public async Task InvalidateGeneratedConfigAsync_ResetsInMemoryConfigDynamicProperties()
    {
        // Arrange
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");
        var config = new Agent365Config
        {
            // Static (init-only) properties — must NOT be reset because they come from a365.config.json,
            // which is the user-managed source of truth and is untouched by invalidation.
            TenantId = "12345678-1234-1234-1234-123456789012",
            AgentIdentityDisplayName = "Test Agent",
        };
        config.AgentBlueprintId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        config.AgenticAppId = "37fc1c47-5eda-46ca-93b2-76baba49e605";
        config.BotId = "99999999-8888-7777-6666-555555555555";
        config.AgentBlueprintClientSecret = "secret";
        config.ResourceConsents.Add(new ResourceConsent
        {
            ResourceName = "Microsoft Graph",
            ResourceAppId = AuthenticationConstants.MicrosoftGraphResourceAppId,
            ConsentGranted = true
        });

        // Act
        await _service.InvalidateGeneratedConfigAsync(config, "newblueprint", statePath);

        // Assert — every dynamic (get/set) property the prior blueprint populated must be cleared
        // on the in-memory instance, because callers continue to use the same instance after
        // invalidation and any leftover value would silently re-seed the new blueprint's state.
        config.AgentBlueprintId.Should().BeNull(because: "the prior blueprint id was the root of the invalidation and must not persist on the in-memory mirror");
        config.AgenticAppId.Should().BeNull(because: "the agent identity was owned by the prior blueprint and the in-memory mirror must reflect that it no longer exists");
        config.BotId.Should().BeNull(because: "bot state belongs to the prior blueprint and must not be reused for the new blueprint");
        config.AgentBlueprintClientSecret.Should().BeNull(because: "the prior client secret cannot authenticate the new blueprint and must not be retained in memory");
        config.ResourceConsents.Should().NotBeNull(because: "ResourceConsents is a non-nullable collection and must remain a valid empty instance to preserve invariants");
        config.ResourceConsents.Should().BeEmpty(because: "consents were granted against the prior blueprint's SP and do not apply to the new one");

        // Assert — static (init-only) properties must survive invalidation, because they are owned
        // by a365.config.json (the user-managed file), not the generated file we are resetting.
        config.TenantId.Should().Be("12345678-1234-1234-1234-123456789012", because: "TenantId is a static property sourced from a365.config.json and is not part of the generated-config invalidation contract");
        config.AgentIdentityDisplayName.Should().Be("Test Agent", because: "AgentIdentityDisplayName is a static property sourced from a365.config.json and is not part of the generated-config invalidation contract");
    }

    [Fact]
    public async Task InvalidateGeneratedConfigAsync_NoExistingFile_ReturnsNullBackupAndCreatesEmptyState()
    {
        // Arrange — no prior generated.config.json on disk.
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");
        File.Exists(statePath).Should().BeFalse(because: "this test exercises the first-run path where no generated config exists yet");
        var config = new Agent365Config { TenantId = "12345678-1234-1234-1234-123456789012" };
        config.AgentBlueprintId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

        // Act
        var backupPath = await _service.InvalidateGeneratedConfigAsync(config, "newblueprint", statePath);

        // Assert — no backup is created when there is nothing to back up; the in-memory reset still
        // runs and an empty state file is written so the on-disk and in-memory views stay consistent.
        backupPath.Should().BeNull(because: "no backup file should be created when there is no existing generated config to back up");
        File.Exists(statePath).Should().BeTrue(because: "InvalidateGeneratedConfigAsync must always leave a fresh empty state file so subsequent SaveStateAsync calls write into a known location");
        config.AgentBlueprintId.Should().BeNull(because: "the in-memory reset must run even when there was no prior file, to keep the in-memory and on-disk views consistent");
    }

    [Fact]
    public async Task InvalidateGeneratedConfigAsync_BackupFileNameIsCrossPlatformSafe()
    {
        // Arrange — pre-seed and use a reason that includes characters which are illegal in file
        // names on Windows (':') so we can prove the suffix is sanitized.
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");
        var config = new Agent365Config { TenantId = "12345678-1234-1234-1234-123456789012" };
        config.AgentBlueprintId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        await _service.SaveStateAsync(config, statePath);

        // Act
        var backupPath = await _service.InvalidateGeneratedConfigAsync(config, "new:blueprint/v2", statePath);

        // Assert — the backup file name must not contain characters that are invalid on any
        // supported platform (Windows is the strictest); we assert against the broad union.
        backupPath.Should().NotBeNull();
        var fileName = Path.GetFileName(backupPath!);
        var invalid = Path.GetInvalidFileNameChars();
        fileName.Should().NotContainAny(invalid.Select(c => c.ToString()), because: "the backup file name is derived from a free-form reason string and must be safe to create on Windows, macOS, and Linux");
        fileName.Should().StartWith("a365.generated.config.before-", because: "the backup file naming convention is the documented contract callers rely on to locate backups");
    }

    [Fact]
    public async Task SaveStateAsync_WhenSecretProtectionFails_PersistsNonSecretIdsWithoutPlaintextAndThrows()
    {
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");
        var config = new Agent365Config
        {
            TenantId = "12345678-1234-1234-1234-123456789012",
            AgentBlueprintId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
            AgenticAppId = "37fc1c47-5eda-46ca-93b2-76baba49e605",
            AgentBlueprintClientSecret = "never-write-plaintext-secret",
            AgentBlueprintClientSecretProtected = false
        };

        var failingBackend = new FailingSecretProtectionBackend();
        var logger = Substitute.For<ILogger<ConfigService>>();
        var service = new ConfigService(logger);

        using (SecretProtectionHelper.UseTestBackend(failingBackend))
        {
            var act = () => service.SaveStateAsync(config, statePath);
            await act.Should().ThrowAsync<InvalidOperationException>(
                because: "secret encryption failure must surface to callers rather than silently claiming the secret was saved");
        }

        File.Exists(statePath).Should().BeTrue(
            because: "newly created non-secret identifiers must still be persisted even when secret encryption fails");
        var savedJson = await File.ReadAllTextAsync(statePath);
        savedJson.Should().Contain("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
            because: "AgentBlueprintId must not be lost when secret encryption fails");
        savedJson.Should().Contain("37fc1c47-5eda-46ca-93b2-76baba49e605",
            because: "AgenticAppId must not be lost when secret encryption fails");
        savedJson.Should().NotContain("never-write-plaintext-secret",
            because: "plaintext secrets must never be written to disk when encryption fails");
        savedJson.Should().NotContain("agentBlueprintClientSecret",
            because: "the unprotected secret field must be omitted from the persisted state file");
    }

    [Fact]
    public async Task SaveStateAsync_WhenMigratingExistingPlaintextConfigAndProtectionFails_PreservesOriginalFileAndSavesPendingState()
    {
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");
        var pendingStatePath = statePath + ".pending-state.json";
        const string originalJson = """
        {
          "agentBlueprintId": "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
          "agentBlueprintClientSecret": "legacy-plaintext-secret",
          "agentBlueprintClientSecretProtected": false
        }
        """;
        await File.WriteAllTextAsync(statePath, originalJson);

        var config = new Agent365Config
        {
            TenantId = "12345678-1234-1234-1234-123456789012",
            AgentBlueprintId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
            AgenticAppId = "37fc1c47-5eda-46ca-93b2-76baba49e605",
            AgentBlueprintClientSecret = "legacy-plaintext-secret",
            AgentBlueprintClientSecretProtected = false
        };

        var failingBackend = new FailingSecretProtectionBackend();
        var service = new ConfigService(Substitute.For<ILogger<ConfigService>>());

        using (SecretProtectionHelper.UseTestBackend(failingBackend))
        {
            var act = () => service.SaveStateAsync(config, statePath);
            await act.Should().ThrowAsync<InvalidOperationException>(
                because: "migration encryption failure must still fail loudly");
        }

        (await File.ReadAllTextAsync(statePath)).Should().Be(originalJson,
            because: "failing migration must not destroy an existing file containing the only copy of a legacy secret");
        File.Exists(pendingStatePath).Should().BeTrue(
            because: "updated non-secret identifiers must still be retained in a restricted sibling recovery file");
        var pendingJson = await File.ReadAllTextAsync(pendingStatePath);
        pendingJson.Should().Contain("37fc1c47-5eda-46ca-93b2-76baba49e605",
            because: "new non-secret identifiers must be saved in the pending recovery file");
        pendingJson.Should().NotContain("legacy-plaintext-secret",
            because: "the pending recovery file must never write plaintext secrets");
    }

    [Fact]
    public async Task InvalidateGeneratedConfigAsync_SameTenant_PreservesPermissionBaselineAndDetectsExpansion()
    {
        var configPath = Path.Combine(_testDirectory, "a365.config.json");
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");
        await File.WriteAllTextAsync(configPath, """{"tenantId":"12345678-1234-1234-1234-123456789012"}""");

        var config = new Agent365Config
        {
            TenantId = "12345678-1234-1234-1234-123456789012",
            AgentBlueprintDisplayName = "Original Blueprint",
            AgentBlueprintId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
            AgentBlueprintClientSecret = "prior-secret",
            CustomBlueprintPermissions =
            [
                new CustomResourcePermission
                {
                    ResourceAppId = "00000003-0000-0000-c000-000000000000",
                    Scopes = ["User.Read"]
                }
            ]
        };

        var initialDiff = await PermissionIntegrityHelper.EvaluateAsync(
            config, configPath, null, scope: PermissionBaselineScope.Custom);
        config.PermissionBaseline = initialDiff.CurrentSnapshot;
        await _service.SaveStateAsync(config, statePath);

        // Simulate changing blueprint displayName in the same tenant (triggers InvalidateGeneratedConfigAsync).
        await _service.InvalidateGeneratedConfigAsync(config, "newblueprint", statePath);

        config.AgentBlueprintId.Should().BeNull(
            because: "stale blueprint identifiers must still be cleared on invalidation");
        config.PermissionBaseline.Should().NotBeNull(
            because: "same-tenant blueprint invalidation must preserve PermissionBaseline so displayName changes cannot bypass expansion detection");
        config.PermissionBaseline!.KnownCustomPermissions.Should().ContainKey("00000003-0000-0000-c000-000000000000");

        var reloadedBaseline = PermissionIntegrityHelper.TryLoadBaselineFromGeneratedConfig(statePath);
        reloadedBaseline.Should().NotBeNull(
            because: "the preserved PermissionBaseline must also remain persisted on disk after invalidation");

        // Adding a new scope after blueprint invalidation must still be caught as unexpected expansion (not first-run).
        var expanded = config.WithCustomBlueprintPermissions(
        [
            new CustomResourcePermission
            {
                ResourceAppId = "00000003-0000-0000-c000-000000000000",
                Scopes = ["User.Read", "Directory.ReadWrite.All"]
            }
        ]);
        expanded.PermissionBaseline = reloadedBaseline;

        var postResetDiff = await PermissionIntegrityHelper.EvaluateAsync(
            expanded, configPath, null, scope: PermissionBaselineScope.Custom);
        postResetDiff.IsFirstRun.Should().BeFalse(
            because: "changing blueprint displayName in the same tenant must not reset permission tracking to first-run");
        postResetDiff.HasUnexpectedPermissionExpansion.Should().BeTrue(
            because: "newly added scopes after blueprint displayName change must still trigger the expansion gate");
    }

    [Fact]
    public async Task InvalidateGeneratedConfigAsync_DifferentTenantOrExplicitReset_ClearsPermissionBaseline()
    {
        var statePath = Path.Combine(_testDirectory, "a365.generated.config.json");
        var config = new Agent365Config
        {
            TenantId = "22222222-2222-2222-2222-222222222222",
            PermissionBaseline = new PermissionIntegrityBaseline
            {
                TenantId = "11111111-1111-1111-1111-111111111111",
                KnownCustomPermissions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["00000003-0000-0000-c000-000000000000"] = ["User.Read"]
                }
            }
        };

        await _service.InvalidateGeneratedConfigAsync(config, "newblueprint", statePath);

        config.PermissionBaseline.Should().BeNull(
            because: "a PermissionBaseline from a different tenant must be cleared during invalidation");
    }

    private sealed class FailingSecretProtectionBackend : ISecretProtectionBackend
    {
        public SecretPlatform Platform => SecretPlatform.Windows;
        public byte[] ProtectDpapi(byte[] plaintextBytes) => throw new InvalidOperationException("Simulated DPAPI failure");
        public byte[] UnprotectDpapi(byte[] protectedBytes) => throw new InvalidOperationException("Simulated DPAPI failure");
        public KeyringReadResult ReadOsKeyringKey(string serviceName, string accountName, ILogger logger) => new(KeyringReadStatus.Error);
        public bool TryWriteOsKeyringKey(string serviceName, string accountName, string base64Key, ILogger logger) => false;
        public string GetFallbackKeyFilePath() => throw new InvalidOperationException("Simulated key store failure");
    }

    #endregion

    #region ValidateAsync Tests

    [Fact]
    public async Task ValidateAsync_ReturnsSuccess_ForValidConfig()
    {
        // Arrange
        var config = new Agent365Config
        {
            TenantId = "12345678-1234-1234-1234-123456789012",
            ClientAppId = "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6",
            AgentIdentityDisplayName = "Test Agent",
            // AgentIdentityScopes are now hardcoded
            DeploymentProjectPath = "./test"
        };

        // Act
        var result = await _service.ValidateAsync(config);

        // Assert
        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public async Task ValidateAsync_ReturnsErrors_ForMissingRequiredFields()
    {
        // Arrange
        var config = new Agent365Config
        {
            // Missing required fields
        };

        // Act
        var result = await _service.ValidateAsync(config);

        // Assert — error messages use camelCase field names (from Agent365Config.Validate())
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("tenantId"));
        Assert.Contains(result.Errors, e => e.Contains("clientAppId"));
        Assert.Contains(result.Errors, e => e.Contains("agentIdentityDisplayName"));
    }

    [Fact]
    public async Task ValidateAsync_ReturnsErrors_ForInvalidGuidFormat()
    {
        // Arrange
        var config = new Agent365Config
        {
            TenantId = "not-a-guid",
        };

        // Act
        var result = await _service.ValidateAsync(config);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("TenantId") && e.Contains("GUID"));
    }

    [Theory]
    [InlineData(nameof(Agent365Config.AgenticUserId))]
    [InlineData(nameof(Agent365Config.AgentBlueprintId))]
    public async Task ValidateAsync_RejectsNonGuidAgentIds_FromGeneratedConfig(string fieldName)
    {
        var config = new Agent365Config
        {
            TenantId = "12345678-1234-1234-1234-123456789012",
            ClientAppId = "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6",
            AgentIdentityDisplayName = "Test Agent",
            DeploymentProjectPath = "./test"
        };
        typeof(Agent365Config).GetProperty(fieldName)!.SetValue(config, "00000000-0000-0000-0000-000000000000 & other");

        var result = await _service.ValidateAsync(config);

        result.IsValid.Should().BeFalse(because: "agent IDs are interpolated into az command lines and must be GUIDs");
        result.Errors.Should().Contain(e => e.Contains(fieldName) && e.Contains("GUID"));
    }

    #endregion

    #region Helper Method Tests

    [Fact]
    public async Task ConfigExistsAsync_ReturnsTrue_WhenFileExists()
    {
        // Arrange
        var configPath = Path.Combine(_testDirectory, "existing.json");
        await File.WriteAllTextAsync(configPath, "{}");

        // Act
        var exists = await _service.ConfigExistsAsync(configPath);

        // Assert
        Assert.True(exists);
    }

    [Fact]
    public async Task CreateDefaultConfigAsync_CreatesConfigFile()
    {
    // Arrange
    var configPath = Path.Combine(_testDirectory, "default-config.json");
    // Ensure the file exists to match new logic
    File.WriteAllText(configPath, "{}");

    // Act
    await _service.CreateDefaultConfigAsync(configPath);

    // Assert
    Assert.True(File.Exists(configPath));
    var json = await File.ReadAllTextAsync(configPath);
    var config = JsonSerializer.Deserialize<Agent365Config>(json);
    Assert.NotNull(config);
    Assert.Equal(string.Empty, config.TenantId);
    Assert.Equal(string.Empty, config.AgentIdentityDisplayName);
    }

    [Fact]
    public async Task InitializeStateAsync_CreatesEmptyStateFile()
    {
        // Arrange
        var statePath = Path.Combine(_testDirectory, "init-state.json");

        // Act
        await _service.InitializeStateAsync(statePath);

        // Assert
        Assert.True(File.Exists(statePath));
        var json = await File.ReadAllTextAsync(statePath);
        var state = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
        Assert.NotNull(state);
        Assert.True(state.ContainsKey("lastUpdated"));
        Assert.True(state.ContainsKey("cliVersion"));
    }

    #endregion

    #region TryResolveClientAppIdAsync Tests

    private static GraphApiService CreateMockGraphApiService()
    {
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        // Full mock (Substitute.For, not ForPartsOf): any unconfigured virtual call returns the
        // default (null/false) rather than falling through to real Graph/MSAL calls.
        return Substitute.For<GraphApiService>(Substitute.For<ILogger<GraphApiService>>(), executor);
    }

    private async Task<string> WriteConfigAndChdirAsync(string? tenantId, string? clientAppId)
    {
        var configPath = Path.Combine(_testDirectory, ConfigConstants.DefaultConfigFileName);
        var json = clientAppId is null
            ? $$"""{"tenantId":"{{tenantId}}"}"""
            : $$"""{"tenantId":"{{tenantId}}","clientAppId":"{{clientAppId}}"}""";
        await File.WriteAllTextAsync(configPath, json);
        Environment.CurrentDirectory = _testDirectory;
        return configPath;
    }

    [Fact]
    public async Task TryResolveClientAppIdAsync_WhenConfiguredIsFirstPartyAndSpExists_ValidatesViaServicePrincipalsAndDoesNotPatch()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        var originalCwd = Environment.CurrentDirectory;
        var graph = CreateMockGraphApiService();
        try
        {
            var configPath = await WriteConfigAndChdirAsync(tenantId, AuthenticationConstants.WellKnownClientAppId);
            graph.LookupServicePrincipalByAppIdWithResponseAsync(
                    tenantId, AuthenticationConstants.WellKnownClientAppId, Arg.Any<CancellationToken>())
                .Returns(new GraphApiService.ServicePrincipalLookupResult
                {
                    IsSuccess = true,
                    ServicePrincipalId = "first-party-sp-object-id",
                    StatusCode = 200
                });

            await _service.TryResolveClientAppIdAsync(graph);

            var jsonAfter = await File.ReadAllTextAsync(configPath);
            jsonAfter.Should().Contain(AuthenticationConstants.WellKnownClientAppId,
                because: "the configured first-party clientAppId is already valid and must be left unchanged");

            await graph.DidNotReceive().ApplicationExistsByAppIdAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
            await graph.Received(1).LookupServicePrincipalByAppIdWithResponseAsync(
                tenantId, AuthenticationConstants.WellKnownClientAppId, Arg.Any<CancellationToken>());
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
        }
    }

    [Fact]
    public async Task TryResolveClientAppIdAsync_ConfiguresCloudEndpointsBeforeGraphLookup()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string graphBaseUrl = "https://graph.microsoft.us";
        const string authorityHost = "https://login.microsoftonline.us";
        var originalCwd = Environment.CurrentDirectory;
        var graph = CreateMockGraphApiService();
        try
        {
            var configPath = Path.Combine(_testDirectory, ConfigConstants.DefaultConfigFileName);
            await File.WriteAllTextAsync(
                configPath,
                $$"""{"tenantId":"{{tenantId}}","clientAppId":"{{AuthenticationConstants.WellKnownClientAppId}}","environment":"AzureUSGovernment","graphBaseUrl":"{{graphBaseUrl}}","authorityHost":"{{authorityHost}}"}""");
            Environment.CurrentDirectory = _testDirectory;

            graph.LookupServicePrincipalByAppIdWithResponseAsync(
                    tenantId, AuthenticationConstants.WellKnownClientAppId, Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    graph.GraphBaseUrl.Should().Be(graphBaseUrl,
                        because: "startup client-app resolution must query the configured sovereign Microsoft Graph endpoint");
                    graph.AuthorityHost.Should().Be(authorityHost,
                        because: "startup authentication must use the authority paired with the configured sovereign Graph endpoint");
                    return new GraphApiService.ServicePrincipalLookupResult
                    {
                        IsSuccess = true,
                        ServicePrincipalId = "first-party-sp-object-id",
                        StatusCode = 200
                    };
                });

            await _service.TryResolveClientAppIdAsync(graph);
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
        }
    }

    [Fact]
    public async Task TryResolveClientAppIdAsync_WhenConfiguredIsFirstPartyAndLookupFails_WarnsAndPreservesConfig()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        var originalCwd = Environment.CurrentDirectory;
        var graph = CreateMockGraphApiService();
        var logger = Substitute.For<ILogger<ConfigService>>();
        var service = new ConfigService(logger);
        try
        {
            var configPath = await WriteConfigAndChdirAsync(
                tenantId, AuthenticationConstants.WellKnownClientAppId);
            graph.LookupServicePrincipalByAppIdWithResponseAsync(
                    tenantId,
                    AuthenticationConstants.WellKnownClientAppId,
                    Arg.Any<CancellationToken>())
                .Returns(new GraphApiService.ServicePrincipalLookupResult
                {
                    IsSuccess = false,
                    StatusCode = 503,
                    FailureReason = "Microsoft Graph service-principal lookup failed: HTTP 503 Service Unavailable."
                });

            await service.TryResolveClientAppIdAsync(graph);

            var jsonAfter = await File.ReadAllTextAsync(configPath);
            jsonAfter.Should().Contain(
                AuthenticationConstants.WellKnownClientAppId,
                because: "an inconclusive lookup is not evidence that the configured first-party app should be replaced");
            logger.Received().Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(state =>
                    state.ToString()!.Contains("no configuration changes were made", StringComparison.Ordinal)),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>());
            await graph.DidNotReceive().FindApplicationByDisplayNameAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
        }
    }

    [Fact]
    public async Task TryResolveClientAppIdAsync_WhenNoConfiguredId_AndFirstPartyServicePrincipalExists_PatchesToWellKnownIdWithoutDisplayNameLookup()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        var originalCwd = Environment.CurrentDirectory;
        var graph = CreateMockGraphApiService();
        try
        {
            var configPath = await WriteConfigAndChdirAsync(tenantId, clientAppId: null);
            graph.LookupServicePrincipalByAppIdWithResponseAsync(
                    tenantId, AuthenticationConstants.WellKnownClientAppId, Arg.Any<CancellationToken>())
                .Returns(new GraphApiService.ServicePrincipalLookupResult
                {
                    IsSuccess = true,
                    ServicePrincipalId = "first-party-sp-object-id",
                    StatusCode = 200
                });

            await _service.TryResolveClientAppIdAsync(graph);

            var jsonAfter = await File.ReadAllTextAsync(configPath);
            jsonAfter.Should().Contain(AuthenticationConstants.WellKnownClientAppId,
                because: "with no configured clientAppId, the well-known first-party application must be written as the default");

            await graph.DidNotReceive().FindApplicationByDisplayNameAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
        }
    }

    [Fact]
    public async Task TryResolveClientAppIdAsync_WhenCustomIdConfiguredAndValid_ValidatesViaApplicationsEndpointNotServicePrincipals()
    {
        // Preserves existing custom-app behavior: a non-well-known configured clientAppId must
        // still be validated via the /applications endpoint, not /servicePrincipals.
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string customAppId = "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6";
        var originalCwd = Environment.CurrentDirectory;
        var graph = CreateMockGraphApiService();
        try
        {
            await WriteConfigAndChdirAsync(tenantId, customAppId);
            graph.LookupApplicationByAppIdWithResponseAsync(
                    tenantId, customAppId, Arg.Any<CancellationToken>())
                .Returns(new GraphApiService.ApplicationLookupResult
                {
                    IsSuccess = true,
                    ApplicationId = customAppId,
                    StatusCode = 200
                });

            await _service.TryResolveClientAppIdAsync(graph);

            await graph.Received(1).LookupApplicationByAppIdWithResponseAsync(
                tenantId, customAppId, Arg.Any<CancellationToken>());
            await graph.DidNotReceive().LookupServicePrincipalByAppIdWithResponseAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
        }
    }

    [Fact]
    public async Task TryResolveClientAppIdAsync_WhenConfiguredIsFirstPartyButSpGone_FallsBackToDisplayNameWithoutRecheckingFirstParty()
    {
        // The configured clientAppId already IS the well-known first-party ID, but its service
        // principal has since been removed from the tenant. Resolution must fall back to the
        // custom-app display-name lookup without redundantly re-querying the same first-party SP
        // a second time (the "prefer first-party" block is skipped once configuredId already
        // equals the well-known ID and its existence check already failed).
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string resolvedCustomId = "resolved-custom-app-id";
        var originalCwd = Environment.CurrentDirectory;
        var graph = CreateMockGraphApiService();
        try
        {
            var configPath = await WriteConfigAndChdirAsync(tenantId, AuthenticationConstants.WellKnownClientAppId);
            graph.LookupServicePrincipalByAppIdWithResponseAsync(
                    tenantId, AuthenticationConstants.WellKnownClientAppId, Arg.Any<CancellationToken>())
                .Returns(new GraphApiService.ServicePrincipalLookupResult
                {
                    IsSuccess = true,
                    StatusCode = 200
                });
            graph.FindApplicationByDisplayNameAsync(
                tenantId, AuthenticationConstants.WellKnownClientAppDisplayName, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(resolvedCustomId));

            await _service.TryResolveClientAppIdAsync(graph);

            var jsonAfter = await File.ReadAllTextAsync(configPath);
            jsonAfter.Should().Contain(resolvedCustomId,
                because: "when the configured first-party ID's service principal is gone, resolution must fall back to the custom-app display-name lookup");

            await graph.Received(1).LookupServicePrincipalByAppIdWithResponseAsync(
                tenantId, AuthenticationConstants.WellKnownClientAppId, Arg.Any<CancellationToken>());
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
        }
    }

    [Fact]
    public async Task TryResolveClientAppIdAsync_WhenCustomIdStale_AndFirstPartyAbsent_FallsBackToDisplayNameLookup()
    {
        // Preserves existing custom-app behavior when the first-party default is unavailable.
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string staleCustomId = "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6";
        const string resolvedCustomId = "resolved-custom-app-id";
        var originalCwd = Environment.CurrentDirectory;
        var graph = CreateMockGraphApiService();
        try
        {
            var configPath = await WriteConfigAndChdirAsync(tenantId, staleCustomId);
            graph.LookupApplicationByAppIdWithResponseAsync(
                    tenantId, staleCustomId, Arg.Any<CancellationToken>())
                .Returns(new GraphApiService.ApplicationLookupResult
                {
                    IsSuccess = true,
                    StatusCode = 200
                });
            graph.LookupServicePrincipalByAppIdWithResponseAsync(
                    tenantId, AuthenticationConstants.WellKnownClientAppId, Arg.Any<CancellationToken>())
                .Returns(new GraphApiService.ServicePrincipalLookupResult
                {
                    IsSuccess = true,
                    StatusCode = 200
                });
            graph.FindApplicationByDisplayNameAsync(
                tenantId, AuthenticationConstants.WellKnownClientAppDisplayName, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(resolvedCustomId));

            await _service.TryResolveClientAppIdAsync(graph);

            var jsonAfter = await File.ReadAllTextAsync(configPath);
            jsonAfter.Should().Contain(resolvedCustomId,
                because: "when the stale custom ID no longer exists and the first-party default is absent, the tenant-owned custom app found by display name must be used");
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
        }
    }

    [Fact]
    public async Task TryResolveClientAppIdAsync_WhenFirstPartyLookupFails_DoesNotReplaceConfigWithCustomApp()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string staleCustomId = "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6";
        var originalCwd = Environment.CurrentDirectory;
        var graph = CreateMockGraphApiService();
        try
        {
            var configPath = await WriteConfigAndChdirAsync(tenantId, staleCustomId);
            graph.LookupApplicationByAppIdWithResponseAsync(
                    tenantId, staleCustomId, Arg.Any<CancellationToken>())
                .Returns(new GraphApiService.ApplicationLookupResult
                {
                    IsSuccess = true,
                    StatusCode = 200
                });
            graph.LookupServicePrincipalByAppIdWithResponseAsync(
                    tenantId, AuthenticationConstants.WellKnownClientAppId,
                    Arg.Any<CancellationToken>())
                .Returns(new GraphApiService.ServicePrincipalLookupResult
                {
                    IsSuccess = false,
                    StatusCode = 429,
                    FailureReason = "Microsoft Graph service-principal lookup failed: HTTP 429 Too Many Requests."
                });

            await _service.TryResolveClientAppIdAsync(graph);

            var jsonAfter = await File.ReadAllTextAsync(configPath);
            jsonAfter.Should().Contain(staleCustomId,
                because: "an operational first-party lookup failure must not be treated as proof that a custom app should replace the configured identity");
            await graph.DidNotReceive().FindApplicationByDisplayNameAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
        }
    }

    [Fact]
    public async Task TryResolveClientAppIdAsync_WhenCustomAppLookupFails_PreservesConfiguredId()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string configuredCustomId = "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6";
        var originalCwd = Environment.CurrentDirectory;
        var graph = CreateMockGraphApiService();
        try
        {
            var configPath = await WriteConfigAndChdirAsync(tenantId, configuredCustomId);
            graph.LookupApplicationByAppIdWithResponseAsync(
                    tenantId, configuredCustomId, Arg.Any<CancellationToken>())
                .Returns(new GraphApiService.ApplicationLookupResult
                {
                    IsSuccess = false,
                    StatusCode = 503,
                    FailureReason = "Microsoft Graph application lookup failed: HTTP 503 Service Unavailable."
                });

            await _service.TryResolveClientAppIdAsync(graph);

            var jsonAfter = await File.ReadAllTextAsync(configPath);
            jsonAfter.Should().Contain(configuredCustomId,
                because: "a transient or authorization failure does not prove that the configured custom application is absent");
            await graph.DidNotReceive().LookupServicePrincipalByAppIdWithResponseAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
            await graph.DidNotReceive().FindApplicationByDisplayNameAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
        }
    }

    [Fact]
    public async Task TryResolveClientAppIdAsync_WhenFirstPartyLookupFails_WarnsInsteadOfSilentlySwallowing()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string staleCustomId = "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6";
        var originalCwd = Environment.CurrentDirectory;
        var graph = CreateMockGraphApiService();
        var logger = Substitute.For<ILogger<ConfigService>>();
        var service = new ConfigService(logger);
        try
        {
            await WriteConfigAndChdirAsync(tenantId, staleCustomId);
            graph.LookupApplicationByAppIdWithResponseAsync(
                    tenantId, staleCustomId, Arg.Any<CancellationToken>())
                .Returns(new GraphApiService.ApplicationLookupResult
                {
                    IsSuccess = true,
                    StatusCode = 200
                });
            graph.LookupServicePrincipalByAppIdWithResponseAsync(
                    tenantId, AuthenticationConstants.WellKnownClientAppId, Arg.Any<CancellationToken>())
                .Returns(new GraphApiService.ServicePrincipalLookupResult
                {
                    IsSuccess = false,
                    StatusCode = 429,
                    FailureReason = "Microsoft Graph service-principal lookup failed: HTTP 429 Too Many Requests."
                });

            await service.TryResolveClientAppIdAsync(graph);

            logger.Received().Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(state => state.ToString()!.Contains("Could not verify client app")),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>());
            logger.DidNotReceive().Log(
                LogLevel.Debug,
                Arg.Any<EventId>(),
                Arg.Is<object>(state => state.ToString()!.Contains("resolution skipped due to error")),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>());
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
        }
    }

    #endregion
}
