// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.CommandLine;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Agents.A365.DevTools.Cli.Commands;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Requirements;
using NSubstitute;
using Xunit;
using Microsoft.Agents.A365.DevTools.Cli.Tests.Services;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Commands;

[Collection("ConsoleOutput")]
public class CleanupCommandTests
{
    private readonly ILogger<CleanupCommand> _mockLogger;
    private readonly IConfigService _mockConfigService;
    private readonly ITeamsGraphBackendConfigurator _mockBackendConfigurator;
    private readonly CommandExecutor _mockExecutor;
    private readonly GraphApiService _graphApiService;
    private readonly AgentBlueprintService _agentBlueprintService;
    private readonly FederatedCredentialService _federatedCredentialService;
    private readonly IMicrosoftGraphTokenProvider _mockTokenProvider;
    private readonly IConfirmationProvider _mockConfirmationProvider;
    private readonly IPrerequisiteRunner _mockPrerequisiteRunner;
    private readonly AzureAuthValidator _mockAuthValidator;

    public CleanupCommandTests()
    {
        _mockLogger = Substitute.For<ILogger<CleanupCommand>>();
        _mockConfigService = Substitute.For<IConfigService>();
        
        var mockExecutorLogger = Substitute.For<ILogger<CommandExecutor>>();
        // Full mock — ForPartsOf would fall through to real CommandExecutor.ExecuteAsync and spawn real processes
        _mockExecutor = Substitute.For<CommandExecutor>(mockExecutorLogger);

        // Default executor behavior for tests: return success for any external command to avoid launching real CLI tools
        _mockExecutor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new Microsoft.Agents.A365.DevTools.Cli.Services.CommandResult { ExitCode = 0, StandardOutput = string.Empty, StandardError = string.Empty }));
        _mockBackendConfigurator = Substitute.For<ITeamsGraphBackendConfigurator>();
        
        // Create a mock token provider for GraphApiService
        _mockTokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        
        // Configure token provider to return a test token
        _mockTokenProvider.GetMgGraphAccessTokenAsync(
            Arg.Any<string>(),
            Arg.Any<IEnumerable<string>>(),
            Arg.Any<bool>(),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<string?>())
            .Returns("test-token");
        
        // Create a real GraphApiService instance with mocked dependencies.
        // Pass a no-op loginHintResolver to prevent AzCliHelper.ResolveLoginHintAsync from spawning
        // a real "az account show" process during test setup.
        // Pass a TestHttpMessageHandler (returns 404 when queue empty) instead of null to avoid
        // real HTTPS calls to graph.microsoft.com — the handler returns immediately, no network needed.
        var mockAuthService = Substitute.For<IAuthenticationService>();
        mockAuthService.GetAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(Task.FromResult("test-token"));

        var mockGraphLogger = Substitute.For<ILogger<GraphApiService>>();
        _graphApiService = new GraphApiService(mockGraphLogger, _mockExecutor, mockAuthService, new TestHttpMessageHandler(), _mockTokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null));
        
        // Create AgentBlueprintService wrapping GraphApiService
        var mockBlueprintLogger = Substitute.For<ILogger<AgentBlueprintService>>();
        _agentBlueprintService = new AgentBlueprintService(mockBlueprintLogger, _graphApiService);
        
        // Create FederatedCredentialService wrapping GraphApiService
        var mockFicLogger = Substitute.For<ILogger<FederatedCredentialService>>();
        _federatedCredentialService = new FederatedCredentialService(mockFicLogger, _graphApiService);
        
        // Mock confirmation provider - default to confirming (for most tests)
        _mockConfirmationProvider = Substitute.For<IConfirmationProvider>();
        _mockConfirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(true);
        _mockConfirmationProvider.ConfirmWithTypedResponseAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        _mockPrerequisiteRunner = Substitute.For<IPrerequisiteRunner>();
        _mockPrerequisiteRunner.RunAsync(
                Arg.Any<IEnumerable<IRequirementCheck>>(),
                Arg.Any<Agent365Config>(),
                Arg.Any<ILogger>(),
                Arg.Any<CancellationToken>())
            .Returns(true);
        // Full mock — both virtual methods (ValidateAuthenticationAsync, GetAppServiceTokenAsync) are
        // always stubbed by callers, so ForPartsOf would only add risk of real auth code running.
        _mockAuthValidator = Substitute.For<AzureAuthValidator>(NullLogger<AzureAuthValidator>.Instance, _mockExecutor);
    }

    [Fact(Skip = "Test requires interactive confirmation - cleanup commands now enforce user confirmation instead of --force")]
    public async Task CleanupAzure_WithValidConfig_ShouldExecuteResourceDeleteCommands()
    {
        // Arrange
        var config = CreateValidConfig();
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup", "azure" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert
        Assert.Equal(0, result);
        
        // Azure resource deletion has been removed - no commands to verify
    }

    [Fact]
    public async Task CleanupInstance_WithValidConfig_ShouldReturnSuccess()
    {
        // Arrange
        var config = CreateValidConfig();
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        _mockBackendConfigurator.ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));
        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup", "instance" };

        var originalIn = Console.In;
        try
        {
            // Provide confirmation input in case the command prompts for it
            // Some implementations may prompt multiple times; provide multiple affirmative lines to be safe
            Console.SetIn(new StringReader("y\ny\n"));

            // Act
            var result = await command.InvokeAsync(args);

            // Assert
            Assert.Equal(0, result); // Should succeed
            // Test behavior: Instance cleanup currently succeeds (placeholder implementation)
            // When actual cleanup is implemented, this test can be enhanced
        }
        finally
        {
            Console.SetIn(originalIn);
        }
    }

    [Fact]
    public async Task CleanupInstance_WithNonGuidAgenticUserId_DoesNotRunAzAndFails()
    {
        var config = CreateValidConfig();
        config.AgenticUserId = "00000000-0000-0000-0000-000000000000 & other";
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);

        var originalIn = Console.In;
        try
        {
            Console.SetIn(new StringReader("y\ny\n"));

            var result = await command.InvokeAsync(new[] { "cleanup", "instance" });

            result.Should().Be(1, because: "a non-GUID agenticUserId must fail cleanup instead of being passed to az");
            await _mockExecutor.DidNotReceive().ExecuteAsync(
                Arg.Any<string>(),
                Arg.Is<string>(a => a.Contains("ad user delete")),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            Console.SetIn(originalIn);
        }
    }

    [Fact(Skip = "Test requires interactive confirmation - cleanup commands now enforce user confirmation instead of --force")]
    public async Task Cleanup_WithoutSubcommand_ShouldExecuteCompleteCleanup()
    {
        // Arrange
        var config = CreateValidConfig();
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert
        Assert.Equal(0, result); // Should succeed

        // Test behavior: Default cleanup (without subcommand) performs complete cleanup
        // Verify blueprint deletion
        await _mockExecutor.Received().ExecuteAsync(
            "az",
            Arg.Is<string>(args => args.Contains("ad app delete") && args.Contains(config.AgentBlueprintId!)),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        
        // Azure resource deletion has been removed
    }

    [Fact(Skip = "Test requires interactive confirmation - cleanup commands now enforce user confirmation instead of --force")]
    public async Task CleanupAzure_WithMissingWebAppName_ShouldStillExecuteCommand()
    {
        // Arrange
        var config = CreateConfigWithMissingWebApp(); // Create config without web app name
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup", "azure" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert
        Assert.Equal(0, result);
        
        // Azure resource deletion has been removed
    }

    [Fact]
    public async Task CleanupCommand_WithInvalidConfigFile_ShouldReturnError()
    {
        // Arrange
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromException<Agent365Config>(new FileNotFoundException("Config not found")));

        _mockBackendConfigurator.ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false));

        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup", "azure" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert
        // Config load failure returns exit code 1: LoadConfigAsync catches the exception and
        // returns null, then the azure cleanup handler explicitly exits with code 1 on null config.
        Assert.Equal(1, result);
        
        // Verify no Azure CLI commands are executed when config loading fails
        await _mockExecutor.DidNotReceive().ExecuteAsync(
            "az", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CleanupAzure_WhenConfigFileNotFound_ShouldReturnExitCode2()
    {
        // Arrange — ConfigFileNotFoundException.ExitCode is 2 (configuration error).
        // Scripts checking $LASTEXITCODE must distinguish missing config (2) from general errors (1).
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromException<Agent365Config>(new ConfigFileNotFoundException()));

        _mockBackendConfigurator.ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false));

        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup", "azure" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert
        result.Should().Be(2,
            because: "ConfigFileNotFoundException propagates with ExitCode=2; the outer catch sets context.ExitCode = ex.ExitCode");
    }

    [Fact]
    public void CleanupCommand_ShouldHaveCorrectSubcommands()
    {
        // Arrange & Act
        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);

        // Assert - Verify command structure (what users see)
        Assert.Equal("cleanup", command.Name);
        Assert.Contains("ALL resources", command.Description); // Updated description for default-to-complete pattern
        
        // Verify selective cleanup subcommands exist
        var subcommandNames = command.Subcommands.Select(sc => sc.Name).ToList();
        Assert.Contains("blueprint", subcommandNames);
        Assert.Contains("azure", subcommandNames);
        Assert.Contains("instance", subcommandNames);
        
        // Note: "all" subcommand removed - default cleanup (no subcommand) now performs complete cleanup
    }

    [Fact]
    public void CleanupCommand_ShouldHaveDefaultHandlerOptions()
    {
        // Arrange & Act
        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);

        // Assert - Verify parent command does not expose removed options
        var optionNames = command.Options.Select(opt => opt.Name).ToList();
        // Force option has been removed to enforce interactive confirmation
        Assert.DoesNotContain("force", optionNames);
    }

    [Fact]
    public void CleanupSubcommands_ShouldHaveRequiredOptions()
    {
        // Arrange & Act
        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var blueprintCommand = command.Subcommands.First(sc => sc.Name == "blueprint");

        // Assert - Verify user-facing options
        var optionNames = blueprintCommand.Options.Select(opt => opt.Name).ToList();
        // Force option has been removed to enforce interactive confirmation
        Assert.DoesNotContain("force", optionNames);
    }

    [Fact]
    public async Task CleanupBlueprint_WithValidConfig_ShouldReturnSuccess()
    {
        // Arrange -- provide directory object ID because blueprint deletion requires a resolved object ID when Graph is unavailable.
        var config = CreateValidConfig();
        config.AgentBlueprintObjectId = "99999999-2222-3333-4444-555555555555";
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        _mockBackendConfigurator.ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _mockConfirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(true);

        var stubbedBlueprintService = CreateStubbedBlueprintService();
        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, stubbedBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup", "blueprint" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert
        result.Should().Be(0);
    }

    private AgentBlueprintService CreateStubbedBlueprintService(
        IReadOnlyList<AgentInstanceInfo>? instances = null,
        bool deleteUserResult = true,
        bool deleteIdentityResult = true,
        bool deleteBlueprintResult = true)
    {
        var mockBlueprintLogger = Substitute.For<ILogger<AgentBlueprintService>>();
        var spyService = Substitute.ForPartsOf<AgentBlueprintService>(mockBlueprintLogger, _graphApiService);

        spyService.GetAgentInstancesForBlueprintAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(instances ?? (IReadOnlyList<AgentInstanceInfo>)Array.Empty<AgentInstanceInfo>());

        spyService.DeleteAgentUserAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(deleteUserResult);

        spyService.DeleteAgentIdentityAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(deleteIdentityResult);

        spyService.DeleteAgentBlueprintAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(deleteBlueprintResult);

        return spyService;
    }

    /// <summary>
    /// Verifies that blueprint cleanup deletes agent instances before deleting the blueprint.
    /// Instance deletion order: agentic user first, then identity SP, then blueprint.
    /// </summary>
    [Fact]
    public async Task CleanupBlueprint_WithInstances_DeletesInstancesBeforeBlueprint()
    {
        // Arrange -- provide directory object ID because blueprint deletion never substitutes an unresolved appId.
        const string expectedBlueprintObjectId = "99999999-2222-3333-4444-555555555555";
        var config = CreateValidConfig();
        config.AgentBlueprintObjectId = expectedBlueprintObjectId;
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        _mockBackendConfigurator.ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var instances = new List<AgentInstanceInfo>
        {
            new() { IdentitySpId = "sp-id-1", DisplayName = "Instance A", AgentUserId = "user-id-1" }
        };
        var spyService = CreateStubbedBlueprintService(instances: instances);

        _mockConfirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(true);

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup", "blueprint" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert
        result.Should().Be(0);

        await spyService.Received(1).DeleteAgentUserAsync(
            config.TenantId, "user-id-1", Arg.Any<CancellationToken>());

        await spyService.Received(1).DeleteAgentIdentityAsync(
            config.TenantId, "sp-id-1", Arg.Any<CancellationToken>());

        await spyService.Received(1).DeleteAgentBlueprintAsync(
            config.TenantId, expectedBlueprintObjectId, Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies that blueprint cleanup with no DW instances still deletes agent identity
    /// when AgenticAppId is present (data-driven cleanup — no IsNonDwBlueprint flag required).
    /// </summary>
    [Fact]
    public async Task CleanupBlueprint_WithNoInstances_ProceedsAsNormal()
    {
        // Arrange -- model a blueprint with no configured agentic user and provide directory object ID when Graph is unavailable.
        const string expectedBlueprintObjectId = "99999999-2222-3333-4444-555555555555";
        var config = CreateValidConfig();
        config.AgentBlueprintObjectId = expectedBlueprintObjectId;
        config.AgenticUserId = null;
        var expectedIdentityId = config.AgenticAppId!;
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        _mockBackendConfigurator.ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var spyService = CreateStubbedBlueprintService(instances: Array.Empty<AgentInstanceInfo>());

        _mockConfirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(true);

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup", "blueprint" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert
        result.Should().Be(0);

        // No DW agentic users to delete (no instances)
        await spyService.DidNotReceive().DeleteAgentUserAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        // Requirement: CleanupCommand must always delete the agent identity when AgenticAppId is present,
        // regardless of DW/non-DW path — deletion is data-driven (config presence), not flag-based.
        // Previously this test asserted DidNotReceive; the requirement changed when the non-DW blueprint
        // path was added and identity deletion was unified across both paths.
        await spyService.Received(1).DeleteAgentIdentityAsync(
            config.TenantId, expectedIdentityId, Arg.Any<CancellationToken>());

        await spyService.Received(1).DeleteAgentBlueprintAsync(
            config.TenantId, expectedBlueprintObjectId, Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies that when an instance deletion fails, a warning is emitted and the
    /// blueprint is still deleted (warn-and-continue behaviour).
    /// </summary>
    [Fact]
    public async Task CleanupBlueprint_InstanceDeletionFails_WarnsAndContinuesToBlueprint()
    {
        // Arrange -- provide directory object ID because blueprint deletion requires a resolved object ID when Graph is unavailable.
        const string expectedBlueprintObjectId = "99999999-2222-3333-4444-555555555555";
        var config = CreateValidConfig();
        config.AgentBlueprintObjectId = expectedBlueprintObjectId;
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        _mockBackendConfigurator.ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var instances = new List<AgentInstanceInfo>
        {
            new() { IdentitySpId = "sp-id-1", DisplayName = "Instance A", AgentUserId = "user-id-1" }
        };
        var spyService = CreateStubbedBlueprintService(
            instances: instances,
            deleteUserResult: false,
            deleteIdentityResult: true,
            deleteBlueprintResult: true);

        _mockConfirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(true);

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup", "blueprint" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert -- blueprint deletion warns and continues, but failed child user deletion
        // leaves an orphaned resource and must return exit code 1 (Rule 4).
        // Requirement change: previously asserted exit 0; updated so failed child deletions fail CI/scripts.
        result.Should().Be(1,
            because: "failed child agentic user deletion leaves an orphaned resource in Entra ID and must return a non-zero exit code");

        // Blueprint is still deleted despite the instance failure
        await spyService.Received(1).DeleteAgentBlueprintAsync(
            config.TenantId, expectedBlueprintObjectId, Arg.Any<CancellationToken>());

        // Verify a warning was logged about the failed agentic user deletion
        _mockLogger.Received().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("Failed to delete agentic user") && o.ToString()!.Contains("user-id-1")),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());

        // Verify the orphan summary warning was emitted for the failed resource
        _mockLogger.Received().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("Orphaned agentic user") && o.ToString()!.Contains("user-id-1")),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    /// <summary>
    /// Verifies that when instances are deleted successfully but the blueprint deletion fails,
    /// a warning is logged about the incomplete cleanup state.
    /// </summary>
    [Fact]
    public async Task CleanupBlueprint_WhenBlueprintDeletionFailsWithInstances_LogsWarning()
    {
        // Arrange -- provide directory object ID because blueprint deletion requires a resolved object ID when Graph is unavailable.
        const string expectedBlueprintObjectId = "99999999-2222-3333-4444-555555555555";
        var config = CreateValidConfig();
        config.AgentBlueprintObjectId = expectedBlueprintObjectId;
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        _mockBackendConfigurator.ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var instances = new List<AgentInstanceInfo>
        {
            new() { IdentitySpId = "sp-id-1", DisplayName = "Instance A", AgentUserId = "user-id-1" }
        };
        var spyService = CreateStubbedBlueprintService(
            instances: instances,
            deleteUserResult: true,
            deleteIdentityResult: true,
            deleteBlueprintResult: false);

        _mockConfirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(true);

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup", "blueprint" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert - Rule 4 requires non-zero exit code when mandatory blueprint deletion fails.
        result.Should().Be(1,
            because: "mandatory blueprint deletion failed and the blueprint still exists in Entra ID");

        await spyService.Received(1).DeleteAgentUserAsync(
            config.TenantId, "user-id-1", Arg.Any<CancellationToken>());

        await spyService.Received(1).DeleteAgentIdentityAsync(
            config.TenantId, "sp-id-1", Arg.Any<CancellationToken>());

        await spyService.Received(1).DeleteAgentBlueprintAsync(
            config.TenantId, expectedBlueprintObjectId, Arg.Any<CancellationToken>());

        // Verify that a warning was logged about the blueprint deletion failure
        _mockLogger.Received().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("Blueprint deletion failed. The blueprint still exists in Entra ID.")),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());

        // Verify that the retry guidance message is also logged
        _mockLogger.Received().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("All agent instances were deleted. Retry 'a365 cleanup blueprint'")),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    private static Agent365Config CreateValidConfig()
    {
        return new Agent365Config
        {
            TenantId = "12345678-1234-1234-1234-123456789012",
            MessagingEndpoint = "https://test-bot.example.com/api/messages",
            // Locally read blueprint/agent IDs must be valid GUIDs before Graph deletion.
            AgentBlueprintId = "11111111-2222-3333-4444-555555555555",
            AgenticAppId = "37fc1c47-5eda-46ca-93b2-76baba49e605",
            AgenticUserId = "6a0f6b0e-5d1c-4c0e-9a3b-2f7d8e9c1b42",
            AgentDescription = "test-agent-description"
        };
    }

    private static Agent365Config CreateConfigWithMissingWebApp()
    {
        return new Agent365Config
        {
            TenantId = "test-tenant-id",
        };
    }

    /// <summary>
    /// Verifies that user must confirm cleanup operations.
    /// If user declines first confirmation, cleanup should abort without deleting anything.
    /// </summary>
    [Fact]
    public async Task Cleanup_WhenUserDeclinesInitialConfirmation_ShouldAbortWithoutDeletingAnything()
    {
        // Arrange
        var config = CreateValidConfig();
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        _mockBackendConfigurator.ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        
        // User declines the initial "Are you sure?" confirmation
        _mockConfirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(false);

        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert
        result.Should().Be(0); // Command completes successfully (just doesn't delete anything)
        
        // Verify NO delete operations were called - check bot configurator wasn't invoked
        await _mockBackendConfigurator.DidNotReceive().ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies that user must type "DELETE" to confirm cleanup.
    /// If user confirms but doesn't type "DELETE" exactly, cleanup should abort.
    /// </summary>
    [Fact]
    public async Task Cleanup_WhenUserConfirmsButDoesNotTypeDelete_ShouldAbortWithoutDeletingAnything()
    {
        // Arrange
        var config = CreateValidConfig();
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        
        // User confirms first prompt but declines the "Type DELETE" confirmation
        _mockConfirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(true);
        _mockConfirmationProvider.ConfirmWithTypedResponseAsync(Arg.Any<string>(), "DELETE").Returns(false);

        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert
        result.Should().Be(0);
        
        // Verify NO delete operations were called - check bot configurator wasn't invoked
        await _mockBackendConfigurator.DidNotReceive().ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies confirmation provider is called with correct prompts.
    /// This ensures the user-facing prompts remain consistent.
    /// </summary>
    [Fact]
    public async Task Cleanup_ShouldCallConfirmationProviderWithCorrectPrompts()
    {
        // Arrange
        var config = CreateValidConfig();
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        // First confirmation passes, typed confirmation fails — command aborts after both prompts
        // without running the Azure deletion loop. Explicit stubs make intent clear regardless
        // of constructor defaults.
        _mockConfirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(true);
        _mockConfirmationProvider.ConfirmWithTypedResponseAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(false);

        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup" };

        // Act
        await command.InvokeAsync(args);

        // Assert — both prompts were shown with the correct text
        await _mockConfirmationProvider.Received(1).ConfirmAsync(Arg.Is<string>(s => s.Contains("DELETE ALL resources")));
        await _mockConfirmationProvider.Received(1).ConfirmWithTypedResponseAsync(Arg.Is<string>(s => s.Contains("Type 'DELETE'")), "DELETE");

        // Assert — abort path taken: no deletion should have started after the typed confirmation failed
        await _mockBackendConfigurator.DidNotReceive().ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies that cleanup command properly injects IConfirmationProvider.
    /// If this test fails after refactoring, it means the DI registration was broken.
    /// </summary>
    [Fact]
    public void CleanupCommand_ShouldAcceptConfirmationProviderParameter()
    {
        // Act & Assert - Should not throw
        var command = CleanupCommand.CreateCommand(
            _mockLogger,
            _mockConfigService,
            _mockBackendConfigurator,
            _mockExecutor,
            _agentBlueprintService,
            _mockConfirmationProvider,
            _federatedCredentialService,
            _mockAuthValidator);

        command.Should().NotBeNull();
        command.Name.Should().Be("cleanup");
    }

    /// <summary>
    /// Verifies that blueprint cleanup command has the --endpoint-only option.
    /// </summary>
    [Fact]
    public void CleanupBlueprint_ShouldHaveEndpointOnlyOption()
    {
        // Arrange & Act
        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var blueprintCommand = command.Subcommands.First(sc => sc.Name == "blueprint");

        // Assert
        var optionNames = blueprintCommand.Options.Select(opt => opt.Name).ToList();
        Assert.Contains("endpoint-only", optionNames);
    }

    /// <summary>
    /// Verifies that blueprint cleanup with --endpoint-only flag only deletes the messaging endpoint
    /// and preserves the blueprint application.
    /// </summary>
    [Fact]
    public async Task CleanupBlueprint_WithEndpointOnly_ShouldOnlyDeleteMessagingEndpoint()
    {
        // Arrange
        var config = CreateValidConfig();
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        _mockBackendConfigurator.ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        // --m365 is required to opt in to Teams Graph backend configuration clearing.
        var args = new[] { "cleanup", "blueprint", "--endpoint-only", "--m365" };

        // Simulate user confirmation with y
        var originalIn = Console.In;
        try
        {
            using var stringReader = new StringReader("y\n");
            Console.SetIn(stringReader);

            // Act
            var result = await command.InvokeAsync(args);

            // Assert
            Assert.Equal(0, result);

            // Verify endpoint deletion was called
            await _mockBackendConfigurator.Received(1).ClearBackendConfigurationAsync(config.AgentBlueprintId!, Arg.Any<string?>(), Arg.Any<CancellationToken>());

            // Verify blueprint deletion was NOT called (no az ad app delete command)
            await _mockExecutor.DidNotReceive().ExecuteAsync(
                "az",
                Arg.Is<string>(cmdArgs => cmdArgs.Contains("ad app delete")),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            Console.SetIn(originalIn);
        }
    }

    /// <summary>
    /// Verifies that blueprint cleanup with --endpoint-only flag shows appropriate error
    /// when blueprint ID is missing. The validation check happens before the user prompt,
    /// so no console input is needed.
    /// </summary>
    [Fact]
    public async Task CleanupBlueprint_WithEndpointOnlyAndNoBlueprintId_ShouldLogError()
    {
        // Arrange - locally read IDs must be valid GUIDs so this test exercises missing blueprint ID.
        var config = new Agent365Config
        {
            TenantId = "12345678-1234-1234-1234-123456789012",
            AgenticAppId = "37fc1c47-5eda-46ca-93b2-76baba49e605",
            AgenticUserId = "6a0f6b0e-5d1c-4c0e-9a3b-2f7d8e9c1b42",
            AgentDescription = "test-agent-description"
            // No AgentBlueprintId set
        };
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup", "blueprint", "--endpoint-only", "--m365" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert - Requirement change: previously asserted exit 0; Rule 4 requires non-zero exit on configuration error.
        result.Should().Be(1,
            because: "missing blueprint ID prevents --endpoint-only from deleting anything and must return exit code 1");

        // Verify no deletion operations were called (because blueprint ID is missing)
        await _mockBackendConfigurator.DidNotReceive().ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    // Note: two previously existing tests were deleted as part of the ABS-to-TeamsGraph
    // migration because the guards they exercised were removed from the cleanup path:
    //   - CleanupBlueprint_WithEndpointOnlyAndNoBotName_ShouldLogInfo — BotName is no longer
    //     required; Teams Graph is keyed purely by Agent Blueprint ID.
    //   - CleanupBlueprint_WithEndpointOnlyAndMissingLocation_ShouldNotCallApiAndLogError —
    //     Location is only meaningful for ABS endpoint provisioning, which no longer applies.

    /// <summary>
    /// Verifies that blueprint cleanup with --endpoint-only flag handles API exceptions gracefully.
    /// When ClearBackendConfigurationAsync throws an exception, it should be caught and logged.
    /// </summary>
    [Fact]
    public async Task CleanupBlueprint_WithEndpointOnlyAndApiException_ShouldHandleGracefully()
    {
        // Arrange
        var config = CreateValidConfig();
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        _mockBackendConfigurator.ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new InvalidOperationException("API connection failed")));

        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        // --m365 is required to opt in to Teams Graph backend configuration clearing.
        var args = new[] { "cleanup", "blueprint", "--endpoint-only", "--m365" };

        var originalIn = Console.In;
        try
        {
            using var stringReader = new StringReader("y\n");
            Console.SetIn(stringReader);

            // Act
            var result = await command.InvokeAsync(args);

            // Assert
            // Command completes (exception is caught) but must signal failure via non-zero exit code
            // so scripts and CI can detect the error.
            Assert.Equal(1, result);

            // Verify deletion was attempted
            await _mockBackendConfigurator.Received(1).ClearBackendConfigurationAsync(config.AgentBlueprintId!, Arg.Any<string?>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            Console.SetIn(originalIn);
        }
    }

    /// <summary>
    /// Verifies that blueprint cleanup with --endpoint-only flag handles whitespace-only blueprint ID.
    /// Complements CleanupBlueprint_WithEndpointOnlyAndNoBlueprintId_ShouldLogError by testing whitespace
    /// edge case, validating that IsNullOrWhiteSpace correctly rejects whitespace-only strings.
    /// The validation check happens before the user prompt, so no console input is needed.
    /// </summary>
    [Fact]
    public async Task CleanupBlueprint_WithEndpointOnlyAndWhitespaceBlueprint_ShouldLogError()
    {
        // Arrange - locally read IDs must be valid GUIDs so this test exercises whitespace blueprint ID.
        var config = new Agent365Config
        {
            TenantId = "12345678-1234-1234-1234-123456789012",
            AgentBlueprintId = "   ", // Whitespace-only blueprint ID
            AgenticAppId = "37fc1c47-5eda-46ca-93b2-76baba49e605",
            AgenticUserId = "6a0f6b0e-5d1c-4c0e-9a3b-2f7d8e9c1b42",
            AgentDescription = "test-agent-description"
        };
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup", "blueprint", "--endpoint-only", "--m365" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert - Requirement change: previously asserted exit 0; Rule 4 requires non-zero exit on invalid/missing blueprint ID.
        result.Should().Be(1,
            because: "whitespace-only blueprint ID is invalid for --endpoint-only and must return exit code 1");

        // Verify no deletion operations were called since blueprint ID is invalid
        await _mockBackendConfigurator.DidNotReceive().ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies that blueprint cleanup with --endpoint-only flag handles invalid user input.
    /// When user enters something other than y/yes/n/no, cleanup should be cancelled.
    /// </summary>
    [Fact]
    public async Task CleanupBlueprint_WithEndpointOnlyAndInvalidInput_ShouldCancelCleanup()
    {
        // Arrange
        var config = CreateValidConfig();
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        _mockBackendConfigurator.ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup", "blueprint", "--endpoint-only", "--m365" };

        var originalIn = Console.In;
        try
        {
            // User enters invalid input like "maybe" or "123"
            using var stringReader = new StringReader("maybe\n");
            Console.SetIn(stringReader);

            // Act
            var result = await command.InvokeAsync(args);

            // Assert
            Assert.Equal(0, result);

            // Verify NO deletion was called because invalid input should cancel
            await _mockBackendConfigurator.DidNotReceive().ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            Console.SetIn(originalIn);
        }
    }

    /// <summary>
    /// Verifies that blueprint cleanup with --endpoint-only flag handles 'n' (no) response.
    /// When user explicitly declines, cleanup should be cancelled.
    /// </summary>
    [Fact]
    public async Task CleanupBlueprint_WithEndpointOnlyAndNoResponse_ShouldCancelCleanup()
    {
        // Arrange
        var config = CreateValidConfig();
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        _mockBackendConfigurator.ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup", "blueprint", "--endpoint-only", "--m365" };

        var originalIn = Console.In;
        try
        {
            // User enters 'n' to decline
            using var stringReader = new StringReader("n\n");
            Console.SetIn(stringReader);

            // Act
            var result = await command.InvokeAsync(args);

            // Assert
            Assert.Equal(0, result);
            
            // Verify NO deletion was called because user declined
            await _mockBackendConfigurator.DidNotReceive().ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            Console.SetIn(originalIn);
        }
    }

    /// <summary>
    /// Verifies the Entra-discovery fallback in ExecuteAllCleanupAsync:
    /// when AgenticAppId is absent from config, linked SPs are discovered via
    /// GetAgentInstancesForBlueprintAsync and deleted. This covers the bug where
    /// 'a365 cleanup' without '--agent-name' silently skipped agent identity deletion
    /// because AgenticAppId was not populated in config.
    /// </summary>
    [Fact]
    public async Task ExecuteAllCleanup_WhenAgenticAppIdEmpty_DeletesLinkedSpDiscoveredFromEntra()
    {
        // Arrange - blueprint/SP IDs must be valid GUIDs.
        var config = new Agent365Config
        {
            TenantId = "12345678-1234-1234-1234-123456789012",
            AgentBlueprintId = "11111111-2222-3333-4444-555555555555",
            AgenticAppId = null  // Not in config — Entra discovery path must pick it up
        };
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        const string entraSpId = "aaaa1111-2222-3333-4444-555555555555";
        var linkedInstance = new AgentInstanceInfo { IdentitySpId = entraSpId, DisplayName = "Entra SP" };
        var stubbedBlueprintService = CreateStubbedBlueprintService(
            instances: new List<AgentInstanceInfo> { linkedInstance },
            deleteIdentityResult: true,
            deleteBlueprintResult: true);

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, stubbedBlueprintService, _mockConfirmationProvider, _federatedCredentialService,
            _mockAuthValidator, graphApiService: _graphApiService);
        var args = new[] { "cleanup" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert
        result.Should().Be(0);
        // Requirement: when AgenticAppId is absent from config, the Entra-discovery path must locate
        // and delete linked identity SPs — previously they were silently skipped.
        await stubbedBlueprintService.Received(1).DeleteAgentIdentityAsync(
            config.TenantId, entraSpId, Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies that when the same SP appears in both config.AgenticAppId and the Entra query
    /// result, DeleteAgentIdentityAsync is called only once — the deletedIdentityIds HashSet
    /// deduplicates it to prevent double-delete.
    /// </summary>
    [Fact]
    public async Task ExecuteAllCleanup_WhenSpInBothConfigAndEntra_DeletesIdentityOnlyOnce()
    {
        // Arrange - blueprint/SP IDs must be valid GUIDs.
        const string configSpId = "bbbb1111-2222-3333-4444-555555555555";
        var config = new Agent365Config
        {
            TenantId = "12345678-1234-1234-1234-123456789012",
            AgentBlueprintId = "11111111-2222-3333-4444-555555555555",
            AgenticAppId = configSpId  // Same ID as Entra result below
        };
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        // Entra returns the same SP that is already in config — dedup must prevent double-delete.
        var linkedInstance = new AgentInstanceInfo { IdentitySpId = configSpId, DisplayName = "Config SP" };
        var stubbedBlueprintService = CreateStubbedBlueprintService(
            instances: new List<AgentInstanceInfo> { linkedInstance },
            deleteIdentityResult: true,
            deleteBlueprintResult: true);

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, stubbedBlueprintService, _mockConfirmationProvider, _federatedCredentialService,
            _mockAuthValidator, graphApiService: _graphApiService);
        var args = new[] { "cleanup" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert
        result.Should().Be(0);
        // Requirement: deletedIdentityIds dedup must prevent double-deletes when the same SP appears
        // in both config.AgenticAppId and GetAgentInstancesForBlueprintAsync results.
        await stubbedBlueprintService.Received(1).DeleteAgentIdentityAsync(
            config.TenantId, configSpId, Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies that when GetAgentInstancesForBlueprintAsync throws, cleanup records a failure
    /// and returns exit code 1 so local config is preserved and operators know linked identities
    /// could not be verified.
    /// </summary>
    [Fact]
    public async Task ExecuteAllCleanup_WhenEntraQueryThrows_Exits1SoLocalConfigIsPreserved()
    {
        // Arrange - blueprint ID must be a valid GUID.
        var config = new Agent365Config
        {
            TenantId = "12345678-1234-1234-1234-123456789012",
            AgentBlueprintId = "11111111-2222-3333-4444-555555555555",
            AgenticAppId = null
        };
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        // Build stub manually so the query can be configured to throw.
        var mockBlueprintLogger = Substitute.For<ILogger<AgentBlueprintService>>();
        var stubbedBlueprintService = Substitute.ForPartsOf<AgentBlueprintService>(mockBlueprintLogger, _graphApiService);
        stubbedBlueprintService.GetAgentInstancesForBlueprintAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<AgentInstanceInfo>>(
                new InvalidOperationException("Simulated Entra query failure")));
        stubbedBlueprintService.DeleteAgentIdentityAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);
        stubbedBlueprintService.DeleteAgentBlueprintAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, stubbedBlueprintService, _mockConfirmationProvider, _federatedCredentialService,
            _mockAuthValidator, graphApiService: _graphApiService);
        var args = new[] { "cleanup" };

        // Act
        var result = await command.InvokeAsync(args);

        // Assert - Requirement change: previously asserted exit 0; failing to list linked identities
        // must fail closed (exit 1) and preserve local config so potential orphans are not masked.
        result.Should().Be(1,
            because: "failing to query linked agent identities leaves unverified resources and must return exit code 1");
        // AgenticAppId was empty and Entra query threw -- no identity deletion should have occurred.
        await stubbedBlueprintService.DidNotReceive().DeleteAgentIdentityAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Verifies that blueprint cleanup with --endpoint-only flag handles empty input (just Enter).
    /// When user presses Enter without typing anything, cleanup should be cancelled (default is No).
    /// </summary>
    [Fact]
    public async Task CleanupBlueprint_WithEndpointOnlyAndEmptyInput_ShouldCancelCleanup()
    {
        // Arrange
        var config = CreateValidConfig();
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        _mockBackendConfigurator.ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var command = CleanupCommand.CreateCommand(_mockLogger, _mockConfigService, _mockBackendConfigurator, _mockExecutor, _agentBlueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);
        var args = new[] { "cleanup", "blueprint", "--endpoint-only", "--m365" };

        var originalIn = Console.In;
        try
        {
            // User just presses Enter (empty input)
            using var stringReader = new StringReader("\n");
            Console.SetIn(stringReader);

            // Act
            var result = await command.InvokeAsync(args);

            // Assert
            Assert.Equal(0, result);
            
            // Verify NO deletion was called because empty input defaults to cancel
            await _mockBackendConfigurator.DidNotReceive().ClearBackendConfigurationAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            Console.SetIn(originalIn);
        }
    }

    // -- --agent-name validation, uniqueness, ownership, and local ID guards --

    [Theory]
    [InlineData("cleanup", "")]
    [InlineData("cleanup", "   ")]
    [InlineData("cleanup", "agent\r\nname")]
    [InlineData("cleanup", "agent\0name")]
    [InlineData("cleanup blueprint", "agent\tname")]
    [InlineData("cleanup instance", "   ")]
    [InlineData("cleanup azure", "")]
    public async Task CleanupCommands_WithInvalidOrBlankAgentName_ReturnExitCode1(string subcommand, string badAgentName)
    {
        var resolver = Substitute.For<IBootstrapConfigResolver>();
        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, _agentBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, _graphApiService, resolver);

        var argv = subcommand.Split(' ').Concat(["--agent-name", badAgentName]).ToArray();
        var exitCode = await command.InvokeAsync(argv);

        exitCode.Should().Be(1,
            because: "empty, whitespace, or control-character --agent-name values must be rejected with exit code 1");
        await resolver.DidNotReceiveWithAnyArgs().ResolveAsync(default, default, default!, default, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cleanup_WithAgentName_WhenOwnershipIsNull_FailsClosedWithExitCode1(bool passYesFlag)
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string blueprintId = "11111111-2222-3333-4444-555555555555";
        var config = new Agent365Config
        {
            TenantId = tenantId,
            AgentBlueprintDisplayName = "Target Blueprint",
            AgentBlueprintId = blueprintId
        };

        var resolver = Substitute.For<IBootstrapConfigResolver>();
        resolver.ResolveAsync("Target", Arg.Any<string?>(), Arg.Any<FileInfo>(), isCleanupMode: true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Agent365Config?>(config));

        var mockGraph = Substitute.ForPartsOf<GraphApiService>(
            Substitute.For<ILogger<GraphApiService>>(),
            _mockExecutor,
            (Func<Task<string?>>)(() => Task.FromResult<string?>(null)));
        mockGraph.IsApplicationOwnerByAppIdAsync(tenantId, blueprintId, Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(Task.FromResult<bool?>(null));

        var spyBlueprintService = CreateStubbedBlueprintService();
        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, mockGraph, resolver);

        var argv = passYesFlag
            ? new[] { "cleanup", "--agent-name", "Target", "--yes" }
            : new[] { "cleanup", "--agent-name", "Target" };
        var exitCode = await command.InvokeAsync(argv);

        exitCode.Should().Be(1,
            because: "indeterminate (null) ownership checks must fail closed even when --yes is passed unless --skip-ownership-check is explicitly specified");
        await spyBlueprintService.DidNotReceive().DeleteAgentBlueprintAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cleanup_WithAgentName_WhenBlueprintObjectIdPresent_PassesExactOwnershipScopesToIsApplicationOwnerAsync()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string blueprintAppId = "11111111-2222-3333-4444-555555555555";
        const string blueprintObjectId = "99999999-2222-3333-4444-555555555555";
        var config = new Agent365Config
        {
            TenantId = tenantId,
            AgentBlueprintDisplayName = "Target Blueprint",
            AgentBlueprintId = blueprintAppId,
            AgentBlueprintObjectId = blueprintObjectId
        };

        var resolver = Substitute.For<IBootstrapConfigResolver>();
        resolver.ResolveAsync("Target", Arg.Any<string?>(), Arg.Any<FileInfo>(), isCleanupMode: true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Agent365Config?>(config));

        string[]? capturedScopes = null;
        var mockGraph = Substitute.ForPartsOf<GraphApiService>(
            Substitute.For<ILogger<GraphApiService>>(),
            _mockExecutor,
            (Func<Task<string?>>)(() => Task.FromResult<string?>(null)));
        mockGraph.IsApplicationOwnerAsync(
                tenantId,
                blueprintObjectId,
                userObjectId: null,
                Arg.Any<CancellationToken>(),
                Arg.Do<IEnumerable<string>?>(s => capturedScopes = s?.ToArray()))
            .Returns(Task.FromResult<bool?>(false));

        var spyBlueprintService = CreateStubbedBlueprintService();
        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, mockGraph, resolver);

        var exitCode = await command.InvokeAsync(["cleanup", "blueprint", "--agent-name", "Target", "--yes"]);

        exitCode.Should().Be(1);
        capturedScopes.Should().Equal(
            [Cli.Constants.AuthenticationConstants.ApplicationReadAllScope, Cli.Constants.AuthenticationConstants.UserReadScope],
            because: "the object-ID ownership branch must explicitly request Application.Read.All and User.Read instead of falling back to User.Read only");
    }

    [Fact]
    public async Task CleanupInstance_WithAgentName_EnforcesOwnershipCheckAndSupportsSkipFlag()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string blueprintId = "11111111-2222-3333-4444-555555555555";
        const string identitySpId = "37fc1c47-5eda-46ca-93b2-76baba49e605";
        var config = new Agent365Config
        {
            TenantId = tenantId,
            AgentBlueprintDisplayName = "Target Blueprint",
            AgentBlueprintId = blueprintId,
            AgenticAppId = identitySpId
        };

        var resolver = Substitute.For<IBootstrapConfigResolver>();
        resolver.ResolveAsync("Target", Arg.Any<string?>(), Arg.Any<FileInfo>(), isCleanupMode: true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Agent365Config?>(config));

        var mockGraph = Substitute.ForPartsOf<GraphApiService>(
            Substitute.For<ILogger<GraphApiService>>(),
            _mockExecutor,
            (Func<Task<string?>>)(() => Task.FromResult<string?>(null)));
        mockGraph.IsApplicationOwnerByAppIdAsync(tenantId, blueprintId, Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(Task.FromResult<bool?>(null));

        var spyBlueprintService = CreateStubbedBlueprintService();
        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, mockGraph, resolver);

        var blockedExit = await command.InvokeAsync(["cleanup", "instance", "--agent-name", "Target", "--yes"]);
        blockedExit.Should().Be(1,
            because: "cleanup instance --agent-name must also verify blueprint ownership and fail closed on null");
        await spyBlueprintService.DidNotReceive().DeleteAgentIdentityAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        var allowedExit = await command.InvokeAsync(["cleanup", "instance", "--agent-name", "Target", "--yes", "--skip-ownership-check"]);
        allowedExit.Should().Be(0,
            because: "--skip-ownership-check allows tenant admins to run cleanup instance --agent-name");
        await spyBlueprintService.Received(1).DeleteAgentIdentityAsync(
            tenantId, identitySpId, Arg.Any<CancellationToken>());
        await _mockExecutor.DidNotReceive().ExecuteAsync(
            "az", Arg.Is<string>(a => a.Contains("ad app delete")),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CleanupInstance_WhenIdentityDeleteFails_ReturnsExitCode1()
    {
        var config = CreateValidConfig();
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        var spyBlueprintService = CreateStubbedBlueprintService(deleteIdentityResult: false, deleteUserResult: true);

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator);

        var exitCode = await command.InvokeAsync(["cleanup", "instance", "--yes"]);

        exitCode.Should().Be(1,
            because: "Rule 4 requires non-zero exit code when instance identity deletion fails");
    }

    [Fact]
    public async Task CleanupInstance_DeletesAgenticUserBeforeAgentIdentity()
    {
        var config = CreateValidConfig();
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);
        var callOrder = new List<string>();

        var spyBlueprintService = CreateStubbedBlueprintService();
        spyBlueprintService.DeleteAgentUserAsync(config.TenantId, config.AgenticUserId!, Arg.Any<CancellationToken>())
            .Returns(_ => { callOrder.Add("user"); return Task.FromResult(true); });
        spyBlueprintService.DeleteAgentIdentityAsync(config.TenantId, config.AgenticAppId!, Arg.Any<CancellationToken>())
            .Returns(_ => { callOrder.Add("identity"); return Task.FromResult(true); });

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator);

        var exitCode = await command.InvokeAsync(["cleanup", "instance", "--yes"]);

        exitCode.Should().Be(0);
        callOrder.Should().Equal(["user", "identity"],
            because: "deleting the agentic user before the agent identity prevents orphaning the user");
    }

    [Fact]
    public async Task CleanupBlueprint_WhenAgentInstanceDeleteFails_PreservesFailedInstanceIdInSavedStateAndExits1()
    {
        const string instanceId = "aaaaaaaa-1111-2222-3333-444444444444";
        const string objectId = "99999999-8888-7777-6666-555555555555";
        var config = CreateValidConfig();
        config.AgentInstanceId = instanceId;
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var mockGraph = Substitute.ForPartsOf<GraphApiService>(
            Substitute.For<ILogger<GraphApiService>>(),
            _mockExecutor,
            (Func<Task<string?>>)(() => Task.FromResult<string?>(null)));
        mockGraph.DeleteAgentInstanceAsync(config.TenantId, instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false));
        mockGraph.ResolveApplicationObjectIdByAppIdWithStatusAsync(config.TenantId, config.AgentBlueprintId!, Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.ApplicationObjectIdLookupResult(
                GraphApiService.ApplicationObjectIdLookupStatus.Found, objectId, StatusCode: 200));

        var spyBlueprintService = CreateStubbedBlueprintService(deleteBlueprintResult: true);
        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, mockGraph);

        var exitCode = await command.InvokeAsync(["cleanup", "blueprint", "--yes"]);

        // Requirement change: previously asserted exit 0; Rule 4 requires exit code 1 when any child deletion fails.
        exitCode.Should().Be(1,
            because: "failed child AgentInstanceId deletion must exit non-zero so operators and scripts detect incomplete cleanup");
        config.AgentInstanceId.Should().Be(instanceId,
            because: "an AgentInstanceId whose Graph deletion failed must not be wiped from local config");
    }

    [Theory]
    [InlineData(403)]
    [InlineData(503)]
    public async Task CleanupBlueprint_WhenObjectIdLookupFails_ReturnsExitCode1WithoutDeletingOrWipingConfig(int statusCode)
    {
        var config = CreateValidConfig();
        var originalBlueprintId = config.AgentBlueprintId!;
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var mockGraph = Substitute.ForPartsOf<GraphApiService>(
            Substitute.For<ILogger<GraphApiService>>(),
            _mockExecutor,
            (Func<Task<string?>>)(() => Task.FromResult<string?>(null)));
        mockGraph.ResolveApplicationObjectIdByAppIdWithStatusAsync(config.TenantId, originalBlueprintId, Arg.Any<CancellationToken>())
            .Returns(new GraphApiService.ApplicationObjectIdLookupResult(
                GraphApiService.ApplicationObjectIdLookupStatus.LookupFailed,
                StatusCode: statusCode,
                ErrorMessage: $"HTTP {statusCode}"));

        var spyBlueprintService = CreateStubbedBlueprintService(deleteBlueprintResult: true);
        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, mockGraph);

        var exitCode = await command.InvokeAsync(["cleanup", "blueprint", "--yes"]);

        exitCode.Should().Be(1,
            because: "HTTP 403/503 during directory object-ID resolution must fail closed instead of substituting appId into /applications/{id}");
        await spyBlueprintService.DidNotReceive().DeleteAgentBlueprintAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        config.AgentBlueprintId.Should().Be(originalBlueprintId,
            because: "local blueprint configuration must be preserved when object-ID resolution fails");
    }

    [Fact]
    public async Task CleanupBlueprint_UsesBlueprintObjectId_NotAppId_WhenObjectIdIsKnown()
    {
        const string objectId = "99999999-8888-7777-6666-555555555555";
        var config = CreateValidConfig();
        config.AgentBlueprintObjectId = objectId;
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var spyBlueprintService = CreateStubbedBlueprintService(deleteBlueprintResult: true);
        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator);

        var exitCode = await command.InvokeAsync(["cleanup", "blueprint", "--yes"]);

        exitCode.Should().Be(0);
        await spyBlueprintService.Received(1).DeleteAgentBlueprintAsync(
            config.TenantId, objectId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cleanup_WithAgentName_WhenCallerIsNotOwner_AbortsWithExitCode1WithoutDeleting()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string blueprintId = "11111111-2222-3333-4444-555555555555";
        var config = new Agent365Config
        {
            TenantId = tenantId,
            AgentBlueprintDisplayName = "Target Blueprint",
            AgentBlueprintId = blueprintId
        };

        var resolver = Substitute.For<IBootstrapConfigResolver>();
        resolver.ResolveAsync("Target", Arg.Any<string?>(), Arg.Any<FileInfo>(), isCleanupMode: true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Agent365Config?>(config));

        var mockGraph = Substitute.ForPartsOf<GraphApiService>(
            Substitute.For<ILogger<GraphApiService>>(),
            _mockExecutor,
            (Func<Task<string?>>)(() => Task.FromResult<string?>(null)));
        mockGraph.IsApplicationOwnerByAppIdAsync(tenantId, blueprintId, Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(Task.FromResult<bool?>(false));

        var spyBlueprintService = CreateStubbedBlueprintService();
        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, mockGraph, resolver);

        var exitCode = await command.InvokeAsync(["cleanup", "--agent-name", "Target", "--yes"]);

        exitCode.Should().Be(1,
            because: "--agent-name deletion must abort when Microsoft Graph confirms the caller is not an owner");
        await spyBlueprintService.DidNotReceive().DeleteAgentBlueprintAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CleanupBlueprint_WithAgentName_WhenCallerIsNotOwner_AbortsWithExitCode1WithoutDeleting()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string blueprintId = "11111111-2222-3333-4444-555555555555";
        var config = new Agent365Config
        {
            TenantId = tenantId,
            AgentBlueprintDisplayName = "Target Blueprint",
            AgentBlueprintId = blueprintId
        };

        var resolver = Substitute.For<IBootstrapConfigResolver>();
        resolver.ResolveAsync("Target", Arg.Any<string?>(), Arg.Any<FileInfo>(), isCleanupMode: true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Agent365Config?>(config));

        var mockGraph = Substitute.ForPartsOf<GraphApiService>(
            Substitute.For<ILogger<GraphApiService>>(),
            _mockExecutor,
            (Func<Task<string?>>)(() => Task.FromResult<string?>(null)));
        mockGraph.IsApplicationOwnerByAppIdAsync(tenantId, blueprintId, Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(Task.FromResult<bool?>(false));

        var spyBlueprintService = CreateStubbedBlueprintService();
        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, mockGraph, resolver);

        var exitCode = await command.InvokeAsync(["cleanup", "blueprint", "--agent-name", "Target", "--yes"]);

        exitCode.Should().Be(1,
            because: "cleanup blueprint --agent-name must abort before querying or deleting when the caller is not an owner");
        await spyBlueprintService.DidNotReceive().DeleteAgentBlueprintAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CleanupBlueprint_WithNonGuidBlueprintIdInConfig_AbortsWithExitCode1WithoutDeleting()
    {
        var config = CreateValidConfig();
        config.AgentBlueprintId = "../malicious-id";
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var spyBlueprintService = CreateStubbedBlueprintService();
        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator);

        var exitCode = await command.InvokeAsync(["cleanup", "blueprint", "--yes"]);

        exitCode.Should().Be(1,
            because: "all locally read IDs must be validated as GUIDs before Graph deletion");
        await spyBlueprintService.DidNotReceive().DeleteAgentBlueprintAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveBlueprintObjectIdForDeletionAsync_WhenGraphUnavailableAndOnlyAppIdKnown_ReturnsLookupFailed()
    {
        var configWithOnlyAppId = CreateValidConfig();
        configWithOnlyAppId.AgentBlueprintObjectId = null;

        var failedLookup = await CleanupCommand.ResolveBlueprintObjectIdForDeletionAsync(
            graphApiService: null, configWithOnlyAppId, CancellationToken.None);

        failedLookup.Status.Should().Be(GraphApiService.ApplicationObjectIdLookupStatus.LookupFailed,
            because: "an unresolved appId must never be returned as a directory object ID when GraphApiService is unavailable");
        failedLookup.ObjectId.Should().BeNull();

        const string explicitObjectId = "99999999-8888-7777-6666-555555555555";
        var configWithObjectId = CreateValidConfig();
        configWithObjectId.AgentBlueprintObjectId = explicitObjectId;

        var foundLookup = await CleanupCommand.ResolveBlueprintObjectIdForDeletionAsync(
            graphApiService: null, configWithObjectId, CancellationToken.None);

        foundLookup.Status.Should().Be(GraphApiService.ApplicationObjectIdLookupStatus.Found,
            because: "an explicitly known AgentBlueprintObjectId can still be used when GraphApiService is unavailable");
        foundLookup.ObjectId.Should().Be(explicitObjectId);
    }

    [Fact]
    public async Task CleanupBlueprint_WhenGraphUnavailableAndOnlyAppIdKnown_ReturnsExitCode1WithoutDeleting()
    {
        var config = CreateValidConfig();
        var originalBlueprintId = config.AgentBlueprintId!;
        config.AgentBlueprintObjectId = null;
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var spyBlueprintService = CreateStubbedBlueprintService(deleteBlueprintResult: true);
        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, graphApiService: null);

        var exitCode = await command.InvokeAsync(["cleanup", "blueprint", "--yes"]);

        exitCode.Should().Be(1,
            because: "cleanup blueprint must fail closed instead of sending an unresolved appId to object-ID delete routes");
        await spyBlueprintService.DidNotReceive().DeleteAgentBlueprintAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        config.AgentBlueprintId.Should().Be(originalBlueprintId,
            because: "local blueprint ID must be preserved when object-ID resolution cannot run");
    }

    [Theory]
    [InlineData("reg-id-only", null)]
    [InlineData(null, "aaaaaaaa-1111-2222-3333-444444444444")]
    public async Task ExecuteAllCleanup_WhenGraphUnavailableAndRegistrationOrInstanceIdPresent_ReturnsExitCode1(
        string? registrationId,
        string? instanceId)
    {
        var config = new Agent365Config
        {
            TenantId = "12345678-1234-1234-1234-123456789012",
            AgentRegistrationId = registrationId,
            AgentInstanceId = instanceId
        };
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, CreateStubbedBlueprintService(), _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, graphApiService: null);

        var exitCode = await command.InvokeAsync(["cleanup", "--yes"]);

        exitCode.Should().Be(1,
            because: "skipping AgentRegistrationId or AgentInstanceId deletion when GraphApiService is null must fail cleanup with exit code 1");
    }
}
