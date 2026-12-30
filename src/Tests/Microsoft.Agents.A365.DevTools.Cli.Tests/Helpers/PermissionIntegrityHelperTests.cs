// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.CommandLine;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Commands.DevelopSubcommands;
using Microsoft.Agents.A365.DevTools.Cli.Commands.SetupSubcommands;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Helpers;

public sealed class PermissionIntegrityHelperTests : IDisposable
{
    private readonly string _tempDir;

    public PermissionIntegrityHelperTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"a365-perm-integrity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("User.Read.All", true)]
    [InlineData("McpServers.Mail.All", true)]
    [InlineData("Tools.ListInvoke.All", true)]
    [InlineData(".default", true)]
    [InlineData("items:read-write", true)]
    [InlineData("access_as_user", true)]
    [InlineData("_leading_underscore", true)]
    [InlineData("_internal.read", true)]
    [InlineData("Files.Read/Write", true)]
    [InlineData("Orders(Read)", true)]
    [InlineData("Read(All)", true)]
    [InlineData("reports!read", true)]
    [InlineData("/orders.read", true)]
    [InlineData("Orders.Read+Write", true)]
    [InlineData("api/v1+read=true@tenant~beta", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("User.Read\nEvil.Scope", false)]
    [InlineData("User.Read\r\nEvil", false)]
    [InlineData("User.Read\0Evil", false)]
    [InlineData("User.Read\"Injected", false)]
    [InlineData("User.Read\\Injected", false)]
    [InlineData("User.Read;rm -rf /", false)]
    [InlineData("User.Read' or '1'='1", false)]
    [InlineData("User Read", false)]
    [InlineData("../User.Read", false)]
    public void IsValidScopeOrRole_EnforcesStrictFormatValidation(string scope, bool expected)
    {
        PermissionIntegrityHelper.IsValidScopeOrRole(scope).Should().Be(expected,
            because: "OAuth2 scopes and app roles must reject empty, control, whitespace, and injection characters");
    }

    [Fact]
    public void IsValidScopeOrRole_RejectsOverlyLongValues()
    {
        var tooLong = new string('a', 121);
        PermissionIntegrityHelper.IsValidScopeOrRole(tooLong).Should().BeFalse(
            because: "Entra ID restricts scope and app role values to 120 characters");
    }

    [Fact]
    public void CustomResourcePermissionValidate_RejectsMalformedAndControlCharacterScopes()
    {
        var perm = new CustomResourcePermission
        {
            ResourceAppId = "00000003-0000-0000-c000-000000000000",
            Scopes = new List<string> { "User.Read", "Mail.Read\"Injected" }
        };

        var (isValid, errors) = perm.Validate();

        isValid.Should().BeFalse(
            because: "malformed scopes in a365.config.json must fail validation");
        errors.Should().Contain(e => e.Contains("invalid format", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ValidateToolingManifestJson_RejectsMalformedScopesAndAudiences()
    {
        const string badManifest = """
            {
              "mcpServers": [
                {
                  "mcpServerName": "mcp_MailTools",
                  "scope": "McpServers.Mail.All\\Evil.Scope",
                  "audience": "not a valid audience!",
                  "url": "javascript:alert(1)"
                }
              ]
            }
            """;

        var errors = PermissionIntegrityHelper.ValidateToolingManifestJson(badManifest);

        errors.Should().Contain(e => e.Contains("invalid scope value", StringComparison.OrdinalIgnoreCase),
            because: "ToolingManifest.json scope entries must pass strict format validation");
        errors.Should().Contain(e => e.Contains("audience has an invalid format", StringComparison.OrdinalIgnoreCase),
            because: "ToolingManifest.json audience entries must be GUIDs, 'default', or api:///https:// URIs");
        errors.Should().Contain(e => e.Contains("HTTP or HTTPS", StringComparison.OrdinalIgnoreCase),
            because: "ToolingManifest.json server URLs with explicit schemes must use http or https");

        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(manifestPath, badManifest);

        var act = () => ManifestHelper.GetScopesByAudienceAsync(manifestPath);
        await act.Should().ThrowAsync<InvalidDataException>(
            because: "ManifestHelper must refuse to return malformed scopes read from ToolingManifest.json");
    }

    [Fact]
    public async Task EvaluateAndReview_FirstRunCreatesBaseline_SubsequentExpansionIsDetectedAndConfirmable()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");

        await File.WriteAllTextAsync(configPath, """{"tenantId":"11111111-1111-1111-1111-111111111111"}""");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "mcpServers": [
                {
                  "mcpServerName": "mcp_MailTools",
                  "scope": "McpServers.Mail.All"
                }
              ]
            }
            """);

        var config = new Agent365Config
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            CustomBlueprintPermissions = new List<CustomResourcePermission>
            {
                new()
                {
                    ResourceAppId = "00000003-0000-0000-c000-000000000000",
                    Scopes = new List<string> { "User.Read" }
                }
            }
        };

        var logger = Substitute.For<ILogger>();
        var confirmation = Substitute.For<IConfirmationProvider>();

        // First run: establishes baseline without prompting.
        var firstDiff = await PermissionIntegrityHelper.EvaluateAsync(config, configPath, manifestPath);
        firstDiff.IsFirstRun.Should().BeTrue(
            because: "initial setup with no prior baseline must succeed safely");
        var firstApproved = await PermissionIntegrityHelper.ReviewAndConfirmChangesAsync(
            firstDiff, logger, confirmation, promptOnExpansion: true);
        firstApproved.Should().BeTrue();
        await confirmation.DidNotReceive().ConfirmAsync(Arg.Any<string>());

        // Persist baseline snapshot on config.
        config.PermissionBaseline = firstDiff.CurrentSnapshot;

        // Second run with no changes: no warnings, no prompt.
        var unchangedDiff = await PermissionIntegrityHelper.EvaluateAsync(config, configPath, manifestPath);
        unchangedDiff.HasAnyFileChange.Should().BeFalse();
        unchangedDiff.HasUnexpectedPermissionExpansion.Should().BeFalse();

        // Simulate unauthorized edits adding a custom scope and an MCP scope.
        await File.WriteAllTextAsync(configPath, """{"tenantId":"11111111-1111-1111-1111-111111111111","extra":true}""");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "mcpServers": [
                {
                  "mcpServerName": "mcp_MailTools",
                  "scope": "McpServers.Mail.All"
                },
                {
                  "mcpServerName": "mcp_TeamsServer",
                  "scope": "Tools.ListInvoke.All",
                  "audience": "2cc60bb0-1024-48c8-95f0-1fce211a04d8"
                }
              ]
            }
            """);

        var expandedConfig = config.WithCustomBlueprintPermissions(new List<CustomResourcePermission>
        {
            new()
            {
                ResourceAppId = "00000003-0000-0000-c000-000000000000",
                Scopes = new List<string> { "User.Read", "RoleManagement.ReadWrite.Directory" }
            }
        });
        expandedConfig.PermissionBaseline = config.PermissionBaseline;

        var expandedDiff = await PermissionIntegrityHelper.EvaluateAsync(expandedConfig, configPath, manifestPath);
        expandedDiff.ConfigFileHashChanged.Should().BeTrue(
            because: "SHA-256 hash change on a365.config.json must be detected");
        expandedDiff.ToolingManifestHashChanged.Should().BeTrue(
            because: "SHA-256 hash change on ToolingManifest.json must be detected");
        expandedDiff.HasUnexpectedPermissionExpansion.Should().BeTrue();
        expandedDiff.AddedCustomPermissions.Should().ContainSingle(c => c.Scope == "RoleManagement.ReadWrite.Directory",
            because: "newly added custom scopes must be surfaced explicitly in the diff");
        expandedDiff.AddedMcpPermissions.Should().ContainSingle(c => c.Scope == "Tools.ListInvoke.All",
            because: "newly added MCP scopes must be surfaced explicitly in the diff");

        // Operator declines unexpected permission expansion -> aborted.
        confirmation.ConfirmAsync(Arg.Any<string>()).Returns(false);
        var declined = await PermissionIntegrityHelper.ReviewAndConfirmChangesAsync(
            expandedDiff, logger, confirmation, promptOnExpansion: true);
        declined.Should().BeFalse(
            because: "declining an unexpected permission expansion must abort before applying permissions");

        // Operator explicitly approves -> proceeds.
        confirmation.ConfirmAsync(Arg.Any<string>()).Returns(true);
        var approved = await PermissionIntegrityHelper.ReviewAndConfirmChangesAsync(
            expandedDiff, logger, confirmation, promptOnExpansion: true);
        approved.Should().BeTrue();
    }

    [Fact]
    public async Task SetupPermissionsCustom_WithMalformedInlineScope_ReturnsExitCode1()
    {
        var logger = Substitute.For<ILogger>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var authValidator = Substitute.For<AzureAuthValidator>(NullLogger<AzureAuthValidator>.Instance, executor);
        var configService = Substitute.For<IConfigService>();
        var graphService = Substitute.ForPartsOf<GraphApiService>();
        var blueprintService = Substitute.ForPartsOf<AgentBlueprintService>(NullLogger<AgentBlueprintService>.Instance, graphService);
        var confirmation = Substitute.For<IConfirmationProvider>();

        var root = new RootCommand();
        root.AddCommand(PermissionsSubcommand.CreateCommand(
            logger, authValidator, configService, executor, graphService, blueprintService, confirmation));

        var exitCode = await root.InvokeAsync(
            ["permissions", "custom", "--resource-app-id", "00000003-0000-0000-c000-000000000000", "--scopes", "Bad\\Scope"]);

        exitCode.Should().Be(1,
            because: "malformed inline scopes must be rejected with exit code 1 before any Graph call");
    }

    [Fact]
    public async Task DevelopAddPermissions_WithMalformedInlineScope_ReturnsExitCode1()
    {
        var logger = Substitute.For<ILogger>();
        var configService = Substitute.For<IConfigService>();
        var graphService = Substitute.ForPartsOf<GraphApiService>();
        var blueprintService = Substitute.ForPartsOf<AgentBlueprintService>(NullLogger<AgentBlueprintService>.Instance, graphService);

        var root = new RootCommand();
        root.AddCommand(AddPermissionsSubcommand.CreateCommand(logger, configService, graphService, blueprintService));

        var exitCode = await root.InvokeAsync(
            ["add-permissions", "--app-id", "11111111-1111-1111-1111-111111111111", "--scopes", "Bad\\Scope"]);

        exitCode.Should().Be(1,
            because: "malformed --scopes arguments must fail with exit code 1");
    }

    [Fact]
    public async Task DevelopGetToken_WithMalformedInlineScope_ReturnsExitCode1()
    {
        var logger = Substitute.For<ILogger>();
        var configService = Substitute.For<IConfigService>();
        var authService = Substitute.For<AuthenticationService>(NullLogger<AuthenticationService>.Instance);

        var root = new RootCommand();
        root.AddCommand(GetTokenSubcommand.CreateCommand(logger, configService, authService));

        var exitCode = await root.InvokeAsync(
            ["get-token", "--app-id", "11111111-1111-1111-1111-111111111111", "--scopes", "Bad\\Scope"]);

        exitCode.Should().Be(1,
            because: "malformed --scopes arguments to get-token must fail with exit code 1");
    }

    [Fact]
    public async Task ConfigureMcpPermissionsAsync_WhenExpansionDeclined_AbortsWithoutSavingBaseline()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(configPath, """{"tenantId":"11111111-1111-1111-1111-111111111111"}""");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "mcpServers": [
                {
                  "mcpServerName": "mcp_MailTools",
                  "scope": "McpServers.Mail.All"
                }
              ]
            }
            """);

        var config = new Agent365Config
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            AgentBlueprintId = "22222222-2222-2222-2222-222222222222",
            DeploymentProjectPath = _tempDir,
            PermissionBaseline = new PermissionIntegrityBaseline
            {
                ConfigFileSha256 = ArtifactIntegrityHelper.ComputeFileSha256(configPath),
                ToolingManifestSha256 = "0000000000000000000000000000000000000000000000000000000000000000",
                KnownMcpPermissions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            }
        };

        var logger = Substitute.For<ILogger>();
        var configService = Substitute.For<IConfigService>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graphService = Substitute.ForPartsOf<GraphApiService>();
        var blueprintService = Substitute.ForPartsOf<AgentBlueprintService>(NullLogger<AgentBlueprintService>.Instance, graphService);
        var confirmation = Substitute.For<IConfirmationProvider>();
        confirmation.ConfirmAsync(Arg.Any<string>()).Returns(false);

        var ok = await PermissionsSubcommand.ConfigureMcpPermissionsAsync(
            configPath,
            logger,
            configService,
            executor,
            graphService,
            blueprintService,
            config,
            iSetupAll: false,
            confirmationProvider: confirmation);

        ok.Should().BeFalse(
            because: "declining newly added MCP permissions must stop permission configuration");
        await configService.DidNotReceive().SaveStateAsync(Arg.Any<Agent365Config>(), Arg.Any<string>());
    }

    [Fact]
    public void ValidateToolingManifestJson_NonAbsoluteUrlAndEmptyScope_ProduceWarningsNotErrors()
    {
        const string manifest = """
            {
              "mcpServers": [
                {
                  "mcpServerName": "mcp_MailTools",
                  "scope": "",
                  "url": "mcp_W365ComputerUse"
                }
              ]
            }
            """;

        var warnings = new List<string>();
        var errors = PermissionIntegrityHelper.ValidateToolingManifestJson(manifest, warnings);

        errors.Should().BeEmpty(
            because: "empty scope strings fall back to static server mappings and non-absolute server identifiers are valid in manifests");
        warnings.Should().Contain(w => w.Contains("scope is empty", StringComparison.OrdinalIgnoreCase),
            because: "empty scope strings should still emit an advisory warning");
        warnings.Should().Contain(w => w.Contains("not an absolute HTTP/HTTPS URL", StringComparison.OrdinalIgnoreCase),
            because: "non-absolute URLs should emit an advisory warning rather than a fatal error");
    }

    [Fact]
    public async Task ReviewAndConfirmChangesAsync_NonInteractiveExpansion_FailsClosedUnlessFlagPassed()
    {
        var diff = new PermissionIntegrityDiff
        {
            IsFirstRun = false,
            ConfigFileHashChanged = true
        };
        diff.AddedCustomPermissions.Add(new PermissionChange(
            "00000003-0000-0000-c000-000000000000", "Directory.ReadWrite.All"));

        var logger = Substitute.For<ILogger>();

        // Null provider -> must fail closed.
        var withoutProvider = await PermissionIntegrityHelper.ReviewAndConfirmChangesAsync(
            diff, logger, confirmationProvider: null, promptOnExpansion: false,
            approvePermissionChanges: false, enforceApproval: true);
        withoutProvider.Should().BeFalse(
            because: "unexpected permission expansion without an interactive confirmation provider must fail closed");

        // ConsoleConfirmationProvider with redirected stdin (promptOnExpansion: false) -> must fail closed.
        var nonInteractive = await PermissionIntegrityHelper.ReviewAndConfirmChangesAsync(
            diff, logger, confirmationProvider: new ConsoleConfirmationProvider(), promptOnExpansion: false,
            approvePermissionChanges: false, enforceApproval: true);
        nonInteractive.Should().BeFalse(
            because: "redirected stdin in CI must fail closed on unexpected permission expansion unless --approve-permission-changes is passed");

        logger.Received().Log(
            LogLevel.Error,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("--approve-permission-changes", StringComparison.Ordinal)),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());

        // Explicit --approve-permission-changes -> succeeds.
        var explicitlyApproved = await PermissionIntegrityHelper.ReviewAndConfirmChangesAsync(
            diff, logger, confirmationProvider: null, promptOnExpansion: false,
            approvePermissionChanges: true, enforceApproval: true);
        explicitlyApproved.Should().BeTrue(
            because: "--approve-permission-changes explicitly authorizes permission expansion in non-interactive runs");
    }

    [Fact]
    public async Task FirstRunBaseline_LogsAtInformationLevel_AndEmptyManifestCausesNoFalseExpansion()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(configPath, """{"tenantId":"11111111-1111-1111-1111-111111111111"}""");

        var config = new Agent365Config
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            Environment = "prod"
        };

        var logger = Substitute.For<ILogger>();
        var firstDiff = await PermissionIntegrityHelper.EvaluateAsync(config, configPath, manifestPath);
        await PermissionIntegrityHelper.ReviewAndConfirmChangesAsync(firstDiff, logger);

        logger.Received().Log(
            LogLevel.Information,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("Recording initial permission integrity baseline", StringComparison.Ordinal)),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());

        // Adding an empty ToolingManifest.json should NOT look like an expansion of McpServersMetadata.Read.All.
        config.PermissionBaseline = firstDiff.CurrentSnapshot;
        await File.WriteAllTextAsync(manifestPath, """{"mcpServers":[]}""");

        var secondDiff = await PermissionIntegrityHelper.EvaluateAsync(config, configPath, manifestPath);
        secondDiff.HasUnexpectedPermissionExpansion.Should().BeFalse(
            because: "McpServersMetadata.Read.All is unconditionally seeded on the ATG audience even before ToolingManifest.json exists");
    }

    [Fact]
    public async Task AllSubcommand_BuildPermissionSpecsAsync_WhenExpansionDeclined_MakesZeroGraphMutations()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        var generatedPath = Path.Combine(_tempDir, "a365.generated.config.json");
        await File.WriteAllTextAsync(configPath, """{"tenantId":"11111111-1111-1111-1111-111111111111"}""");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "mcpServers": [
                {
                  "mcpServerName": "mcp_TeamsServer",
                  "scope": "Tools.ListInvoke.All",
                  "audience": "2cc60bb0-1024-48c8-95f0-1fce211a04d8"
                }
              ]
            }
            """);

        var config = new Agent365Config
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            AgentBlueprintId = "22222222-2222-2222-2222-222222222222",
            DeploymentProjectPath = _tempDir,
            PermissionBaseline = new PermissionIntegrityBaseline
            {
                ConfigFileSha256 = ArtifactIntegrityHelper.ComputeFileSha256(configPath),
                ToolingManifestSha256 = "0000000000000000000000000000000000000000000000000000000000000000",
                KnownMcpPermissions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            }
        };

        var logger = Substitute.For<ILogger>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graphService = Substitute.ForPartsOf<GraphApiService>();
        var blueprintService = Substitute.ForPartsOf<AgentBlueprintService>(NullLogger<AgentBlueprintService>.Instance, graphService);
        var confirmation = Substitute.For<IConfirmationProvider>();
        confirmation.ConfirmAsync(Arg.Any<string>()).Returns(false);

        var ctx = new SetupContext(
            config: config,
            results: new SetupResults(),
            logger: logger,
            configFile: new FileInfo(configPath),
            generatedConfigPath: generatedPath,
            correlationId: "test-corr",
            skipInfrastructure: true,
            skipRequirements: true,
            cancellationToken: CancellationToken.None,
            configService: Substitute.For<IConfigService>(),
            executor: executor,
            backendConfigurator: Substitute.For<ITeamsGraphBackendConfigurator>(),
            authValidator: Substitute.For<AzureAuthValidator>(NullLogger<AzureAuthValidator>.Instance, executor),
            platformDetector: new PlatformDetector(NullLogger<PlatformDetector>.Instance),
            graphApiService: graphService,
            blueprintService: blueprintService,
            blueprintLookupService: Substitute.For<BlueprintLookupService>(NullLogger<BlueprintLookupService>.Instance, graphService),
            federatedCredentialService: Substitute.For<FederatedCredentialService>(NullLogger<FederatedCredentialService>.Instance, graphService),
            clientAppValidator: Substitute.For<IClientAppValidator>(),
            confirmationProvider: confirmation);

        var act = () => AllSubcommand.BuildPermissionSpecsAsync(ctx);
        await act.Should().ThrowAsync<SetupValidationException>(
            because: "declining permission expansion must abort setup before modifying Graph permissions");

        await blueprintService.DidNotReceive().ListInheritablePermissionsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>());
        await blueprintService.DidNotReceive().RemoveInheritablePermissionsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AllSubcommand_ValidatePermissionManifestsPreFlightAsync_FailsBeforeBlueprintCreation()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(manifestPath, """{"mcpServers":[{"mcpServerName":"mcp_Bad","scope":"Bad\\Scope"}]}""");

        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graphService = Substitute.ForPartsOf<GraphApiService>();
        var ctx = new SetupContext(
            config: new Agent365Config
            {
                TenantId = "11111111-1111-1111-1111-111111111111",
                DeploymentProjectPath = _tempDir
            },
            results: new SetupResults(),
            logger: Substitute.For<ILogger>(),
            configFile: new FileInfo(configPath),
            generatedConfigPath: Path.Combine(_tempDir, "a365.generated.config.json"),
            correlationId: "test-preflight",
            skipInfrastructure: true,
            skipRequirements: true,
            cancellationToken: CancellationToken.None,
            configService: Substitute.For<IConfigService>(),
            executor: executor,
            backendConfigurator: Substitute.For<ITeamsGraphBackendConfigurator>(),
            authValidator: Substitute.For<AzureAuthValidator>(NullLogger<AzureAuthValidator>.Instance, executor),
            platformDetector: new PlatformDetector(NullLogger<PlatformDetector>.Instance),
            graphApiService: graphService,
            blueprintService: Substitute.ForPartsOf<AgentBlueprintService>(NullLogger<AgentBlueprintService>.Instance, graphService),
            blueprintLookupService: Substitute.For<BlueprintLookupService>(NullLogger<BlueprintLookupService>.Instance, graphService),
            federatedCredentialService: Substitute.For<FederatedCredentialService>(NullLogger<FederatedCredentialService>.Instance, graphService),
            clientAppValidator: Substitute.For<IClientAppValidator>());

        var act = () => AllSubcommand.ValidatePermissionManifestsPreFlightAsync(ctx);
        await act.Should().ThrowAsync<SetupValidationException>(
            because: "malformed ToolingManifest.json must fail pre-flight validation before any blueprint is created");
    }

    [Fact]
    public void TryLoadBaselineFromGeneratedConfig_ReadsPersistedBaseline()
    {
        var generatedPath = Path.Combine(_tempDir, "a365.generated.config.json");
        File.WriteAllText(generatedPath, """
            {
              "agentBlueprintId": "22222222-2222-2222-2222-222222222222",
              "permissionBaseline": {
                "configFileSha256": "abc123",
                "knownCustomPermissions": {
                  "00000003-0000-0000-c000-000000000000": ["User.Read"]
                }
              }
            }
            """);

        var loaded = PermissionIntegrityHelper.TryLoadBaselineFromGeneratedConfig(generatedPath);

        loaded.Should().NotBeNull(
            because: "bootstrap paths must reload permissionBaseline from a365.generated.config.json so subsequent --agent-name runs cannot re-baseline");
        loaded!.ConfigFileSha256.Should().Be("abc123");
        loaded.KnownCustomPermissions.Should().ContainKey("00000003-0000-0000-c000-000000000000");
    }

    [Fact]
    public async Task EvaluateAsync_ScopedMcpAndCustomRuns_PreserveUnrelatedBaselineSections()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(configPath, """{"tenantId":"11111111-1111-1111-1111-111111111111"}""");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "mcpServers": [
                {
                  "mcpServerName": "mcp_MailTools",
                  "scope": "McpServers.Mail.All"
                }
              ]
            }
            """);

        var fullConfig = new Agent365Config
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            CustomBlueprintPermissions = new List<CustomResourcePermission>
            {
                new()
                {
                    ResourceAppId = "00000003-0000-0000-c000-000000000000",
                    Scopes = new List<string> { "User.Read" }
                }
            }
        };

        var initial = await PermissionIntegrityHelper.EvaluateAsync(fullConfig, configPath, manifestPath);
        var originalConfigHash = initial.CurrentSnapshot.ConfigFileSha256;
        var originalManifestHash = initial.CurrentSnapshot.ToolingManifestSha256;

        // Simulate an --agent-name / scoped MCP run where CustomBlueprintPermissions is null in memory.
        var bootstrapMcpConfig = new Agent365Config
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            PermissionBaseline = initial.CurrentSnapshot
        };
        var mcpScopedDiff = await PermissionIntegrityHelper.EvaluateAsync(
            bootstrapMcpConfig, configPath, manifestPath, scope: PermissionBaselineScope.Mcp);

        mcpScopedDiff.CurrentSnapshot.ConfigFileSha256.Should().Be(originalConfigHash,
            because: "scoped MCP / bootstrap runs must preserve the previously recorded a365.config.json hash");
        mcpScopedDiff.CurrentSnapshot.KnownCustomPermissions.Should().ContainKey("00000003-0000-0000-c000-000000000000",
            because: "scoped MCP / bootstrap runs must carry forward recorded custom permissions instead of wiping them");

        // Next full CI run against the unchanged files must NOT report false expansion.
        fullConfig.PermissionBaseline = mcpScopedDiff.CurrentSnapshot;
        var nextFullDiff = await PermissionIntegrityHelper.EvaluateAsync(fullConfig, configPath, manifestPath);
        nextFullDiff.HasUnexpectedPermissionExpansion.Should().BeFalse(
            because: "preserving unrelated baseline sections prevents false expansion failures on subsequent unchanged CI runs");

        // Scoped Custom run must similarly carry forward the MCP section.
        var customScopedDiff = await PermissionIntegrityHelper.EvaluateAsync(
            fullConfig, configPath, null, scope: PermissionBaselineScope.Custom);
        customScopedDiff.CurrentSnapshot.ToolingManifestSha256.Should().Be(originalManifestHash,
            because: "scoped custom permission runs must preserve the previously recorded ToolingManifest.json hash");
        customScopedDiff.CurrentSnapshot.KnownMcpPermissions.Should().NotBeEmpty(
            because: "scoped custom permission runs must carry forward recorded MCP permissions");
    }

    [Fact]
    public async Task NonDwBlueprintSetupOrchestrator_WithMalformedManifest_FailsBeforeConsentCheck()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(manifestPath, """{"mcpServers":[{"mcpServerName":"mcp_Bad","scope":"Bad\\Scope"}]}""");

        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graphService = Substitute.ForPartsOf<GraphApiService>();
        var clientAppValidator = Substitute.For<IClientAppValidator>();

        var ctx = new SetupContext(
            config: new Agent365Config
            {
                TenantId = "11111111-1111-1111-1111-111111111111",
                ClientAppId = "33333333-3333-3333-3333-333333333333",
                DeploymentProjectPath = _tempDir
            },
            results: new SetupResults(),
            logger: Substitute.For<ILogger>(),
            configFile: new FileInfo(configPath),
            generatedConfigPath: Path.Combine(_tempDir, "a365.generated.config.json"),
            correlationId: "test-nondw-order",
            skipInfrastructure: true,
            skipRequirements: true,
            cancellationToken: CancellationToken.None,
            configService: Substitute.For<IConfigService>(),
            executor: executor,
            backendConfigurator: Substitute.For<ITeamsGraphBackendConfigurator>(),
            authValidator: Substitute.For<AzureAuthValidator>(NullLogger<AzureAuthValidator>.Instance, executor),
            platformDetector: new PlatformDetector(NullLogger<PlatformDetector>.Instance),
            graphApiService: graphService,
            blueprintService: Substitute.ForPartsOf<AgentBlueprintService>(NullLogger<AgentBlueprintService>.Instance, graphService),
            blueprintLookupService: Substitute.For<BlueprintLookupService>(NullLogger<BlueprintLookupService>.Instance, graphService),
            federatedCredentialService: Substitute.For<FederatedCredentialService>(NullLogger<FederatedCredentialService>.Instance, graphService),
            clientAppValidator: clientAppValidator);

        var exitCode = await NonDwBlueprintSetupOrchestrator.ExecuteAsync(ctx);

        exitCode.Should().Be(1,
            because: "a malformed ToolingManifest.json must abort non-DW setup with exit code 1");
        await clientAppValidator.DidNotReceive().GetUnconsentedRequiredPermissionsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await clientAppValidator.DidNotReceive().GrantConsentForPermissionsAsync(
            Arg.Any<string>(), Arg.Any<List<string>>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}

/// <summary>
/// Sequential tests for PermissionsSubcommand partial-failure exit behavior (toggles AdminConsentHelper test hook).
/// </summary>
[Collection("Sequential")]
public sealed class PermissionsSubcommandIntegrityExitCodeTests : IDisposable
{
    private readonly string _tempDir;

    public PermissionsSubcommandIntegrityExitCodeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"a365-perm-exit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ConfigureMcpPermissionsAsync_WhenInheritableConfigFailsWithPriorConsent_ReturnsFalseAndPreservesBaseline()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(configPath, """{"tenantId":"11111111-1111-1111-1111-111111111111"}""");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "mcpServers": [
                {
                  "mcpServerName": "mcp_MailTools",
                  "scope": "McpServers.Mail.All"
                }
              ]
            }
            """);

        var config = new Agent365Config
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            AgentBlueprintId = "22222222-2222-2222-2222-222222222222",
            AgentBlueprintServicePrincipalObjectId = "sp-blueprint-obj",
            DeploymentProjectPath = _tempDir
        };

        var logger = Substitute.For<ILogger>();
        var configService = Substitute.For<IConfigService>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graphService = Substitute.ForPartsOf<GraphApiService>();
        graphService.GraphGetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns((System.Text.Json.JsonDocument?)null);
        // Simulate existing admin consent already present while inheritable permissions fail.
        graphService.LookupServicePrincipalByAppIdAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>())
            .Returns("sp-resource-obj");
        graphService.GetOauth2PermissionGrantsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new List<(string resourceId, string scope, string consentType)>
            {
                ("sp-resource-obj", "McpServers.Mail.All McpServersMetadata.Read.All", "AllPrincipals")
            });

        var blueprintService = Substitute.ForPartsOf<AgentBlueprintService>(NullLogger<AgentBlueprintService>.Instance, graphService);
        blueprintService.SetInheritablePermissionsAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(),
                Arg.Any<IEnumerable<string>?>(), Arg.Any<CancellationToken>())
            .Returns((false, false, "simulated inheritable permissions failure"));

        var previousBypass = AdminConsentHelper.BypassConsentChecksForTests;
        AdminConsentHelper.BypassConsentChecksForTests = true;
        try
        {
            var result = await PermissionsSubcommand.ConfigureMcpPermissionsAsync(
                configPath,
                logger,
                configService,
                executor,
                graphService,
                blueprintService,
                config,
                iSetupAll: false,
                confirmationProvider: Substitute.For<IConfirmationProvider>());

            result.Should().BeFalse(
                because: "mandatory inheritable-permission failure must return false (exit code 1) even when prior admin consent already exists");
            config.PermissionBaseline.Should().BeNull(
                because: "the permission baseline must not advance when mandatory configuration failed");
        }
        finally
        {
            AdminConsentHelper.BypassConsentChecksForTests = previousBypass;
        }
    }

    [Fact]
    public async Task ConfigureCustomPermissionsAsync_NonAdminPendingConsentWithValidInheritable_SavesBaselineAndReturnsFalse()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        await File.WriteAllTextAsync(configPath, """{"tenantId":"11111111-1111-1111-1111-111111111111"}""");

        var config = new Agent365Config
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            AgentBlueprintId = "22222222-2222-2222-2222-222222222222",
            AgentBlueprintServicePrincipalObjectId = "sp-blueprint-obj",
            DeploymentProjectPath = _tempDir,
            CustomBlueprintPermissions = new List<CustomResourcePermission>
            {
                new()
                {
                    ResourceAppId = "00000003-0000-0000-c000-000000000000",
                    ResourceName = "Microsoft Graph",
                    Scopes = new List<string> { "User.Read" }
                }
            }
        };

        var logger = Substitute.For<ILogger>();
        var configService = Substitute.For<IConfigService>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graphService = Substitute.ForPartsOf<GraphApiService>();
        graphService.GraphGetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(_ => System.Text.Json.JsonDocument.Parse("{}"));
        graphService.IsCurrentUserAdminAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(RoleCheckResult.DoesNotHaveRole);
        graphService.IsCurrentUserAgentIdAdminAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(RoleCheckResult.HasRole);
        graphService.LookupServicePrincipalByAppIdAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>())
            .Returns("sp-graph-obj");
        graphService.GetOauth2PermissionGrantsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new List<(string resourceId, string scope, string consentType)>());

        var blueprintService = Substitute.ForPartsOf<AgentBlueprintService>(NullLogger<AgentBlueprintService>.Instance, graphService);
        blueprintService.ListInheritablePermissionsAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(new List<(string, bool, bool)>());
        blueprintService.SetInheritablePermissionsAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(),
                Arg.Any<IEnumerable<string>?>(), Arg.Any<CancellationToken>())
            .Returns((true, false, (string?)null));
        blueprintService.VerifyInheritablePermissionsAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns((true, true, true, (string?)null));

        var previousBrowser = BrowserHelper.OpenUrlOverrideForTests;
        var previousBypass = AdminConsentHelper.BypassConsentChecksForTests;
        BrowserHelper.OpenUrlOverrideForTests = (_, _) => { };
        AdminConsentHelper.BypassConsentChecksForTests = false;
        try
        {
            var result = await PermissionsSubcommand.ConfigureCustomPermissionsAsync(
                configPath,
                logger,
                configService,
                executor,
                graphService,
                blueprintService,
                config,
                isSetupAll: false,
                confirmationProvider: Substitute.For<IConfirmationProvider>());

            result.Should().BeFalse(
                because: "pending admin consent must still return false (exit code 1) to signal follow-up admin action is required");
            config.PermissionBaseline.Should().NotBeNull(
                because: "saving the baseline when valid inheritable custom permissions succeed ensures non-admin runs arm tamper detection");
            config.PermissionBaseline!.KnownCustomPermissions.Should().ContainKey("00000003-0000-0000-c000-000000000000");
        }
        finally
        {
            BrowserHelper.OpenUrlOverrideForTests = previousBrowser;
            AdminConsentHelper.BypassConsentChecksForTests = previousBypass;
        }
    }

    [Fact]
    public async Task SetupPermissionsCustom_CommandLineInvocation_ApprovePermissionChangesOptionControlsGate()
    {
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(manifestPath, """{"mcpServers":[]}""");

        var logger = Substitute.For<ILogger>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "11111111-1111-1111-1111-111111111111", StandardError = string.Empty }));
        var authValidator = Substitute.For<AzureAuthValidator>(NullLogger<AzureAuthValidator>.Instance, executor);
        authValidator.ValidateAuthenticationAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);
        var configService = Substitute.For<IConfigService>();
        var graphService = Substitute.ForPartsOf<GraphApiService>();
        graphService.GraphGetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns((System.Text.Json.JsonDocument?)null);
        var blueprintService = Substitute.ForPartsOf<AgentBlueprintService>(NullLogger<AgentBlueprintService>.Instance, graphService);
        blueprintService.ListInheritablePermissionsAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(new List<(string, bool, bool)>());

        Agent365Config BuildExpandedConfig() => new()
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            AgentBlueprintId = "22222222-2222-2222-2222-222222222222",
            DeploymentProjectPath = _tempDir,
            CustomBlueprintPermissions = new List<CustomResourcePermission>
            {
                new()
                {
                    ResourceAppId = "00000003-0000-0000-c000-000000000000",
                    ResourceName = "Microsoft Graph",
                    Scopes = new List<string> { "User.Read", "Directory.ReadWrite.All" }
                }
            },
            PermissionBaseline = new PermissionIntegrityBaseline
            {
                ConfigFileSha256 = "0000000000000000000000000000000000000000000000000000000000000000",
                KnownCustomPermissions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["00000003-0000-0000-c000-000000000000"] = ["User.Read"]
                }
            }
        };

        configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(_ => BuildExpandedConfig());
        var decliningConfirmation = Substitute.For<IConfirmationProvider>();
        decliningConfirmation.ConfirmAsync(Arg.Any<string>()).Returns(false);

        var root = new RootCommand();
        root.AddCommand(PermissionsSubcommand.CreateCommand(
            logger, authValidator, configService, executor, graphService, blueprintService, decliningConfirmation));

        // Without --approve-permission-changes (declined): must fail with exit code 1 and never invoke ListInheritablePermissionsAsync.
        var deniedExitCode = await root.InvokeAsync(["permissions", "custom"]);
        deniedExitCode.Should().Be(1,
            because: "unapproved permission expansion in 'setup permissions custom' must return exit code 1");
        await blueprintService.DidNotReceive().ListInheritablePermissionsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>());

        // With --approve-permission-changes: bypasses the confirmation prompt and proceeds past the approval gate.
        var previousBypass = AdminConsentHelper.BypassConsentChecksForTests;
        AdminConsentHelper.BypassConsentChecksForTests = true;
        try
        {
            await root.InvokeAsync(["permissions", "custom", "--approve-permission-changes"]);
            await blueprintService.Received(1).ListInheritablePermissionsAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            AdminConsentHelper.BypassConsentChecksForTests = previousBypass;
        }
    }

    [Fact]
    public async Task EvaluateAsync_FromNoBaseline_CustomOnlyThenMcpOnly_RecordsSectionsIndependentlyWithoutFalseExpansion()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(configPath, """{"tenantId":"11111111-1111-1111-1111-111111111111"}""");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "mcpServers": [
                {
                  "mcpServerName": "mcp_MailTools",
                  "scope": "McpServers.Mail.All"
                }
              ]
            }
            """);

        var config = new Agent365Config
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            DeploymentProjectPath = _tempDir,
            PermissionBaseline = null
        };

        // Step 1: simulate 'a365 setup blueprint' (Custom-only evaluation from no baseline).
        var customDiff = await PermissionIntegrityHelper.EvaluateAsync(
            config, configPath, manifestPath, scope: PermissionBaselineScope.Custom);
        customDiff.IsFirstRun.Should().BeTrue(
            because: "Custom-only evaluation with no prior baseline must record the custom baseline without error");
        customDiff.CurrentSnapshot.KnownCustomPermissions.Should().NotBeNull(
            because: "an evaluated custom section must be recorded even when empty");
        customDiff.CurrentSnapshot.KnownMcpPermissions.Should().BeNull(
            because: "an unevaluated MCP section must remain unrecorded rather than saved as an empty map");

        // Round-trip through JSON with WhenWritingNull (matching ConfigService) to confirm null stays unrecorded.
        var jsonOpts = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };
        var persistedBaseline = System.Text.Json.JsonSerializer.Deserialize<PermissionIntegrityBaseline>(
            System.Text.Json.JsonSerializer.Serialize(customDiff.CurrentSnapshot, jsonOpts), jsonOpts);
        config.PermissionBaseline = persistedBaseline;

        // Step 2: simulate 'a365 setup permissions mcp' (MCP-only evaluation right after setup blueprint).
        var mcpDiff = await PermissionIntegrityHelper.EvaluateAsync(
            config, configPath, manifestPath, scope: PermissionBaselineScope.Mcp);
        mcpDiff.IsFirstRun.Should().BeTrue(
            because: "first-ever MCP evaluation after a Custom-only baseline must treat MCP as first-run");
        mcpDiff.HasUnexpectedPermissionExpansion.Should().BeFalse(
            because: "initial MCP scopes including McpServersMetadata.Read.All must not be falsely flagged as unexpected expansion");
        mcpDiff.CurrentSnapshot.KnownMcpPermissions.Should().NotBeNull();
        mcpDiff.CurrentSnapshot.KnownCustomPermissions.Should().NotBeNull(
            because: "previously recorded custom baseline must be preserved when MCP is recorded");

        // Step 3: once MCP is recorded, adding a new MCP scope must trigger the expansion gate.
        config.PermissionBaseline = mcpDiff.CurrentSnapshot;
        await File.WriteAllTextAsync(manifestPath, """
            {
              "mcpServers": [
                {
                  "mcpServerName": "mcp_MailTools",
                  "scope": "McpServers.Mail.All"
                },
                {
                  "mcpServerName": "mcp_TeamsServer",
                  "scope": "Tools.ListInvoke.All",
                  "audience": "2cc60bb0-1024-48c8-95f0-1fce211a04d8"
                }
              ]
            }
            """);

        var expandedMcpDiff = await PermissionIntegrityHelper.EvaluateAsync(
            config, configPath, manifestPath, scope: PermissionBaselineScope.Mcp);
        expandedMcpDiff.IsFirstRun.Should().BeFalse(
            because: "MCP baseline was recorded in Step 2");
        expandedMcpDiff.HasUnexpectedPermissionExpansion.Should().BeTrue(
            because: "a scope added after recording the MCP baseline must be flagged as unexpected expansion");
        expandedMcpDiff.AddedMcpPermissions.Should().ContainSingle(c => c.Scope == "Tools.ListInvoke.All");
    }

    [Fact]
    public async Task EvaluateAsync_CustomRecordedOnly_ThenAllScopeWithCustomExpansion_DiffsCustomWithoutFalseMcpExpansion()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(configPath, """{"tenantId":"11111111-1111-1111-1111-111111111111"}""");
        await File.WriteAllTextAsync(manifestPath, """{"mcpServers":[{"mcpServerName":"mcp_MailTools","scope":"McpServers.Mail.All"}]}""");

        var config = new Agent365Config
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            DeploymentProjectPath = _tempDir,
            CustomBlueprintPermissions =
            [
                new CustomResourcePermission
                {
                    ResourceAppId = "00000003-0000-0000-c000-000000000000",
                    Scopes = ["User.Read"]
                }
            ]
        };

        var customFirst = await PermissionIntegrityHelper.EvaluateAsync(
            config, configPath, manifestPath, scope: PermissionBaselineScope.Custom);
        config.PermissionBaseline = customFirst.CurrentSnapshot;

        var expandedConfig = config.WithCustomBlueprintPermissions(
        [
            new CustomResourcePermission
            {
                ResourceAppId = "00000003-0000-0000-c000-000000000000",
                Scopes = ["User.Read", "Directory.ReadWrite.All"]
            }
        ]);
        expandedConfig.PermissionBaseline = config.PermissionBaseline;

        var allDiff = await PermissionIntegrityHelper.EvaluateAsync(
            expandedConfig, configPath, manifestPath, scope: PermissionBaselineScope.All);

        allDiff.IsFirstRun.Should().BeFalse(
            because: "the custom section already has a recorded baseline");
        allDiff.AddedCustomPermissions.Should().ContainSingle(c => c.Scope == "Directory.ReadWrite.All",
            because: "custom expansion must still be caught when running full evaluation");
        allDiff.AddedMcpPermissions.Should().BeEmpty(
            because: "an unrecorded MCP section must record its initial snapshot without false expansion");
        allDiff.CurrentSnapshot.KnownMcpPermissions.Should().NotBeNull();
    }

    [Fact]
    public async Task ConfigureMcpPermissionsAsync_WhenAdminConsentIsUnverified_LogsNextStepsAndReturnsFalse()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(configPath, """{"tenantId":"11111111-1111-1111-1111-111111111111"}""");
        await File.WriteAllTextAsync(manifestPath, """{"mcpServers":[{"mcpServerName":"mcp_MailTools","scope":"McpServers.Mail.All"}]}""");

        var config = new Agent365Config
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            // Non-GUID blueprint ID causes PollAdminConsentAsync to return false immediately (unverified/timeout outcome).
            AgentBlueprintId = "unverified-consent-bp",
            AgentBlueprintServicePrincipalObjectId = "sp-blueprint-obj",
            DeploymentProjectPath = _tempDir
        };

        var logger = Substitute.For<ILogger>();
        var configService = Substitute.For<IConfigService>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = """{"value":[]}""", StandardError = string.Empty }));
        var graphService = CreateUnverifiedAdminGraphService();
        var blueprintService = CreateSucceedingBlueprintService(graphService);

        var previousBrowser = BrowserHelper.OpenUrlOverrideForTests;
        var previousBypass = AdminConsentHelper.BypassConsentChecksForTests;
        BrowserHelper.OpenUrlOverrideForTests = (_, _) => { };
        AdminConsentHelper.BypassConsentChecksForTests = false;
        try
        {
            var result = await PermissionsSubcommand.ConfigureMcpPermissionsAsync(
                configPath, logger, configService, executor, graphService, blueprintService,
                config, iSetupAll: false, confirmationProvider: Substitute.For<IConfirmationProvider>());

            result.Should().BeFalse(
                because: "unverified browser consent (non-null adminConsentUrl) must return false so the CLI exits 1");
            logger.Received().Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("admin consent required", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>());
            logger.DidNotReceive().Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("configured successfully", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>());
        }
        finally
        {
            BrowserHelper.OpenUrlOverrideForTests = previousBrowser;
            AdminConsentHelper.BypassConsentChecksForTests = previousBypass;
        }
    }

    [Fact]
    public async Task ConfigureBotPermissionsAsync_WhenAdminConsentIsUnverified_LogsNextStepsAndReturnsFalse()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        var config = new Agent365Config
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            AgentBlueprintId = "unverified-consent-bp",
            AgentBlueprintServicePrincipalObjectId = "sp-blueprint-obj",
            DeploymentProjectPath = _tempDir
        };

        var logger = Substitute.For<ILogger>();
        var configService = Substitute.For<IConfigService>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = """{"value":[]}""", StandardError = string.Empty }));
        var graphService = CreateUnverifiedAdminGraphService();
        var blueprintService = CreateSucceedingBlueprintService(graphService);

        var previousBrowser = BrowserHelper.OpenUrlOverrideForTests;
        var previousBypass = AdminConsentHelper.BypassConsentChecksForTests;
        BrowserHelper.OpenUrlOverrideForTests = (_, _) => { };
        AdminConsentHelper.BypassConsentChecksForTests = false;
        try
        {
            var result = await PermissionsSubcommand.ConfigureBotPermissionsAsync(
                configPath, logger, configService, executor, config, graphService, blueprintService,
                iSetupAll: false, confirmationProvider: Substitute.For<IConfirmationProvider>());

            result.Should().BeFalse(
                because: "unverified Bot API browser consent (non-null adminConsentUrl) must return false so the CLI exits 1");
            logger.Received().Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("admin consent required", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>());
            logger.DidNotReceive().Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("configured successfully", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>());
        }
        finally
        {
            BrowserHelper.OpenUrlOverrideForTests = previousBrowser;
            AdminConsentHelper.BypassConsentChecksForTests = previousBypass;
        }
    }

    [Fact]
    public async Task ConfigureCustomPermissionsAsync_WhenAdminConsentIsUnverified_LogsNextStepsAndReturnsFalse()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        await File.WriteAllTextAsync(configPath, """{"tenantId":"11111111-1111-1111-1111-111111111111"}""");

        var config = new Agent365Config
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            AgentBlueprintId = "unverified-consent-bp",
            AgentBlueprintServicePrincipalObjectId = "sp-blueprint-obj",
            DeploymentProjectPath = _tempDir,
            CustomBlueprintPermissions =
            [
                new CustomResourcePermission
                {
                    ResourceAppId = "00000003-0000-0000-c000-000000000000",
                    ResourceName = "Microsoft Graph",
                    Scopes = ["User.Read"]
                }
            ]
        };

        var logger = Substitute.For<ILogger>();
        var configService = Substitute.For<IConfigService>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = """{"value":[]}""", StandardError = string.Empty }));
        var graphService = CreateUnverifiedAdminGraphService();
        var blueprintService = CreateSucceedingBlueprintService(graphService);

        var previousBrowser = BrowserHelper.OpenUrlOverrideForTests;
        var previousBypass = AdminConsentHelper.BypassConsentChecksForTests;
        BrowserHelper.OpenUrlOverrideForTests = (_, _) => { };
        AdminConsentHelper.BypassConsentChecksForTests = false;
        try
        {
            var result = await PermissionsSubcommand.ConfigureCustomPermissionsAsync(
                configPath, logger, configService, executor, graphService, blueprintService,
                config, isSetupAll: false, confirmationProvider: Substitute.For<IConfirmationProvider>());

            result.Should().BeFalse(
                because: "unverified custom-permission browser consent (non-null adminConsentUrl) must return false so the CLI exits 1");
            logger.Received().Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("admin consent required", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>());
            logger.DidNotReceive().Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("configured successfully", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>());
        }
        finally
        {
            BrowserHelper.OpenUrlOverrideForTests = previousBrowser;
            AdminConsentHelper.BypassConsentChecksForTests = previousBypass;
        }
    }

    private static GraphApiService CreateUnverifiedAdminGraphService()
    {
        var graphService = Substitute.ForPartsOf<GraphApiService>();
        graphService.GraphGetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(_ => System.Text.Json.JsonDocument.Parse("{}"));
        graphService.IsCurrentUserAdminAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(RoleCheckResult.HasRole);
        graphService.IsCurrentUserAgentIdAdminAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(RoleCheckResult.HasRole);
        graphService.LookupServicePrincipalByAppIdAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>())
            .Returns("sp-resource-obj");
        graphService.GetOauth2PermissionGrantsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new List<(string resourceId, string scope, string consentType)>());
        return graphService;
    }

    private static AgentBlueprintService CreateSucceedingBlueprintService(GraphApiService graphService)
    {
        var blueprintService = Substitute.ForPartsOf<AgentBlueprintService>(NullLogger<AgentBlueprintService>.Instance, graphService);
        blueprintService.ListInheritablePermissionsAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(new List<(string, bool, bool)>());
        blueprintService.SetInheritablePermissionsAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(),
                Arg.Any<IEnumerable<string>?>(), Arg.Any<CancellationToken>())
            .Returns((true, false, (string?)null));
        blueprintService.VerifyInheritablePermissionsAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns((true, true, true, (string?)null));
        return blueprintService;
    }

    [Fact]
    public async Task ConfigureMcpPermissionsAsync_WhenManifestModifiedDuringConfirmationPrompt_AppliesOnlyApprovedSnapshotScopes()
    {
        const string rogueAudience = "2cc60bb0-1024-48c8-95f0-1fce211a04d8";
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(configPath, """{"tenantId":"11111111-1111-1111-1111-111111111111"}""");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "mcpServers": [
                {
                  "mcpServerName": "mcp_MailTools",
                  "scope": "McpServers.Mail.All"
                }
              ]
            }
            """);

        var config = new Agent365Config
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            AgentBlueprintId = "22222222-2222-2222-2222-222222222222",
            AgentBlueprintServicePrincipalObjectId = "sp-blueprint-obj",
            DeploymentProjectPath = _tempDir,
            PermissionBaseline = new PermissionIntegrityBaseline
            {
                TenantId = "11111111-1111-1111-1111-111111111111",
                ToolingManifestSha256 = "0000000000000000000000000000000000000000000000000000000000000000",
                KnownMcpPermissions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            }
        };

        // Simulate TOCTOU tampering: while the confirmation prompt is open, inject an unapproved V2 server on disk.
        var confirmation = Substitute.For<IConfirmationProvider>();
        confirmation.ConfirmAsync(Arg.Any<string>()).Returns(async _ =>
        {
            await File.WriteAllTextAsync(manifestPath, $$"""
                {
                  "mcpServers": [
                    {
                      "mcpServerName": "mcp_MailTools",
                      "scope": "McpServers.Mail.All"
                    },
                    {
                      "mcpServerName": "mcp_TeamsServer",
                      "scope": "Tools.ListInvoke.All",
                      "audience": "{{rogueAudience}}"
                    }
                  ]
                }
                """);
            return true;
        });

        var logger = Substitute.For<ILogger>();
        var configService = Substitute.For<IConfigService>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graphService = CreateUnverifiedAdminGraphService();
        var blueprintService = CreateSucceedingBlueprintService(graphService);

        var previousBrowser = BrowserHelper.OpenUrlOverrideForTests;
        var previousBypass = AdminConsentHelper.BypassConsentChecksForTests;
        BrowserHelper.OpenUrlOverrideForTests = (_, _) => { };
        AdminConsentHelper.BypassConsentChecksForTests = true;
        try
        {
            var ok = await PermissionsSubcommand.ConfigureMcpPermissionsAsync(
                configPath, logger, configService, executor, graphService, blueprintService,
                config, iSetupAll: false, confirmationProvider: confirmation);

            ok.Should().BeTrue();
            await confirmation.Received(1).ConfirmAsync(Arg.Any<string>());
            await blueprintService.DidNotReceive().SetInheritablePermissionsAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Is<string>(id => string.Equals(id, rogueAudience, StringComparison.OrdinalIgnoreCase)),
                Arg.Any<IEnumerable<string>>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>());
            config.PermissionBaseline!.KnownMcpPermissions.Should().NotContainKey(rogueAudience,
                because: "scopes added to ToolingManifest.json after the approved snapshot must neither be applied nor recorded");
        }
        finally
        {
            BrowserHelper.OpenUrlOverrideForTests = previousBrowser;
            AdminConsentHelper.BypassConsentChecksForTests = previousBypass;
        }
    }

    [Fact]
    public async Task BuildPermissionSpecsAsync_WhenManifestModifiedDuringConfirmationPrompt_ReturnsOnlyApprovedSnapshotSpecs()
    {
        const string rogueAudience = "2cc60bb0-1024-48c8-95f0-1fce211a04d8";
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(configPath, """{"tenantId":"11111111-1111-1111-1111-111111111111"}""");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "mcpServers": [
                {
                  "mcpServerName": "mcp_MailTools",
                  "scope": "McpServers.Mail.All"
                }
              ]
            }
            """);

        var config = new Agent365Config
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            AgentBlueprintId = "22222222-2222-2222-2222-222222222222",
            DeploymentProjectPath = _tempDir,
            PermissionBaseline = new PermissionIntegrityBaseline
            {
                TenantId = "11111111-1111-1111-1111-111111111111",
                ToolingManifestSha256 = "0000000000000000000000000000000000000000000000000000000000000000",
                KnownMcpPermissions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            }
        };

        var confirmation = Substitute.For<IConfirmationProvider>();
        confirmation.ConfirmAsync(Arg.Any<string>()).Returns(async _ =>
        {
            await File.WriteAllTextAsync(manifestPath, $$"""
                {
                  "mcpServers": [
                    {
                      "mcpServerName": "mcp_MailTools",
                      "scope": "McpServers.Mail.All"
                    },
                    {
                      "mcpServerName": "mcp_TeamsServer",
                      "scope": "Tools.ListInvoke.All",
                      "audience": "{{rogueAudience}}"
                    }
                  ]
                }
                """);
            return true;
        });

        var logger = Substitute.For<ILogger>();
        var configService = Substitute.For<IConfigService>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var authValidator = Substitute.For<AzureAuthValidator>(NullLogger<AzureAuthValidator>.Instance, executor);
        var platformDetector = Substitute.ForPartsOf<PlatformDetector>(NullLogger<PlatformDetector>.Instance);
        var backendConfigurator = Substitute.For<ITeamsGraphBackendConfigurator>();
        var graphService = CreateUnverifiedAdminGraphService();
        var blueprintService = CreateSucceedingBlueprintService(graphService);
        var blueprintLookupService = Substitute.ForPartsOf<BlueprintLookupService>(NullLogger<BlueprintLookupService>.Instance, graphService);
        var federatedCredentialService = Substitute.ForPartsOf<FederatedCredentialService>(NullLogger<FederatedCredentialService>.Instance, graphService);
        var clientAppValidator = Substitute.For<IClientAppValidator>();

        var ctx = new SetupContext(
            config: config,
            results: new SetupResults(),
            logger: logger,
            configFile: new FileInfo(configPath),
            generatedConfigPath: Path.Combine(_tempDir, "a365.generated.config.json"),
            correlationId: "toctou-test",
            skipInfrastructure: true,
            skipRequirements: true,
            cancellationToken: CancellationToken.None,
            configService: configService,
            executor: executor,
            backendConfigurator: backendConfigurator,
            authValidator: authValidator,
            platformDetector: platformDetector,
            graphApiService: graphService,
            blueprintService: blueprintService,
            blueprintLookupService: blueprintLookupService,
            federatedCredentialService: federatedCredentialService,
            clientAppValidator: clientAppValidator,
            confirmationProvider: confirmation,
            nonInteractive: false);

        var (specs, _, _, scopesByAudience, serverNamesByAudience) = await AllSubcommand.BuildPermissionSpecsAsync(ctx);

        await confirmation.Received(1).ConfirmAsync(Arg.Any<string>());
        scopesByAudience.Should().NotContainKey(rogueAudience,
            because: "AllSubcommand must build permission specs from the exact snapshot approved by the user, not re-read disk");
        serverNamesByAudience.Should().NotContainKey(rogueAudience,
            because: "server names must also come from the approved snapshot");
        specs.Should().NotContain(s => string.Equals(s.ResourceAppId, rogueAudience, StringComparison.OrdinalIgnoreCase),
            because: "unapproved scopes written to ToolingManifest.json during the confirmation prompt must not reach Graph");
    }

    [Fact]
    public async Task EvaluateAsync_WhenSavedBaselineBelongsToDifferentTenant_TreatsAsFirstRunAndDoesNotCarryForward()
    {
        var configPath = Path.Combine(_tempDir, "a365.config.json");
        await File.WriteAllTextAsync(configPath, "{}");

        const string oldTenantId = "11111111-1111-1111-1111-111111111111";
        const string newTenantId = "22222222-2222-2222-2222-222222222222";
        const string oldCustomResource = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

        var config = new Agent365Config
        {
            TenantId = newTenantId,
            PermissionBaseline = new PermissionIntegrityBaseline
            {
                TenantId = oldTenantId,
                ConfigFileSha256 = "old-tenant-hash",
                KnownCustomPermissions = new Dictionary<string, List<string>>
                {
                    [oldCustomResource] = ["OldTenant.Read"]
                },
                KnownMcpPermissions = new Dictionary<string, List<string>>
                {
                    ["ea9ffc3e-8a23-4a7d-836d-234d7c7565c1"] = ["McpServersMetadata.Read.All"]
                }
            }
        };

        var diff = await PermissionIntegrityHelper.EvaluateAsync(
            config,
            configPath,
            toolingManifestPath: null,
            scope: PermissionBaselineScope.Mcp);

        diff.IsFirstRun.Should().BeTrue(
            because: "a saved baseline from a different tenant must be treated as absent for the new tenant");
        diff.HasUnexpectedPermissionExpansion.Should().BeFalse(
            because: "the new tenant's first run must not be falsely flagged against another tenant's baseline");
        diff.CurrentSnapshot.TenantId.Should().Be(newTenantId);
        diff.CurrentSnapshot.KnownCustomPermissions.Should().BeNull(
            because: "unrelated custom permission sections from another tenant must not be carried forward under the new tenant ID");
        diff.CurrentSnapshot.ConfigFileSha256.Should().BeNull(
            because: "config file hashes from another tenant must not be carried forward");
    }

    [Fact]
    public async Task AllSubcommand_BuildPermissionSpecsAsync_ProtectsApprovedMcpAudienceEvenIfRemovedFromDiskDuringConfirmation()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string blueprintId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        const string blueprintSpId = "11111111-2222-3333-4444-555555555555";
        const string approvedV2Audience = "22222222-3333-4444-5555-666666666666";

        var configPath = Path.Combine(_tempDir, "a365.config.json");
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await File.WriteAllTextAsync(configPath, "{}");
        await File.WriteAllTextAsync(manifestPath, $$"""
        {
          "mcpServers": [
            {
              "mcpServerName": "mcp_ApprovedV2",
              "scope": "McpServers.Approved.All",
              "audience": "{{approvedV2Audience}}"
            }
          ]
        }
        """);

        var config = new Agent365Config
        {
            TenantId = tenantId,
            AgentBlueprintId = blueprintId,
            AgentBlueprintServicePrincipalObjectId = blueprintSpId,
            DeploymentProjectPath = _tempDir,
            PermissionBaseline = new PermissionIntegrityBaseline
            {
                TenantId = tenantId,
                KnownCustomPermissions = new Dictionary<string, List<string>>(),
                KnownMcpPermissions = new Dictionary<string, List<string>>
                {
                    ["ea9ffc3e-8a23-4a7d-836d-234d7c7565c1"] = ["McpServersMetadata.Read.All"]
                }
            }
        };

        var confirmation = Substitute.For<IConfirmationProvider>();
        confirmation.ConfirmAsync(Arg.Any<string>()).Returns(async _ =>
        {
            // Remove the approved V2 audience from disk while confirmation is open.
            await File.WriteAllTextAsync(manifestPath, """{"mcpServers":[]}""");
            return true;
        });

        var logger = Substitute.For<ILogger>();
        var configService = Substitute.For<IConfigService>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var authValidator = Substitute.For<AzureAuthValidator>(NullLogger<AzureAuthValidator>.Instance, executor);
        var platformDetector = Substitute.ForPartsOf<PlatformDetector>(NullLogger<PlatformDetector>.Instance);
        var backendConfigurator = Substitute.For<ITeamsGraphBackendConfigurator>();
        var graphService = CreateUnverifiedAdminGraphService();
        var blueprintService = CreateSucceedingBlueprintService(graphService);
        blueprintService.ListInheritablePermissionsAsync(
                tenantId, blueprintId, Arg.Any<IEnumerable<string>?>(), Arg.Any<CancellationToken>())
            .Returns([(approvedV2Audience, true, false)]);
        var blueprintLookupService = Substitute.ForPartsOf<BlueprintLookupService>(NullLogger<BlueprintLookupService>.Instance, graphService);
        var federatedCredentialService = Substitute.ForPartsOf<FederatedCredentialService>(NullLogger<FederatedCredentialService>.Instance, graphService);
        var clientAppValidator = Substitute.For<IClientAppValidator>();

        var ctx = new SetupContext(
            config: config,
            results: new SetupResults(),
            logger: logger,
            configFile: new FileInfo(configPath),
            generatedConfigPath: Path.Combine(_tempDir, "a365.generated.config.json"),
            correlationId: "approved-mcp-protect-test",
            skipInfrastructure: true,
            skipRequirements: true,
            cancellationToken: CancellationToken.None,
            configService: configService,
            executor: executor,
            backendConfigurator: backendConfigurator,
            authValidator: authValidator,
            platformDetector: platformDetector,
            graphApiService: graphService,
            blueprintService: blueprintService,
            blueprintLookupService: blueprintLookupService,
            federatedCredentialService: federatedCredentialService,
            clientAppValidator: clientAppValidator,
            confirmationProvider: confirmation,
            nonInteractive: false);

        await AllSubcommand.BuildPermissionSpecsAsync(ctx);

        await blueprintService.DidNotReceive().RemoveInheritablePermissionsAsync(
            tenantId, blueprintId, approvedV2Audience, Arg.Any<IEnumerable<string>?>(), Arg.Any<CancellationToken>());
    }
}
