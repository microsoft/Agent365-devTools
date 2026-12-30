// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.CommandLine;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Commands;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Commands;

/// <summary>
/// Tests must run sequentially because the constructor redirects Console.In (global state)
/// to auto-answer interactive prompts without blocking.
///
/// LoadAsync stubs use the two-parameter form (configPath, statePath) throughout because
/// PublishCommand merges both the static config and the generated config at load time.
/// NSubstitute requires the stub to match the exact argument count at the call site.
/// </summary>
[CollectionDefinition("PublishCommandTests", DisableParallelization = true)]
public class PublishCommandTestCollection { }

[Collection("PublishCommandTests")]
public class PublishCommandTests : IDisposable
{
    private readonly ILogger<PublishCommand> _logger;
    private readonly IConfigService _configService;
    private readonly ManifestTemplateService _manifestTemplateService;
    private readonly TextReader _originalConsoleIn = Console.In;

    public PublishCommandTests()
    {
        _logger = Substitute.For<ILogger<PublishCommand>>();
        _configService = Substitute.For<IConfigService>();
        _manifestTemplateService = Substitute.ForPartsOf<ManifestTemplateService>(
            Substitute.For<ILogger<ManifestTemplateService>>());

        // Auto-answer interactive prompts: "n" = skip editor, "" = press Enter to continue.
        Console.SetIn(new StringReader("n\n\n"));
    }

    public void Dispose() => Console.SetIn(_originalConsoleIn);

    [Fact]
    public async Task PublishCommand_WithMissingBlueprintId_ShouldReturnExitCode1()
    {
        var config = new Agent365Config
        {
            AgentBlueprintId = null,
            TenantId = "test-tenant",
            AgentBlueprintDisplayName = "Test Agent"
        };
        _configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var root = new RootCommand();
        root.AddCommand(PublishCommand.CreateCommand(_logger, _configService, _manifestTemplateService));

        var exitCode = await root.InvokeAsync("publish");

        exitCode.Should().Be(1, "missing blueprintId should return exit code 1");
        _logger.Received().Log(
            LogLevel.Error,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("agentBlueprintId missing")),
            Arg.Any<Exception>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task PublishCommand_WithDryRun_ShouldReturnExitCode0()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var manifestDir = Path.Combine(tempDir, "manifest");
        Directory.CreateDirectory(manifestDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(manifestDir, "manifest.json"), "{\"id\":\"old-id\"}");
            await File.WriteAllTextAsync(Path.Combine(manifestDir, "agenticUserTemplateManifest.json"), "{\"id\":\"old-id\"}");

            _configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
            {
                AgentBlueprintId = "test-blueprint-id",
                AgentBlueprintDisplayName = "Test Agent",
                TenantId = "test-tenant",
                DeploymentProjectPath = tempDir
            });

            var root = new RootCommand();
            root.AddCommand(PublishCommand.CreateCommand(_logger, _configService, _manifestTemplateService));

            var exitCode = await root.InvokeAsync("publish --dry-run");

