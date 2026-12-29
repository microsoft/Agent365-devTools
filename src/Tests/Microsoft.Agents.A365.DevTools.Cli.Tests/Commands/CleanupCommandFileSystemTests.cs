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

        var mockGraphLogger = Substitute.For<ILogger<GraphApiService>>();
        _graphApiService = new GraphApiService(
            mockGraphLogger, _mockExecutor, Substitute.For<IAuthenticationService>(),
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

            // Assert
            result.Should().Be(0, because: "full cleanup should exit 0");
            File.Exists(configFilePath).Should().BeFalse(
                because: "a365.config.json must be deleted after a fully-successful cleanup");
            Directory.GetFiles(tempDir, "a365.config.backup-*.json")
                .Should().HaveCountGreaterOrEqualTo(1,
                    because: "a timestamped backup must be created alongside the deletion");
        }
        finally
        {
            Environment.CurrentDirectory = originalDir;
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    /// <summary>
    /// Verifies that when cleanup fails (e.g., agent registration cannot be deleted because no
    /// <c>GraphApiService</c> is available), <c>a365.config.json</c> is preserved so the user
    /// can retry after fixing the issue.
    /// </summary>
    [Fact]
    public async Task ExecuteAllCleanup_OnPartialFailure_PreservesStaticConfig()
    {
        // Arrange — config with an AgentRegistrationId but no graphApiService; the registration
        // deletion is skipped with hasFailures = true, keeping cleanupSucceeded = false.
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

            // Assert -- exit-code contract: partial cleanup failures must return exit code 1 while
            // preserving a365.config.json so the operator can diagnose and retry.
            result.Should().Be(1,
                because: "failed resource deletion during full cleanup must exit 1 so callers and audit logs accurately reflect failure");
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
    public async Task CleanupInstance_WhenDeleteAgentIdentityFails_ExitsWithCode1PreservesConfigAndLogsFailedOutcome()
    {
        // Requirement update: instance cleanup routes identity SP and agent user deletion
        // through AgentBlueprintService (Graph DELETE) rather than 'az ad app delete'.
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-cleanup-inst-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDir = Environment.CurrentDirectory;
        var genPath = Path.Combine(tempDir, "a365.generated.config.json");
        var originalJson = """{"AgenticAppId":"37fc1c47-5eda-46ca-93b2-76baba49e605"}""";
        await File.WriteAllTextAsync(genPath, originalJson);

        var config = new Agent365Config
        {
            TenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520",
            AgentBlueprintDisplayName = "DemoBot Blueprint",
            AgentBlueprintId = "48e7c63c-15f8-42ff-9df9-7adb43889e34",
            AgenticAppId = "37fc1c47-5eda-46ca-93b2-76baba49e605",
            AgenticUserId = "6a0f6b0e-5d1c-4c0e-9a3b-2f7d8e9c1b42"
        };
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var loggedMessages = new List<string>();
        var logger = Substitute.For<ILogger<CleanupCommand>>();
        logger.When(l => l.Log(
                Arg.Any<LogLevel>(), Arg.Any<EventId>(), Arg.Any<object>(),
                Arg.Any<Exception?>(), Arg.Any<Func<object, Exception?, string>>()))
            .Do(ci => loggedMessages.Add(ci.ArgAt<object>(2)?.ToString() ?? string.Empty));

        var blueprintService = BuildAgentBlueprintService();
        blueprintService.DeleteAgentIdentityAsync(config.TenantId, config.AgenticAppId!, Arg.Any<CancellationToken>())
            .Returns(false);

        try
        {
            Environment.CurrentDirectory = tempDir;
            var command = CleanupCommand.CreateCommand(
                logger, _mockConfigService, _mockBackendConfigurator,
                _mockExecutor, blueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);

            var result = await command.InvokeAsync(["cleanup", "instance", "--yes"]);

            result.Should().Be(1,
                because: "a failed identity SP deletion must fail cleanup instance instead of reporting success (Rule 4)");
            (await File.ReadAllTextAsync(genPath)).Should().Be(originalJson,
                because: "generated configuration must be preserved when instance cleanup fails");
            loggedMessages.Should().Contain(m => m.Contains("outcome: failed", StringComparison.Ordinal),
                because: "forensic audit logs must record outcome: failed when deletion fails");
            loggedMessages.Should().NotContain(m => m.Contains("outcome: succeeded", StringComparison.Ordinal),
                because: "forensic audit logs must never claim succeeded after a deletion failure");
            await _mockExecutor.DidNotReceive().ExecuteAsync(
                "az", Arg.Is<string>(a => a.Contains("ad app delete")),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            Environment.CurrentDirectory = originalDir;
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CleanupAll_WhenAgentUserDeleteFails_DeletesUserBeforeIdentityPreservesConfigAndSucceedsOn404Retry()
    {
        // Requirement update: full cleanup uses AgentBlueprintService.DeleteAgentUserAsync (Graph beta
        // agentUser endpoint) rather than 'az ad user delete', deleting the agent user before its parent identity.
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-cleanup-retry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDir = Environment.CurrentDirectory;
        var configPath = Path.Combine(tempDir, "a365.config.json");
        var genPath = Path.Combine(tempDir, "a365.generated.config.json");
        await File.WriteAllTextAsync(configPath, """{"tenantId":"bc51ddf2-9c8b-45e7-8e08-c7ac238f6520"}""");
        await File.WriteAllTextAsync(genPath, """{"AgenticUserId":"6a0f6b0e-5d1c-4c0e-9a3b-2f7d8e9c1b42"}""");

        var config = new Agent365Config
        {
            TenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520",
            AgentBlueprintDisplayName = "DemoBot Blueprint",
            AgentBlueprintId = "48e7c63c-15f8-42ff-9df9-7adb43889e34",
            AgenticAppId = "37fc1c47-5eda-46ca-93b2-76baba49e605",
            AgenticUserId = "6a0f6b0e-5d1c-4c0e-9a3b-2f7d8e9c1b42"
        };
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var loggedMessages = new List<string>();
        var logger = Substitute.For<ILogger<CleanupCommand>>();
        logger.When(l => l.Log(
                Arg.Any<LogLevel>(), Arg.Any<EventId>(), Arg.Any<object>(),
                Arg.Any<Exception?>(), Arg.Any<Func<object, Exception?, string>>()))
            .Do(ci => loggedMessages.Add(ci.ArgAt<object>(2)?.ToString() ?? string.Empty));

        // Attempt 1: blueprint & identity delete succeed, agent user delete fails (e.g. AADSTS50020 auth error).
        var callOrder = new List<string>();
        var blueprintService = BuildAgentBlueprintService();
        blueprintService.DeleteAgentUserAsync(config.TenantId, config.AgenticUserId!, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callOrder.Add("DeleteAgentUser");
                return Task.FromResult(false);
            });
        blueprintService.DeleteAgentIdentityAsync(config.TenantId, config.AgenticAppId!, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callOrder.Add("DeleteAgentIdentity");
                return Task.FromResult(true);
            });

        try
        {
            Environment.CurrentDirectory = tempDir;
            var command = CleanupCommand.CreateCommand(
                logger, _mockConfigService, _mockBackendConfigurator,
                _mockExecutor, blueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);

            var firstResult = await command.InvokeAsync(["cleanup", "--yes"]);

            firstResult.Should().Be(1,
                because: "a failed agent user deletion (including AADSTS50020 auth failures) during full cleanup must return exit code 1");
            File.Exists(configPath).Should().BeTrue(
                because: "local static configuration must be preserved when agent user deletion fails");
            File.Exists(genPath).Should().BeTrue(
                because: "local generated configuration must be preserved when agent user deletion fails");
            callOrder.Should().Equal(["DeleteAgentUser", "DeleteAgentIdentity"],
                because: "full cleanup must delete the agent user before its parent agent identity SP");
            loggedMessages.Should().Contain(m => m.Contains("outcome: failed", StringComparison.Ordinal),
                because: "forensic audit logs must report outcome: failed on any resource deletion failure");
            await _mockExecutor.DidNotReceive().ExecuteAsync(
                "az", Arg.Is<string>(a => a.Contains("ad user delete")),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());

            // Attempt 2 (retry): Entra resources are already gone (HTTP 404 -> AlreadyAbsent).
            loggedMessages.Clear();
            var retryGraph = Substitute.ForPartsOf<GraphApiService>(
                Substitute.For<ILogger<GraphApiService>>(),
                _mockExecutor,
                (Func<Task<string?>>)(() => Task.FromResult<string?>(null)));
            retryGraph.GraphDeleteWithOutcomeAsync(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<bool>(), Arg.Any<IEnumerable<string>?>())
                .Returns(Task.FromResult(GraphApiService.GraphDeleteOutcome.AlreadyAbsent));
            var retryBlueprintService = new AgentBlueprintService(
                Substitute.For<ILogger<AgentBlueprintService>>(),
                retryGraph);
            var retryFic = Substitute.For<FederatedCredentialService>(
                Substitute.For<ILogger<FederatedCredentialService>>(),
                retryGraph);

            var retryCommand = CleanupCommand.CreateCommand(
                logger, _mockConfigService, _mockBackendConfigurator,
                _mockExecutor, retryBlueprintService, _mockConfirmationProvider, retryFic, _mockAuthValidator);

            var retryResult = await retryCommand.InvokeAsync(["cleanup", "--yes"]);

            retryResult.Should().Be(0,
                because: "retrying cleanup after a partial failure must treat Graph 404 responses as already-absent and succeed");
            File.Exists(genPath).Should().BeFalse(
                because: "once the retry succeeds cleanly, local generated config is backed up and removed");
            File.Exists(configPath).Should().BeFalse(
                because: "once the retry succeeds cleanly, local static config is backed up and removed");
            loggedMessages.Should().Contain(m => m.Contains("alreadyAbsentIdentitySps: 1", StringComparison.Ordinal)
                    && m.Contains("deletedIdentitySps: 0", StringComparison.Ordinal),
                because: "a 404 retry must count the identity SP under alreadyAbsentIdentitySps rather than deletedIdentitySps");
            loggedMessages.Should().Contain(m => m.Contains("Agent user was already absent in Entra ID", StringComparison.Ordinal),
                because: "a 404 agent user delete must report already-absent rather than claiming deletion");
            loggedMessages.Should().NotContain(m => m.Contains("Agent blueprint application deleted successfully", StringComparison.Ordinal),
                because: "a 404 blueprint delete must not emit contradictory 'deleted successfully' output");
        }
        finally
        {
            Environment.CurrentDirectory = originalDir;
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CleanupInstance_DeletesAgentUserBeforeIdentityServicePrincipal()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-cleanup-inst-order-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDir = Environment.CurrentDirectory;

        var config = new Agent365Config
        {
            TenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520",
            AgentBlueprintDisplayName = "DemoBot Blueprint",
            AgenticAppId = "37fc1c47-5eda-46ca-93b2-76baba49e605",
            AgenticUserId = "6a0f6b0e-5d1c-4c0e-9a3b-2f7d8e9c1b42"
        };
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var callOrder = new List<string>();
        var blueprintService = BuildAgentBlueprintService();
        blueprintService.DeleteAgentUserAsync(config.TenantId, config.AgenticUserId!, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callOrder.Add("DeleteAgentUser");
                return Task.FromResult(true);
            });
        blueprintService.DeleteAgentIdentityAsync(config.TenantId, config.AgenticAppId!, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callOrder.Add("DeleteAgentIdentity");
                return Task.FromResult(true);
            });

        try
        {
            Environment.CurrentDirectory = tempDir;
            var command = CleanupCommand.CreateCommand(
                _mockLogger, _mockConfigService, _mockBackendConfigurator,
                _mockExecutor, blueprintService, _mockConfirmationProvider, _federatedCredentialService, _mockAuthValidator);

            var result = await command.InvokeAsync(["cleanup", "instance", "--yes"]);

            result.Should().Be(0, because: "cleanup instance should succeed when both deletions succeed");
            callOrder.Should().Equal(["DeleteAgentUser", "DeleteAgentIdentity"],
                because: "cleanup instance must delete the agent user before its parent agent identity SP");
        }
        finally
        {
            Environment.CurrentDirectory = originalDir;
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAllCleanup_WhenLinkedIdentityDiscoveryFails_ExitsWithCode1AndPreservesLocalConfig()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"a365-cleanup-disc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDir = Environment.CurrentDirectory;
        var configPath = Path.Combine(tempDir, "a365.config.json");
        var genPath = Path.Combine(tempDir, "a365.generated.config.json");
        await File.WriteAllTextAsync(configPath, """{"tenantId":"bc51ddf2-9c8b-45e7-8e08-c7ac238f6520"}""");
        await File.WriteAllTextAsync(genPath, """{"agentBlueprintId":"48e7c63c-15f8-42ff-9df9-7adb43889e34"}""");

        var config = new Agent365Config
        {
            TenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520",
            AgentBlueprintDisplayName = "DemoBot Blueprint",
            AgentBlueprintId = "48e7c63c-15f8-42ff-9df9-7adb43889e34"
        };
        _mockConfigService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var blueprintService = BuildAgentBlueprintService();
        blueprintService.GetAgentInstancesForBlueprintAsync(
                config.TenantId, config.AgentBlueprintId!, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<AgentInstanceInfo>>(
                new InvalidOperationException("Simulated Graph discovery error")));

        try
        {
            Environment.CurrentDirectory = tempDir;
            var command = CleanupCommand.CreateCommand(
                _mockLogger, _mockConfigService, _mockBackendConfigurator,
                _mockExecutor, blueprintService, _mockConfirmationProvider, _federatedCredentialService,
                _mockAuthValidator, graphApiService: _graphApiService);

            var result = await command.InvokeAsync(["cleanup", "--yes"]);

            result.Should().Be(1,
                because: "failing to query linked agent identities must mark cleanup failed and return exit code 1");
            File.Exists(configPath).Should().BeTrue(
                because: "a365.config.json must be preserved when linked-identity discovery fails so the user can retry");
            File.Exists(genPath).Should().BeTrue(
                because: "a365.generated.config.json must be preserved when linked-identity discovery fails");
        }
        finally
        {
            Environment.CurrentDirectory = originalDir;
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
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
