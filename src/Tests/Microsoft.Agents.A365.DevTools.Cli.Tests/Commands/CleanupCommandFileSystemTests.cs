// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Commands;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Tests.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using System.CommandLine;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Commands;

/// <summary>
/// Filesystem-level tests for <c>a365 cleanup</c> — verifies that <c>a365.config.json</c> is
/// deleted with a backup after a fully-successful cleanup, and is preserved when cleanup fails.
/// These tests manipulate <see cref="Environment.CurrentDirectory"/> and must run serially.
/// </summary>
[Collection("ConfigTests")]
public class CleanupCommandFileSystemTests
{
    private readonly ILogger<CleanupCommand> _mockLogger;
    private readonly IConfigService _mockConfigService;
    private readonly ITeamsGraphBackendConfigurator _mockBackendConfigurator;
    private readonly CommandExecutor _mockExecutor;
    private readonly GraphApiService _graphApiService;
    private readonly FederatedCredentialService _federatedCredentialService;
    private readonly IConfirmationProvider _mockConfirmationProvider;
    private readonly AzureAuthValidator _mockAuthValidator;

    public CleanupCommandFileSystemTests()
    {
        _mockLogger = Substitute.For<ILogger<CleanupCommand>>();
        _mockConfigService = Substitute.For<IConfigService>();

        var mockExecutorLogger = Substitute.For<ILogger<CommandExecutor>>();
        _mockExecutor = Substitute.For<CommandExecutor>(mockExecutorLogger);
        _mockExecutor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new Microsoft.Agents.A365.DevTools.Cli.Services.CommandResult
            {
                ExitCode = 0,
                StandardOutput = string.Empty,
                StandardError = string.Empty
            }));

        _mockBackendConfigurator = Substitute.For<ITeamsGraphBackendConfigurator>();

        var mockTokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        mockTokenProvider.GetMgGraphAccessTokenAsync(
            Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<bool>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns("test-token");

        var mockAuthService = Substitute.For<IAuthenticationService>();
        mockAuthService.GetAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(Task.FromResult("test-token"));

        var mockGraphLogger = Substitute.For<ILogger<GraphApiService>>();
        _graphApiService = new GraphApiService(
            mockGraphLogger, _mockExecutor, mockAuthService,
            new TestHttpMessageHandler(), mockTokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null));

        var mockFicLogger = Substitute.For<ILogger<FederatedCredentialService>>();
        _federatedCredentialService = new FederatedCredentialService(mockFicLogger, _graphApiService);

        _mockConfirmationProvider = Substitute.For<IConfirmationProvider>();
        _mockConfirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(true);
        _mockConfirmationProvider.ConfirmWithTypedResponseAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(true);

        _mockAuthValidator = Substitute.For<AzureAuthValidator>(NullLogger<AzureAuthValidator>.Instance, _mockExecutor);
    }

    /// <summary>
    /// Verifies that a successful full cleanup deletes <c>a365.config.json</c> and creates a
    /// timestamped backup in the same directory.
    /// </summary>
    [Fact]
    public async Task ExecuteAllCleanup_OnSuccess_DeletesStaticConfigWithBackup()
    {
        // Arrange — minimal config with no resource IDs so no Graph/Blueprint service calls are
        // made; cleanupSucceeded = true with no failures.
        var config = new Agent365Config { TenantId = "test-tenant-id" };
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, BuildAgentBlueprintService(), _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator);

        using var scope = new IsolatedConfigDirectoryScope();
        var configFilePath = Path.Combine(scope.WorkingDirectory, "a365.config.json");
        await File.WriteAllTextAsync(configFilePath, "{}");

        // Act
        var result = await command.InvokeAsync(new[] { "cleanup" });

        // Assert
        result.Should().Be(0, because: "full cleanup should exit 0");
        File.Exists(configFilePath).Should().BeFalse(
            because: "a365.config.json must be deleted after a fully-successful cleanup");
        Directory.GetFiles(scope.WorkingDirectory, "a365.config.backup-*.json")
            .Should().HaveCountGreaterOrEqualTo(1,
                because: "a timestamped backup must be created alongside the deletion");
    }

    /// <summary>
    /// Verifies that when cleanup fails (e.g., agent registration cannot be deleted because no
    /// <c>GraphApiService</c> is available), <c>a365.config.json</c> is preserved so the user
    /// can retry after fixing the issue.
    /// </summary>
    [Fact]
    public async Task ExecuteAllCleanup_OnPartialFailure_PreservesStaticConfig()
    {
        // Arrange - opaque AgentRegistrationId (not necessarily a bare GUID) with no graphApiService;
        // the registration deletion is skipped with hasFailures = true, keeping cleanupSucceeded = false.
        var config = new Agent365Config
        {
            TenantId = "test-tenant-id",
            AgentRegistrationId = "reg-id-that-cannot-be-deleted"
        };
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, BuildAgentBlueprintService(), _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator,
            graphApiService: null);  // null triggers hasFailures = true for the registration step

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempDir);
        var configFilePath = Path.Combine(tempDir, "a365.config.json");
        await File.WriteAllTextAsync(configFilePath, "{}");

        var originalDir = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = tempDir;

            // Act
            var result = await command.InvokeAsync(new[] { "cleanup" });

            // Assert - Requirement change: previously asserted exit 0; skipping a required deletion
            // when GraphApiService is unavailable must exit 1 while still preserving local config.
            result.Should().Be(1,
                because: "incomplete cleanup due to unavailable GraphApiService must return exit code 1");
            File.Exists(configFilePath).Should().BeTrue(
                because: "a365.config.json must be preserved when cleanup does not fully succeed");
        }
        finally
        {
            Environment.CurrentDirectory = originalDir;
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CleanupInstance_ClearsBothCasingsOnSuccess_AndPreservesFailedUserIdWithExitCode1()
    {
        const string spId = "37fc1c47-5eda-46ca-93b2-76baba49e605";
        const string userId = "6a0f6b0e-5d1c-4c0e-9a3b-2f7d8e9c1b42";
        var config = new Agent365Config
        {
            TenantId = "12345678-1234-1234-1234-123456789012",
            AgenticAppId = spId,
            AgenticUserId = userId
        };
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var svc = BuildAgentBlueprintService();
        svc.DeleteAgentIdentityAsync(config.TenantId, spId, Arg.Any<CancellationToken>()).Returns(true);
        svc.DeleteAgentUserAsync(config.TenantId, userId, Arg.Any<CancellationToken>()).Returns(false);

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, svc, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator);

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var generatedPath = Path.Combine(tempDir, "a365.generated.config.json");
        await File.WriteAllTextAsync(generatedPath, $$"""
        {
          "agenticAppId": "{{spId}}",
          "AgenticAppId": "{{spId}}",
          "agenticUserId": "{{userId}}",
          "AgenticUserId": "{{userId}}"
        }
        """);

        var originalDir = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = tempDir;

            var exitCode = await command.InvokeAsync(["cleanup", "instance", "--yes"]);

            exitCode.Should().Be(1,
                because: "Rule 4 requires exit code 1 when agent user deletion fails");
            var updatedJson = await File.ReadAllTextAsync(generatedPath);
            updatedJson.Should().NotContain(spId,
                because: "both camelCase agenticAppId and PascalCase AgenticAppId must be cleared after confirmed SP deletion");
            updatedJson.Should().Contain(userId,
                because: "AgenticUserId must be preserved when agent user deletion fails so the operator can retry");
        }
        finally
        {
            Environment.CurrentDirectory = originalDir;
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Cleanup_WithAgentName_WhenSkipOwnershipCheckPassed_ProceedsInIsolatedConfigScope()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string blueprintAppId = "11111111-2222-3333-4444-555555555555";
        const string blueprintObjectId = "99999999-2222-3333-4444-555555555555";
        const string userId = "6a0f6b0e-5d1c-4c0e-9a3b-2f7d8e9c1b42";
        const string identitySpId = "37fc1c47-5eda-46ca-93b2-76baba49e605";

        var config = new Agent365Config
        {
            TenantId = tenantId,
            AgentBlueprintDisplayName = "Target Blueprint",
            AgentBlueprintId = blueprintAppId,
            AgentBlueprintObjectId = blueprintObjectId,
            AgenticUserId = userId,
            AgenticAppId = identitySpId
        };

        var resolver = Substitute.For<IBootstrapConfigResolver>();
        resolver.ResolveAsync("Target", Arg.Any<string?>(), Arg.Any<FileInfo>(), isCleanupMode: true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Agent365Config?>(config));

        var callOrder = new List<string>();
        var spyBlueprintService = BuildAgentBlueprintService();
        spyBlueprintService.DeleteAgentUserAsync(tenantId, userId, Arg.Any<CancellationToken>())
            .Returns(_ => { callOrder.Add("user"); return Task.FromResult(true); });
        spyBlueprintService.DeleteAgentIdentityAsync(tenantId, identitySpId, Arg.Any<CancellationToken>())
            .Returns(_ => { callOrder.Add("identity"); return Task.FromResult(true); });

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, _graphApiService, resolver);

        using var scope = new IsolatedConfigDirectoryScope();
        var exitCode = await command.InvokeAsync(["cleanup", "--agent-name", "Target", "--yes", "--skip-ownership-check"]);

        exitCode.Should().Be(0,
            because: "tenant admins who explicitly pass --skip-ownership-check must be able to proceed");
        await spyBlueprintService.Received(1).DeleteAgentBlueprintAsync(
            tenantId, blueprintObjectId, Arg.Any<CancellationToken>());
        callOrder.Should().Equal(["user", "identity"],
            because: "full cleanup must delete AgenticUserId before AgenticAppId so the user is not orphaned");
    }

    [Fact]
    public async Task CleanupInstance_WithAgentName_DoesNotModifyUnrelatedProjectGeneratedConfig()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string targetBlueprintId = "11111111-1111-1111-1111-111111111111";
        const string unrelatedBlueprintId = "22222222-2222-2222-2222-222222222222";
        const string unrelatedSpId = "33333333-3333-3333-3333-333333333333";
        const string unrelatedUserId = "44444444-4444-4444-4444-444444444444";

        using var scope = new IsolatedConfigDirectoryScope();
        var generatedPath = Path.Combine(scope.WorkingDirectory, "a365.generated.config.json");
        var originalJson = $$"""
        {
          "agentBlueprintId": "{{unrelatedBlueprintId}}",
          "AgenticAppId": "{{unrelatedSpId}}",
          "AgenticUserId": "{{unrelatedUserId}}",
          "consent1Granted": true
        }
        """;
        await File.WriteAllTextAsync(generatedPath, originalJson);

        // Case 1: Target agent has no instance IDs at all (absent resources must not clear another project's file).
        var emptyTargetConfig = new Agent365Config
        {
            TenantId = tenantId,
            AgentBlueprintDisplayName = "ProjectA Blueprint",
            AgentBlueprintId = targetBlueprintId
        };
        // Case 2: Target agent deletes its own SP, but CWD's generated config belongs to ProjectB.
        var mismatchedTargetConfig = new Agent365Config
        {
            TenantId = tenantId,
            AgentBlueprintDisplayName = "ProjectA Blueprint",
            AgentBlueprintId = targetBlueprintId,
            AgenticAppId = "55555555-5555-5555-5555-555555555555"
        };

        var resolver = Substitute.For<IBootstrapConfigResolver>();
        resolver.ResolveAsync("ProjectA", Arg.Any<string?>(), Arg.Any<FileInfo>(), isCleanupMode: true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Agent365Config?>(emptyTargetConfig), Task.FromResult<Agent365Config?>(mismatchedTargetConfig));

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, BuildAgentBlueprintService(), _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, _graphApiService, resolver);

        (await command.InvokeAsync(["cleanup", "instance", "--agent-name", "ProjectA", "--yes", "--skip-ownership-check"])).Should().Be(0);
        (await File.ReadAllTextAsync(generatedPath)).Should().Be(originalJson,
            because: "cleanup instance with no deleted resources must never modify local a365.generated.config.json");

        (await command.InvokeAsync(["cleanup", "instance", "--agent-name", "ProjectA", "--yes", "--skip-ownership-check"])).Should().Be(0);
        (await File.ReadAllTextAsync(generatedPath)).Should().Be(originalJson,
            because: "cleanup instance must never erase resource IDs from an unrelated project's a365.generated.config.json");
    }

    [Fact]
    public async Task Cleanup_WithAgentName_FromUnrelatedProjectDirectory_LeavesLocalAndGlobalConfigsUntouched()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string projectABlueprintId = "11111111-1111-1111-1111-111111111111";
        const string projectABlueprintObjectId = "99999999-1111-1111-1111-111111111111";
        const string projectBBlueprintId = "22222222-2222-2222-2222-222222222222";
        const string projectCBlueprintId = "33333333-3333-3333-3333-333333333333";

        using var scope = new IsolatedConfigDirectoryScope();
        var localStaticPath = Path.Combine(scope.WorkingDirectory, "a365.config.json");
        var localGeneratedPath = Path.Combine(scope.WorkingDirectory, "a365.generated.config.json");
        var globalDir = ConfigService.GetGlobalConfigDirectory();
        Directory.CreateDirectory(globalDir);
        var globalGeneratedPath = Path.Combine(globalDir, "a365.generated.config.json");

        var projectBStaticJson = $$"""
        {
          "tenantId": "{{tenantId}}",
          "agentBlueprintDisplayName": "ProjectB Blueprint",
          "agentIdentityDisplayName": "ProjectB Identity",
          "agentDescription": "ProjectB"
        }
        """;
        var projectBGeneratedJson = $$"""
        {
          "agentBlueprintId": "{{projectBBlueprintId}}",
          "agenticAppId": "44444444-4444-4444-4444-444444444444"
        }
        """;
        var projectCGlobalJson = $$"""
        {
          "agentBlueprintId": "{{projectCBlueprintId}}"
        }
        """;

        await File.WriteAllTextAsync(localStaticPath, projectBStaticJson);
        await File.WriteAllTextAsync(localGeneratedPath, projectBGeneratedJson);
        await File.WriteAllTextAsync(globalGeneratedPath, projectCGlobalJson);

        var targetConfig = new Agent365Config
        {
            TenantId = tenantId,
            AgentBlueprintDisplayName = "ProjectA Blueprint",
            AgentIdentityDisplayName = "ProjectA Identity",
            AgentDescription = "ProjectA",
            AgentBlueprintId = projectABlueprintId,
            AgentBlueprintObjectId = projectABlueprintObjectId
        };

        var resolver = Substitute.For<IBootstrapConfigResolver>();
        resolver.ResolveAsync("ProjectA", Arg.Any<string?>(), Arg.Any<FileInfo>(), isCleanupMode: true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Agent365Config?>(targetConfig));

        var spyBlueprintService = BuildAgentBlueprintService();
        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, _graphApiService, resolver);

        var exitCode = await command.InvokeAsync(["cleanup", "--agent-name", "ProjectA", "--yes", "--skip-ownership-check"]);

        exitCode.Should().Be(0);
        await spyBlueprintService.Received(1).DeleteAgentBlueprintAsync(
            tenantId, projectABlueprintObjectId, Arg.Any<CancellationToken>());
        File.Exists(localStaticPath).Should().BeTrue(
            because: "full cleanup --agent-name ProjectA run from ProjectB must never delete ProjectB's a365.config.json");
        File.Exists(localGeneratedPath).Should().BeTrue(
            because: "full cleanup --agent-name ProjectA run from ProjectB must never delete ProjectB's a365.generated.config.json");
        File.Exists(globalGeneratedPath).Should().BeTrue(
            because: "full cleanup --agent-name ProjectA must never delete an unrelated project's global a365.generated.config.json");
        (await File.ReadAllTextAsync(localStaticPath)).Should().Be(projectBStaticJson);
        (await File.ReadAllTextAsync(localGeneratedPath)).Should().Be(projectBGeneratedJson);
        (await File.ReadAllTextAsync(globalGeneratedPath)).Should().Be(projectCGlobalJson);
        Directory.GetFiles(scope.WorkingDirectory, "*.backup-*.json").Should().BeEmpty(
            because: "unrelated project files must not be backed up or removed");
    }

    [Fact]
    public async Task CleanupBlueprint_WithAgentName_FromUnrelatedProjectDirectory_DoesNotOverwriteProjectBGeneratedConfig()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string projectABlueprintId = "11111111-1111-1111-1111-111111111111";
        const string projectABlueprintObjectId = "99999999-1111-1111-1111-111111111111";
        const string projectBBlueprintId = "22222222-2222-2222-2222-222222222222";

        using var scope = new IsolatedConfigDirectoryScope();
        var localGeneratedPath = Path.Combine(scope.WorkingDirectory, "a365.generated.config.json");
        var projectBGeneratedJson = $$"""
        {
          "agentBlueprintId": "{{projectBBlueprintId}}",
          "agenticAppId": "44444444-4444-4444-4444-444444444444"
        }
        """;
        await File.WriteAllTextAsync(localGeneratedPath, projectBGeneratedJson);

        var targetConfig = new Agent365Config
        {
            TenantId = tenantId,
            AgentBlueprintDisplayName = "ProjectA Blueprint",
            AgentBlueprintId = projectABlueprintId,
            AgentBlueprintObjectId = projectABlueprintObjectId,
            AgenticAppId = "55555555-5555-5555-5555-555555555555"
        };

        var resolver = Substitute.For<IBootstrapConfigResolver>();
        resolver.ResolveAsync("ProjectA", Arg.Any<string?>(), Arg.Any<FileInfo>(), isCleanupMode: true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Agent365Config?>(targetConfig));

        var realConfigService = new ConfigService(NullLogger<ConfigService>.Instance);
        var spyBlueprintService = BuildAgentBlueprintService();
        var command = CleanupCommand.CreateCommand(
            _mockLogger, realConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, _graphApiService, resolver);

        var exitCode = await command.InvokeAsync(["cleanup", "blueprint", "--agent-name", "ProjectA", "--yes", "--skip-ownership-check"]);

        exitCode.Should().Be(0);
        await spyBlueprintService.Received(1).DeleteAgentBlueprintAsync(
            tenantId, projectABlueprintObjectId, Arg.Any<CancellationToken>());
        (await File.ReadAllTextAsync(localGeneratedPath)).Should().Be(projectBGeneratedJson,
            because: "cleanup blueprint --agent-name ProjectA must never call SaveStateAsync over ProjectB's a365.generated.config.json");
    }

    [Fact]
    public async Task CleanupBlueprint_WhenChildDeleteFailsAfterBlueprintDeleted_SecondInvocationRetriesAndCleansUpRetainedChild()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string clientAppId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string blueprintId = "11111111-2222-3333-4444-555555555555";
        const string blueprintObjectId = "99999999-2222-3333-4444-555555555555";
        const string instanceId = "bbbbbbbb-1111-2222-3333-444444444444";

        using var scope = new IsolatedConfigDirectoryScope();
        var staticConfigPath = Path.Combine(scope.WorkingDirectory, "a365.config.json");
        var generatedConfigPath = Path.Combine(scope.WorkingDirectory, "a365.generated.config.json");
        await File.WriteAllTextAsync(staticConfigPath, $$"""
        {
          "tenantId": "{{tenantId}}",
          "clientAppId": "{{clientAppId}}",
          "agentIdentityDisplayName": "RetryAgent Identity",
          "agentBlueprintDisplayName": "RetryAgent Blueprint",
          "agentDescription": "RetryAgent"
        }
        """);
        await File.WriteAllTextAsync(generatedConfigPath, $$"""
        {
          "agentBlueprintId": "{{blueprintId}}",
          "agentBlueprintObjectId": "{{blueprintObjectId}}",
          "agentInstanceId": "{{instanceId}}"
        }
        """);

        var mockGraph = Substitute.ForPartsOf<GraphApiService>(
            Substitute.For<ILogger<GraphApiService>>(),
            _mockExecutor,
            (Func<Task<string?>>)(() => Task.FromResult<string?>(null)));
        mockGraph.DeleteAgentInstanceAsync(tenantId, instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false), Task.FromResult(true));

        var realConfigService = new ConfigService(NullLogger<ConfigService>.Instance);
        var spyBlueprintService = BuildAgentBlueprintService();
        var command = CleanupCommand.CreateCommand(
            _mockLogger, realConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, mockGraph);

        // First run: blueprint deletes, but child AgentInstanceId fails -> exits 1 and retains AgentInstanceId on disk.
        var firstExit = await command.InvokeAsync(["cleanup", "blueprint", "--yes"]);
        firstExit.Should().Be(1,
            because: "failed child AgentInstanceId deletion must exit non-zero");

        var afterFirstJson = await File.ReadAllTextAsync(generatedConfigPath);
        afterFirstJson.Should().NotContain(blueprintId,
            because: "deleted blueprint ID is cleared after blueprint deletion succeeds");
        afterFirstJson.Should().Contain(instanceId,
            because: "failed AgentInstanceId must be retained in saved state for retry");

        // Second run: blueprint ID is already cleared, but retained AgentInstanceId must be retried and cleared.
        var secondExit = await command.InvokeAsync(["cleanup", "blueprint", "--yes"]);
        secondExit.Should().Be(0,
            because: "re-running cleanup blueprint must retry retained child IDs even after blueprint IDs were cleared");

        await mockGraph.Received(2).DeleteAgentInstanceAsync(tenantId, instanceId, Arg.Any<CancellationToken>());
        await spyBlueprintService.Received(1).DeleteAgentBlueprintAsync(tenantId, blueprintObjectId, Arg.Any<CancellationToken>());
        var afterSecondJson = await File.ReadAllTextAsync(generatedConfigPath);
        afterSecondJson.Should().NotContain(instanceId,
            because: "successful retry must clear the retained AgentInstanceId from local state");
    }

    [Fact]
    public async Task CleanupBlueprint_WithConfiguredAgenticUser_DeletesUserBeforeIdentityOnInitialRun()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string clientAppId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string blueprintId = "11111111-2222-3333-4444-555555555555";
        const string blueprintObjectId = "99999999-2222-3333-4444-555555555555";
        const string agenticUserId = "cccccccc-1111-2222-3333-444444444444";
        const string agenticAppId = "dddddddd-1111-2222-3333-444444444444";

        using var scope = new IsolatedConfigDirectoryScope();
        await File.WriteAllTextAsync(Path.Combine(scope.WorkingDirectory, "a365.config.json"), $$"""
        {
          "tenantId": "{{tenantId}}",
          "clientAppId": "{{clientAppId}}",
          "agentIdentityDisplayName": "UserFirst Identity",
          "agentBlueprintDisplayName": "UserFirst Blueprint",
          "agentDescription": "UserFirst"
        }
        """);
        var generatedConfigPath = Path.Combine(scope.WorkingDirectory, "a365.generated.config.json");
        await File.WriteAllTextAsync(generatedConfigPath, $$"""
        {
          "agentBlueprintId": "{{blueprintId}}",
          "agentBlueprintObjectId": "{{blueprintObjectId}}",
          "agenticUserId": "{{agenticUserId}}",
          "agenticAppId": "{{agenticAppId}}"
        }
        """);

        var callOrder = new List<string>();
        var spyBlueprintService = BuildAgentBlueprintService();
        spyBlueprintService.DeleteAgentUserAsync(tenantId, agenticUserId, Arg.Any<CancellationToken>())
            .Returns(ci => { callOrder.Add("user"); return Task.FromResult(true); });
        spyBlueprintService.DeleteAgentIdentityAsync(tenantId, agenticAppId, Arg.Any<CancellationToken>())
            .Returns(ci => { callOrder.Add("identity"); return Task.FromResult(true); });
        spyBlueprintService.DeleteAgentBlueprintAsync(tenantId, blueprintObjectId, Arg.Any<CancellationToken>())
            .Returns(ci => { callOrder.Add("blueprint"); return Task.FromResult(true); });

        var realConfigService = new ConfigService(NullLogger<ConfigService>.Instance);
        var command = CleanupCommand.CreateCommand(
            _mockLogger, realConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, _graphApiService);

        var exitCode = await command.InvokeAsync(["cleanup", "blueprint", "--yes"]);

        exitCode.Should().Be(0,
            because: "deleting configured user, identity, and blueprint should succeed on the initial run");
        callOrder.Should().ContainInOrder("user", "identity", "blueprint");
        var afterJson = await File.ReadAllTextAsync(generatedConfigPath);
        afterJson.Should().NotContain(agenticUserId,
            because: "the deleted configured agentic user ID must be cleared from local state");
    }

    [Fact]
    public async Task CleanupBlueprint_WhenTwoLinkedIdentitiesFail_RetainsBlueprintIdForRediscoveryAndRetriesBoth()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string clientAppId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string blueprintId = "11111111-2222-3333-4444-555555555555";
        const string blueprintObjectId = "99999999-2222-3333-4444-555555555555";
        const string sp1 = "11111111-aaaa-bbbb-cccc-111111111111";
        const string sp2 = "22222222-aaaa-bbbb-cccc-222222222222";

        using var scope = new IsolatedConfigDirectoryScope();
        await File.WriteAllTextAsync(Path.Combine(scope.WorkingDirectory, "a365.config.json"), $$"""
        {
          "tenantId": "{{tenantId}}",
          "clientAppId": "{{clientAppId}}",
          "agentIdentityDisplayName": "TwoFail Identity",
          "agentBlueprintDisplayName": "TwoFail Blueprint",
          "agentDescription": "TwoFail"
        }
        """);
        var generatedConfigPath = Path.Combine(scope.WorkingDirectory, "a365.generated.config.json");
        await File.WriteAllTextAsync(generatedConfigPath, $$"""
        {
          "agentBlueprintId": "{{blueprintId}}",
          "agentBlueprintObjectId": "{{blueprintObjectId}}"
        }
        """);

        var mockGraph = Substitute.ForPartsOf<GraphApiService>(
            Substitute.For<ILogger<GraphApiService>>(),
            _mockExecutor,
            (Func<Task<string?>>)(() => Task.FromResult<string?>(null)));
        mockGraph.ResolveApplicationObjectIdByAppIdWithStatusAsync(tenantId, blueprintId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new GraphApiService.ApplicationObjectIdLookupResult(
                GraphApiService.ApplicationObjectIdLookupStatus.NotFound, null, 404, "Not found")));

        var linkedInstances = new List<AgentInstanceInfo>
        {
            new() { IdentitySpId = sp1, DisplayName = "Instance 1" },
            new() { IdentitySpId = sp2, DisplayName = "Instance 2" }
        };
        var spyBlueprintService = BuildAgentBlueprintService();
        spyBlueprintService.GetAgentInstancesForBlueprintAsync(tenantId, blueprintId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<AgentInstanceInfo>>(linkedInstances));
        spyBlueprintService.DeleteAgentIdentityAsync(tenantId, sp1, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false), Task.FromResult(true));
        spyBlueprintService.DeleteAgentIdentityAsync(tenantId, sp2, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false), Task.FromResult(true));

        var realConfigService = new ConfigService(NullLogger<ConfigService>.Instance);
        var command = CleanupCommand.CreateCommand(
            _mockLogger, realConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, mockGraph);

        // First run: both linked identities fail while blueprint deletes -> exits 1 and retains AgentBlueprintId for rediscovery.
        var firstExit = await command.InvokeAsync(["cleanup", "blueprint", "--yes"]);
        firstExit.Should().Be(1,
            because: "failed linked-identity deletions must return exit code 1");

        var afterFirstJson = await File.ReadAllTextAsync(generatedConfigPath);
        afterFirstJson.Should().Contain(blueprintId,
            because: "AgentBlueprintId must be retained as the rediscovery key until all linked child deletions succeed");

        // Second run: rediscovers and deletes both sp1 and sp2, sees blueprint already absent (404), clears AgentBlueprintId.
        var secondExit = await command.InvokeAsync(["cleanup", "blueprint", "--yes"]);
        secondExit.Should().Be(0,
            because: "re-running cleanup blueprint must rediscover and delete every previously failed linked identity");

        await spyBlueprintService.Received(2).DeleteAgentIdentityAsync(tenantId, sp1, Arg.Any<CancellationToken>());
        await spyBlueprintService.Received(2).DeleteAgentIdentityAsync(tenantId, sp2, Arg.Any<CancellationToken>());
        var afterSecondJson = await File.ReadAllTextAsync(generatedConfigPath);
        afterSecondJson.Should().NotContain(blueprintId,
            because: "AgentBlueprintId must be cleared once all orphaned linked identities have been deleted");
    }

    [Fact]
    public async Task ExecuteAllCleanup_WhenEntraLinkedIdentityDiscoveryThrows_Exits1AndPreservesLocalConfigs()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string blueprintId = "11111111-2222-3333-4444-555555555555";
        const string blueprintObjectId = "99999999-2222-3333-4444-555555555555";

        using var scope = new IsolatedConfigDirectoryScope();
        var staticConfigPath = Path.Combine(scope.WorkingDirectory, "a365.config.json");
        var generatedConfigPath = Path.Combine(scope.WorkingDirectory, "a365.generated.config.json");
        await File.WriteAllTextAsync(staticConfigPath, "{}");
        await File.WriteAllTextAsync(generatedConfigPath, $$"""{"agentBlueprintId":"{{blueprintId}}"}""");

        var config = new Agent365Config
        {
            TenantId = tenantId,
            AgentBlueprintId = blueprintId,
            AgentBlueprintObjectId = blueprintObjectId
        };
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var spyBlueprintService = BuildAgentBlueprintService();
        spyBlueprintService.GetAgentInstancesForBlueprintAsync(tenantId, blueprintId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<AgentInstanceInfo>>(new InvalidOperationException("Simulated Graph outage")));

        var command = CleanupCommand.CreateCommand(
            _mockLogger, _mockConfigService, _mockBackendConfigurator,
            _mockExecutor, spyBlueprintService, _mockConfirmationProvider,
            _federatedCredentialService, _mockAuthValidator, _graphApiService);

        var exitCode = await command.InvokeAsync(["cleanup", "--yes"]);

        exitCode.Should().Be(1,
            because: "failing to query linked agent identities must return exit code 1");
        File.Exists(staticConfigPath).Should().BeTrue(
            because: "local static config must be preserved when linked-identity discovery fails");
        File.Exists(generatedConfigPath).Should().BeTrue(
            because: "local generated config must be preserved when linked-identity discovery fails");
    }

    private sealed class IsolatedConfigDirectoryScope : IDisposable
    {
        private readonly string _root;
        private readonly string _originalCwd;
        private readonly string? _originalLocalAppData;
        private readonly string? _originalXdgConfigHome;
        private readonly string? _originalHome;

        public string WorkingDirectory { get; }

        public IsolatedConfigDirectoryScope()
        {
            _originalCwd = Environment.CurrentDirectory;
            _originalLocalAppData = Environment.GetEnvironmentVariable("LocalAppData");
            _originalXdgConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            _originalHome = Environment.GetEnvironmentVariable("HOME");

            _root = Path.Combine(Path.GetTempPath(), "a365-cleanup-fs-" + Guid.NewGuid().ToString("N"));
            WorkingDirectory = Path.Combine(_root, "project");
            var fakeGlobal = Path.Combine(_root, "global");
            Directory.CreateDirectory(WorkingDirectory);
            Directory.CreateDirectory(fakeGlobal);

            Environment.SetEnvironmentVariable("LocalAppData", fakeGlobal);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", fakeGlobal);
            Environment.SetEnvironmentVariable("HOME", fakeGlobal);
            Environment.CurrentDirectory = WorkingDirectory;
        }

        public void Dispose()
        {
            try { Environment.CurrentDirectory = _originalCwd; } catch { }
            try { Environment.SetEnvironmentVariable("LocalAppData", _originalLocalAppData); } catch { }
            try { Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _originalXdgConfigHome); } catch { }
            try { Environment.SetEnvironmentVariable("HOME", _originalHome); } catch { }
            try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private AgentBlueprintService BuildAgentBlueprintService()
    {
        var logger = Substitute.For<ILogger<AgentBlueprintService>>();
        var svc = Substitute.ForPartsOf<AgentBlueprintService>(logger, _graphApiService);

        svc.GetAgentInstancesForBlueprintAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<AgentInstanceInfo>)Array.Empty<AgentInstanceInfo>());
        svc.DeleteAgentUserAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);
        svc.DeleteAgentIdentityAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);
        svc.DeleteAgentBlueprintAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(true);

        return svc;
    }
}
