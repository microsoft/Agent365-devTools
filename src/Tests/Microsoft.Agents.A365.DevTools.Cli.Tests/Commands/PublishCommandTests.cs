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
}