            exitCode.Should().Be(0, "dry-run should return exit code 0");
            _logger.Received().Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("DRY RUN")),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task PublishCommand_WithDryRunAndNoManifestDir_DoesNotCreateDirectoryOrFiles()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempDir);
        var manifestDir = Path.Combine(tempDir, "manifest");

        try
        {
            _configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
            {
                AgentBlueprintId = "test-blueprint-id",
                AgentBlueprintDisplayName = "Test Agent",
                TenantId = "test-tenant",
                DeploymentProjectPath = tempDir
            });

            var root = new RootCommand();
            root.AddCommand(PublishCommand.CreateCommand(_logger, _configService, _manifestTemplateService));

            var exitCode = await root.InvokeAsync("publish --dry-run");

            exitCode.Should().Be(0,
                because: "dry-run must preview manifest substitution without requiring a pre-existing manifest directory");
            Directory.Exists(manifestDir).Should().BeFalse(
                because: "publish --dry-run must not create directories, extract templates, or write checksums on disk");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task PublishCommand_WithDryRunAndResolver_ReusesReadOnlyConfigWithoutMutatingConfigFiles()
    {
        var originalCwd = Environment.CurrentDirectory;
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempDir);

        try
        {
            Environment.CurrentDirectory = tempDir;
            var configPath = Path.Combine(tempDir, "a365.config.json");
            const string originalConfigJson = """{"tenantId":"11111111-1111-1111-1111-111111111111"}""";
            await File.WriteAllTextAsync(configPath, originalConfigJson);

            var resolver = Substitute.For<IBootstrapConfigResolver>();
            _configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
            {
                AgentBlueprintId = "test-blueprint-id",
                AgentBlueprintDisplayName = "Test Agent",
                TenantId = "11111111-1111-1111-1111-111111111111",
                DeploymentProjectPath = tempDir
            });

            var root = new RootCommand();
            root.AddCommand(PublishCommand.CreateCommand(_logger, _configService, _manifestTemplateService, resolver: resolver));

            var exitCode = await root.InvokeAsync("publish --dry-run");

            exitCode.Should().Be(0,
                because: "publish --dry-run with a local config file must preview cleanly");
            await resolver.DidNotReceive().ResolveAsync(
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<FileInfo>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
            await resolver.DidNotReceive().BackupAndClearStaleConfigAsync(Arg.Any<string>(), Arg.Any<string>());
            (await File.ReadAllTextAsync(configPath)).Should().Be(originalConfigJson,
                because: "publish --dry-run must never mutate or back up a365.config.json");
            Program.ShouldRunStartupClientAppResolution(["publish", "--dry-run"]).Should().BeFalse(
                because: "startup client-app repair must be suppressed when --dry-run is supplied");
            Program.ShouldRunStartupClientAppResolution(["publish", "--dry-run=true"]).Should().BeFalse(
                because: "startup client-app repair must be suppressed when --dry-run=true is supplied");
            Program.ShouldRunStartupClientAppResolution(["publish", "--dry-run:true"]).Should().BeFalse(
                because: "System.CommandLine accepts ':' as an option delimiter so --dry-run:true must also suppress startup repairs");
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task PublishCommand_WithValidConfig_CreatesZipAndReturnsExitCode0()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var manifestDir = Path.Combine(tempDir, "manifest");
        Directory.CreateDirectory(manifestDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(manifestDir, "manifest.json"), "{\"id\":\"old-id\"}");
            await File.WriteAllTextAsync(Path.Combine(manifestDir, "agenticUserTemplateManifest.json"), "{\"agentIdentityBlueprintId\":\"old-id\"}");

            _configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
            {
                AgentBlueprintId = "test-blueprint-id",
                AgentBlueprintDisplayName = "Test Agent",
                TenantId = "test-tenant",
                DeploymentProjectPath = tempDir
            });

            var root = new RootCommand();
            root.AddCommand(PublishCommand.CreateCommand(_logger, _configService, _manifestTemplateService));

            var exitCode = await root.InvokeAsync("publish");

            exitCode.Should().Be(0, "successful publish should return exit code 0");
            var zipPath = Path.Combine(manifestDir, "manifest.zip");
            var checksumPath = Path.Combine(manifestDir, ArtifactIntegrityHelper.ChecksumFileName);
            File.Exists(zipPath).Should().BeTrue("manifest.zip should be created");
            File.Exists(checksumPath).Should().BeTrue(
                because: "publish must write companion SHA-256 checksums for manifest artifacts");
            FileSecurityHelper.WarnIfOverlyPermissive(zipPath).Should().BeFalse(
                because: "manifest.zip must have owner-only permissions");
            FileSecurityHelper.WarnIfOverlyPermissive(checksumPath).Should().BeFalse(
                because: "manifest.checksums.json must have owner-only permissions");
            _logger.Received().Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("Package SHA-256:", StringComparison.Ordinal)),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task PublishCommand_WithDisplayNameExceeding30Chars_LogsWarning()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var manifestDir = Path.Combine(tempDir, "manifest");
        Directory.CreateDirectory(manifestDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(manifestDir, "manifest.json"), "{\"id\":\"old-id\"}");
            await File.WriteAllTextAsync(Path.Combine(manifestDir, "agenticUserTemplateManifest.json"), "{\"agentIdentityBlueprintId\":\"old-id\"}");

            _configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
            {
                AgentBlueprintId = "test-blueprint-id",
                AgentBlueprintDisplayName = "This Display Name Is Way Too Long For Short",
                TenantId = "test-tenant",
                DeploymentProjectPath = tempDir
            });

            var root = new RootCommand();
            root.AddCommand(PublishCommand.CreateCommand(_logger, _configService, _manifestTemplateService));

            var exitCode = await root.InvokeAsync("publish");

            exitCode.Should().Be(0);
            _logger.Received().Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("EXCEEDS 30 chars")),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task PublishCommand_WithCustomizedManifestNames_PreservesNamesAndPackagesThem()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var manifestDir = Path.Combine(tempDir, "manifest");
        Directory.CreateDirectory(manifestDir);

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(manifestDir, "manifest.json"),
                """
                {
                  "id": "old-id",
                  "name": {
                    "short": "Custom Short Name",
                    "full": "Custom Full Name"
                  }
                }
                """);
            await File.WriteAllTextAsync(
                Path.Combine(manifestDir, "agenticUserTemplateManifest.json"),
                "{\"agentIdentityBlueprintId\":\"old-id\"}");

            _configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
            {
                AgentBlueprintId = "test-blueprint-id",
                AgentBlueprintDisplayName = "This Blueprint Display Name Is Longer Than Thirty Characters",
                TenantId = "test-tenant",
                DeploymentProjectPath = tempDir
            });

            var root = new RootCommand();
            root.AddCommand(PublishCommand.CreateCommand(_logger, _configService, _manifestTemplateService));

            var exitCode = await root.InvokeAsync("publish");

            exitCode.Should().Be(0, because: "a customized manifest should remain publishable on subsequent runs");
            var savedManifest = JsonNode.Parse(
                await File.ReadAllTextAsync(Path.Combine(manifestDir, "manifest.json")))!;
            savedManifest["name"]!["short"]!.GetValue<string>().Should().Be(
                "Custom Short Name",
                because: "publish must not overwrite a user-customized short name with an invalid blueprint display name");
            savedManifest["name"]!["full"]!.GetValue<string>().Should().Be(
                "Custom Full Name",
                because: "publish must preserve the user-facing full name customized in the manifest");

            using var archive = System.IO.Compression.ZipFile.OpenRead(Path.Combine(manifestDir, "manifest.zip"));
            var manifestEntry = archive.GetEntry("manifest.json");
            manifestEntry.Should().NotBeNull(because: "the published package must contain the customized manifest");
            using var reader = new StreamReader(manifestEntry!.Open());
            var packagedManifest = JsonNode.Parse(await reader.ReadToEndAsync())!;
            packagedManifest["name"]!["short"]!.GetValue<string>().Should().Be(
                "Custom Short Name",
                because: "the package must contain the preserved valid short name");

            _logger.DidNotReceive().Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("EXCEEDS 30 chars")),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Theory]
    [InlineData("""123""", """123""")]
    [InlineData("""{"number": 1}""", """{"number":1}""")]
    [InlineData("""["short"]""", """["short"]""")]
    [InlineData("""true""", """true""")]
    [InlineData("""null""", """null""")]
    public async Task PublishCommand_WithNonStringShortName_DoesNotThrowAndTreatsItAsUnset(
        string invalidShortNameJson,
        string expectedSerializedShortName)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var manifestDir = Path.Combine(tempDir, "manifest");
        Directory.CreateDirectory(manifestDir);

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(manifestDir, "manifest.json"),
                $$"""
                {
                  "id": "old-id",
                  "name": {
                    "short": {{invalidShortNameJson}},
                    "full": "Custom Full Name"
                  }
                }
                """);
            await File.WriteAllTextAsync(
                Path.Combine(manifestDir, "agenticUserTemplateManifest.json"),
                "{\"agentIdentityBlueprintId\":\"old-id\"}");

            _configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
            {
                AgentBlueprintId = "test-blueprint-id",
                AgentBlueprintDisplayName = null,
                TenantId = "test-tenant",
                DeploymentProjectPath = tempDir
            });

            var root = new RootCommand();
            root.AddCommand(PublishCommand.CreateCommand(_logger, _configService, _manifestTemplateService));

            var exitCode = await root.InvokeAsync("publish");

            exitCode.Should().Be(0,
                because: "manifest validation should treat non-string name.short values as unset metadata, not crash packaging");
            var savedManifest = JsonNode.Parse(
                await File.ReadAllTextAsync(Path.Combine(manifestDir, "manifest.json")))!;
            var nameObject = savedManifest["name"]!.AsObject();
            nameObject.TryGetPropertyValue("short", out var savedShortNameNode).Should().BeTrue(
                because: "publish should not drop name.short even when its pre-existing value is invalid metadata");
            (savedShortNameNode is null ? "null" : savedShortNameNode.ToJsonString()).Should().Be(
                expectedSerializedShortName,
                because: "publish preserves pre-existing customized manifest content unless it has a string default/template value to replace");
            savedManifest["name"]!["full"]!.GetValue<string>().Should().Be(
                "Custom Full Name",
                because: "an invalid short-name node must not overwrite the user's valid full-name customization");

            _logger.Received().Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("name.short           - not set", StringComparison.Ordinal)),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>());
            _logger.DidNotReceive().Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("Publish command failed", StringComparison.Ordinal)),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task PublishCommand_WithMissingShortName_DoesNotThrowAndWarnsItIsUnset()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var manifestDir = Path.Combine(tempDir, "manifest");
        Directory.CreateDirectory(manifestDir);

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(manifestDir, "manifest.json"),
                """
                {
                  "id": "old-id",
                  "name": {
                    "full": "Custom Full Name"
                  }
                }
                """);
            await File.WriteAllTextAsync(
                Path.Combine(manifestDir, "agenticUserTemplateManifest.json"),
                "{\"agentIdentityBlueprintId\":\"old-id\"}");

            _configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
            {
                AgentBlueprintId = "test-blueprint-id",
                AgentBlueprintDisplayName = null,
                TenantId = "test-tenant",
                DeploymentProjectPath = tempDir
            });

            var root = new RootCommand();
            root.AddCommand(PublishCommand.CreateCommand(_logger, _configService, _manifestTemplateService));

            var exitCode = await root.InvokeAsync("publish");

            exitCode.Should().Be(0,
                because: "missing optional name.short metadata should be surfaced as a packaging warning, not a fatal exception");
            _logger.Received().Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("name.short           - not set", StringComparison.Ordinal)),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task PublishCommand_WithException_ShouldReturnExitCode1()
    {
        _configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns<Agent365Config>(_ => throw new InvalidOperationException("Test exception"));

        var root = new RootCommand();
        root.AddCommand(PublishCommand.CreateCommand(_logger, _configService, _manifestTemplateService));

        var exitCode = await root.InvokeAsync("publish");

        exitCode.Should().Be(1, "exceptions should return exit code 1");
        _logger.Received().Log(
            LogLevel.Error,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("Publish command failed")),
            Arg.Is<Exception>(ex => ex.Message == "Test exception"),
            Arg.Any<Func<object, Exception?, string>>());
    }

    // Regression: resolver must be called with isCleanupMode=true so AgentBlueprintId is loaded from the generated config.
    [Fact]
    public async Task PublishCommand_WithAgentName_CallsResolverWithCleanupModeTrue()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var manifestDir = Path.Combine(tempDir, "manifest");
        Directory.CreateDirectory(manifestDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(manifestDir, "manifest.json"), "{\"id\":\"old-id\"}");
            await File.WriteAllTextAsync(Path.Combine(manifestDir, "agenticUserTemplateManifest.json"), "{\"id\":\"old-id\"}");

            var resolver = Substitute.For<IBootstrapConfigResolver>();
            resolver
                .ResolveAsync(
                    Arg.Any<string?>(),
                    Arg.Any<string?>(),
                    Arg.Any<FileInfo>(),
                    isCleanupMode: true,
                    Arg.Any<CancellationToken>())
                .Returns(new Agent365Config
                {
                    AgentBlueprintId = "blueprint-from-generated-config",
                    AgentBlueprintDisplayName = "Test Agent",
                    TenantId = "test-tenant",
                    DeploymentProjectPath = tempDir
                });

            var root = new RootCommand();
            root.AddCommand(PublishCommand.CreateCommand(_logger, _configService, _manifestTemplateService, resolver: resolver));

            await root.InvokeAsync("publish --agent-name TestAgent");

            await resolver.Received(1).ResolveAsync(
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<FileInfo>(),
                isCleanupMode: true,
                Arg.Any<CancellationToken>());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Theory]
    [InlineData("manifest.json")]
    [InlineData("agenticUserTemplateManifest.json")]
    public async Task ValidateAndRefreshPostEditManifestAsync_WhenRequiredManifestDeleted_ReturnsFalseWithoutRefreshingChecksums(
        string deletedFileName)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var manifestDir = Path.Combine(tempDir, "manifest");
        Directory.CreateDirectory(manifestDir);

        try
        {
            const string blueprintId = "11111111-2222-3333-4444-555555555555";
            _manifestTemplateService.ExtractTemplates(manifestDir).Should().BeTrue();
            (await _manifestTemplateService.UpdateManifestIdentifiersAsync(manifestDir, blueprintId)).Should().BeTrue();

            var checksumPath = Path.Combine(manifestDir, ArtifactIntegrityHelper.ChecksumFileName);
            var originalChecksumJson = await File.ReadAllTextAsync(checksumPath);

            // Simulate user deleting a required JSON manifest during the interactive edit pause.
            File.Delete(Path.Combine(manifestDir, deletedFileName));

            var ok = await PublishCommand.ValidateAndRefreshPostEditManifestAsync(
                manifestDir,
                Path.Combine(manifestDir, "manifest.json"),
                Path.Combine(manifestDir, "agenticUserTemplateManifest.json"),
                blueprintId,
                _logger);

            ok.Should().BeFalse(
                because: $"deleting required file '{deletedFileName}' during interactive editing must abort packaging");
            (await File.ReadAllTextAsync(checksumPath)).Should().Be(originalChecksumJson,
                because: "checksums must not be refreshed when post-edit validation fails");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ValidateAndRefreshPostEditManifestAsync_WhenValidEditMade_RefreshesChecksumsAndWhenInvalidJson_Fails()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var manifestDir = Path.Combine(tempDir, "manifest");
        Directory.CreateDirectory(manifestDir);

        try
        {
            const string blueprintId = "11111111-2222-3333-4444-555555555555";
            _manifestTemplateService.ExtractTemplates(manifestDir).Should().BeTrue();
            (await _manifestTemplateService.UpdateManifestIdentifiersAsync(manifestDir, blueprintId)).Should().BeTrue();

            var manifestPath = Path.Combine(manifestDir, "manifest.json");
            var templatePath = Path.Combine(manifestDir, "agenticUserTemplateManifest.json");

            // Legitimate edit (incrementing version while keeping blueprint ID intact) must succeed and re-baseline.
            var bumped = (await File.ReadAllTextAsync(manifestPath)).Replace("\"1.1.4\"", "\"1.1.5\"");
            await File.WriteAllTextAsync(manifestPath, bumped);

            var validResult = await PublishCommand.ValidateAndRefreshPostEditManifestAsync(
                manifestDir, manifestPath, templatePath, blueprintId, _logger);
            validResult.Should().BeTrue(
                because: "valid interactive manifest edits that preserve blueprint binding must refresh checksums");

            // Corrupting JSON during edit must fail closed.
            await File.WriteAllTextAsync(manifestPath, "{ invalid json");
            var invalidJsonResult = await PublishCommand.ValidateAndRefreshPostEditManifestAsync(
                manifestDir, manifestPath, templatePath, blueprintId, _logger);
            invalidJsonResult.Should().BeFalse(
                because: "corrupted JSON produced during interactive editing must abort packaging");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task PublishCommand_WhenExistingChecksumsMismatch_InteractiveConfirmationControlsRebaseline()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var manifestDir = Path.Combine(tempDir, "manifest");
        Directory.CreateDirectory(manifestDir);

        try
        {
            const string blueprintId = "11111111-2222-3333-4444-555555555555";
            _manifestTemplateService.ExtractTemplates(manifestDir).Should().BeTrue();
            (await _manifestTemplateService.UpdateManifestIdentifiersAsync(manifestDir, blueprintId)).Should().BeTrue();

            // Tamper with manifest.json after checksums were written.
            var manifestPath = Path.Combine(manifestDir, "manifest.json");
            await File.WriteAllTextAsync(
                manifestPath,
                (await File.ReadAllTextAsync(manifestPath)).Replace("Your Agent Name", "Edited Agent"));

            _configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
            {
                AgentBlueprintId = blueprintId,
                AgentBlueprintDisplayName = "Edited Agent",
                TenantId = "test-tenant",
                DeploymentProjectPath = tempDir
            });

            // Interactive decline -> exit code 1, no manifest.zip created.
            var decliningConfirmation = Substitute.For<IConfirmationProvider>();
            decliningConfirmation.ConfirmAsync(Arg.Any<string>()).Returns(false);
            var declineRoot = new RootCommand();
            declineRoot.AddCommand(PublishCommand.CreateCommand(
                _logger, _configService, _manifestTemplateService, confirmationProvider: decliningConfirmation));

            var declineExit = await declineRoot.InvokeAsync(["publish"]);
            declineExit.Should().Be(1,
                because: "declining confirmation when manifest checksums mismatch must abort publish with exit code 1");
            File.Exists(Path.Combine(manifestDir, "manifest.zip")).Should().BeFalse(
                because: "aborted publish must not produce a manifest.zip package");

            // Interactive approve -> exit code 0, checksums re-baselined and manifest.zip created.
            var approvingConfirmation = Substitute.For<IConfirmationProvider>();
            approvingConfirmation.ConfirmAsync(Arg.Any<string>()).Returns(true);
            var approveRoot = new RootCommand();
            approveRoot.AddCommand(PublishCommand.CreateCommand(
                _logger, _configService, _manifestTemplateService, confirmationProvider: approvingConfirmation));

            var approveExit = await approveRoot.InvokeAsync(["publish"]);
            approveExit.Should().Be(0,
                because: "confirming manifest changes interactively must re-baseline checksums and complete publish");
            File.Exists(Path.Combine(manifestDir, "manifest.zip")).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task PublishCommand_WhenExistingChecksumsMismatch_NonInteractiveFailsClosedUnlessFlagPassed()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var manifestDir = Path.Combine(tempDir, "manifest");
        Directory.CreateDirectory(manifestDir);

        try
        {
            const string blueprintId = "11111111-2222-3333-4444-555555555555";
            _manifestTemplateService.ExtractTemplates(manifestDir).Should().BeTrue();
            (await _manifestTemplateService.UpdateManifestIdentifiersAsync(manifestDir, blueprintId)).Should().BeTrue();

            var manifestPath = Path.Combine(manifestDir, "manifest.json");
            await File.WriteAllTextAsync(
                manifestPath,
                (await File.ReadAllTextAsync(manifestPath)).Replace("Your Agent Name", "Edited In CI"));

            _configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
            {
                AgentBlueprintId = blueprintId,
                AgentBlueprintDisplayName = "Edited In CI",
                TenantId = "test-tenant",
                DeploymentProjectPath = tempDir
            });

            // Default ConsoleConfirmationProvider with redirected Console.In (non-interactive) must fail closed.
            var root = new RootCommand();
            root.AddCommand(PublishCommand.CreateCommand(_logger, _configService, _manifestTemplateService));

            var blockedExit = await root.InvokeAsync(["publish"]);
            blockedExit.Should().Be(1,
                because: "non-interactive publish with mismatched manifest checksums must fail closed unless --approve-manifest-changes is supplied");
            File.Exists(Path.Combine(manifestDir, "manifest.zip")).Should().BeFalse();

            // Passing --approve-manifest-changes explicitly approves re-baselining in non-interactive mode.
            var approvedExit = await root.InvokeAsync(["publish", "--approve-manifest-changes"]);
            approvedExit.Should().Be(0,
                because: "--approve-manifest-changes must allow non-interactive re-baselining of modified manifest files");
            File.Exists(Path.Combine(manifestDir, "manifest.zip")).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task PublishCommand_WithPreExistingManifestDir_PreservesDirectoryPermissionsWhileRestrictingCliArtifacts()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var manifestDir = Path.Combine(tempDir, "manifest");
        Directory.CreateDirectory(manifestDir);

        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    manifestDir,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            else
            {
                var dirInfo = new DirectoryInfo(manifestDir);
                var security = dirInfo.GetAccessControl(System.Security.AccessControl.AccessControlSections.Access);
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
                    System.Security.AccessControl.FileSystemRights.ReadAndExecute,
                    System.Security.AccessControl.AccessControlType.Allow));
                dirInfo.SetAccessControl(security);
            }

            await File.WriteAllTextAsync(Path.Combine(manifestDir, "manifest.json"), "{\"id\":\"old-id\"}");
            await File.WriteAllTextAsync(Path.Combine(manifestDir, "agenticUserTemplateManifest.json"), "{\"agentIdentityBlueprintId\":\"old-id\"}");

            _configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
            {
                AgentBlueprintId = "test-blueprint-id",
                AgentBlueprintDisplayName = "Test Agent",
                TenantId = "test-tenant",
                DeploymentProjectPath = tempDir
            });

            var root = new RootCommand();
            root.AddCommand(PublishCommand.CreateCommand(_logger, _configService, _manifestTemplateService));

            var exitCode = await root.InvokeAsync(["publish"]);
            exitCode.Should().Be(0);

            // Pre-existing workspace directory ACL/mode must NOT be stripped to owner-only.
            if (!OperatingSystem.IsWindows())
            {
                File.GetUnixFileMode(manifestDir).Should().NotBe(FileSecurityHelper.OwnerOnlyDirectoryMode,
                    because: "publish must not overwrite permissions on a pre-existing workspace manifest directory");
            }
            else
            {
                var dirSecurity = new DirectoryInfo(manifestDir).GetAccessControl(System.Security.AccessControl.AccessControlSections.Access);
                var usersSid = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null);
                var rules = dirSecurity.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(System.Security.Principal.SecurityIdentifier));
                var hasUsersRule = false;
                foreach (System.Security.AccessControl.AuthorizationRule rule in rules)
                {
                    if (rule is System.Security.AccessControl.FileSystemAccessRule fsRule &&
                        fsRule.AccessControlType == System.Security.AccessControl.AccessControlType.Allow &&
                        usersSid.Equals(fsRule.IdentityReference))
                    {
                        hasUsersRule = true;
                        break;
                    }
                }
                hasUsersRule.Should().BeTrue(
                    because: "publish must not strip existing ACL entries from a pre-existing workspace manifest directory");
            }

            // CLI-created artifacts inside the directory must still have owner-only permissions.
            FileSecurityHelper.WarnIfOverlyPermissive(Path.Combine(manifestDir, ArtifactIntegrityHelper.ChecksumFileName)).Should().BeFalse(
                because: "manifest.checksums.json created by the CLI must still use owner-only permissions");
            FileSecurityHelper.WarnIfOverlyPermissive(Path.Combine(manifestDir, "manifest.zip")).Should().BeFalse(
                because: "manifest.zip created by the CLI must still use owner-only permissions");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task PublishCommand_WhenIconMutatedDuringConfirmation_RejectsInterveningEditAndAbortsPackaging()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var manifestDir = Path.Combine(tempDir, "manifest");
        Directory.CreateDirectory(manifestDir);
        const string blueprintId = "11111111-2222-3333-4444-555555555555";

        try
        {
            _manifestTemplateService.ExtractTemplates(manifestDir).Should().BeTrue();
            (await _manifestTemplateService.UpdateManifestIdentifiersAsync(manifestDir, blueprintId, "Original Agent")).Should().BeTrue();

            // Simulate an intentional edit to manifest.json that will require confirmation.
            var manifestPath = Path.Combine(manifestDir, "manifest.json");
            var edited = (await File.ReadAllTextAsync(manifestPath)).Replace("Original Agent", "Approved Edit");
            await File.WriteAllTextAsync(manifestPath, edited);

            var colorIconPath = Path.Combine(manifestDir, "color.png");
            var originalIconHash = ArtifactIntegrityHelper.ComputeFileSha256(colorIconPath);

            // While confirmation is open, an intervening process tampers with color.png on disk.
            var confirmationProvider = Substitute.For<IConfirmationProvider>();
            confirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(async _ =>
            {
                await File.WriteAllBytesAsync(colorIconPath, [0x89, 0x50, 0x4E, 0x47, 0xFF, 0x00, 0xDE, 0xAD]);
                return true;
            });

            _configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config
            {
                AgentBlueprintId = blueprintId,
                AgentBlueprintDisplayName = "Approved Edit",
                TenantId = "12345678-1234-1234-1234-123456789012",
                DeploymentProjectPath = tempDir
            });

            var root = new RootCommand();
            root.AddCommand(PublishCommand.CreateCommand(
                _logger, _configService, _manifestTemplateService, confirmationProvider: confirmationProvider));

            var exitCode = await root.InvokeAsync(["publish"]);

            exitCode.Should().Be(1,
                because: "checksum refresh must hash the verified/approved snapshot so an intervening icon edit fails packaging");
            File.Exists(Path.Combine(manifestDir, "manifest.zip")).Should().BeFalse(
                because: "packaging must abort rather than silently including an unapproved intervening edit");
            var checksumJson = await File.ReadAllTextAsync(Path.Combine(manifestDir, ArtifactIntegrityHelper.ChecksumFileName));
            checksumJson.Should().Contain(originalIconHash,
                because: "manifest.checksums.json must preserve the approved snapshot hash for unchanged assets");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task PublishCommand_WithDryRunAndAgentName_DoesNotInvokeBootstrapResolver()
    {
        var resolver = Substitute.For<IBootstrapConfigResolver>();
        var root = new RootCommand();
        root.AddCommand(PublishCommand.CreateCommand(_logger, _configService, _manifestTemplateService, resolver));

        var exitCode = await root.InvokeAsync(["publish", "--dry-run", "--agent-name", "NamedAgent"]);

        exitCode.Should().Be(0,
            because: "publish --dry-run --agent-name must fall back to the read-only generic preview cleanly");
        await resolver.DidNotReceive().ResolveAsync(
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<FileInfo>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }
}
