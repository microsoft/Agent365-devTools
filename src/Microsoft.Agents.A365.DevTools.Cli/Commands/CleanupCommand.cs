// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.CommandLine;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Internal;
using Microsoft.Agents.A365.DevTools.Cli.Services.Requirements.RequirementChecks;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Commands.SetupSubcommands;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;

namespace Microsoft.Agents.A365.DevTools.Cli.Commands;

public class CleanupCommand
{
    private const string AgenticUsersKey = "agentic users";
    private const string IdentitySpsKey = "identity SPs";

    /// <summary>
    /// Returns the base requirement checks for cleanup operations:
    /// Azure authentication only.
    /// </summary>
    public static List<Services.Requirements.IRequirementCheck> GetBaseChecks(AzureAuthValidator auth)
        => [new AzureAuthRequirementCheck(auth)];

    public static Command CreateCommand(
        ILogger<CleanupCommand> logger,
        IConfigService configService,
        ITeamsGraphBackendConfigurator backendConfigurator,
        CommandExecutor executor,
        AgentBlueprintService agentBlueprintService,
        IConfirmationProvider confirmationProvider,
        FederatedCredentialService federatedCredentialService,
        AzureAuthValidator authValidator,
        GraphApiService? graphApiService = null,
        IBootstrapConfigResolver? resolver = null)
    {
        var cleanupCommand = new Command("cleanup", "Clean up ALL resources (blueprint, instance, Azure) - use subcommands for granular cleanup");

        var agentNameOption = new Option<string?>(
            new[] { "--agent-name", "-n" },
            description: "Agent base name used with 'setup all --agent-name'. When provided, no config file is required.\n" +
                         "Loads resource IDs from generated config in the current directory first, then falls back to the global generated config if available.");

        var tenantIdOption = new Option<string?>(
            "--tenant-id",
            description: "Azure AD tenant ID. Overrides auto-detection from 'az account show'. Use with --agent-name.");

        var yesOption = new Option<bool>(
            ["--yes", "-y"],
            description: "Skip confirmation prompts and proceed automatically");

        var verboseOption = new Option<bool>(
            ["--verbose", "-v"],
            description: "Enable verbose logging");

        var dryRunOption = new Option<bool>(
            "--dry-run",
            description: "Show resources that would be deleted without making any changes");

        cleanupCommand.AddOption(agentNameOption);
        cleanupCommand.AddOption(tenantIdOption);
        cleanupCommand.AddOption(yesOption);
        cleanupCommand.AddOption(verboseOption);
        cleanupCommand.AddOption(dryRunOption);

        // Set default handler for 'a365 cleanup' (without subcommand) - cleans up everything
        cleanupCommand.SetHandler(async (System.CommandLine.Invocation.InvocationContext context) =>
        {
            var configFile = new FileInfo("a365.config.json");
            var agentName = context.ParseResult.GetValueForOption(agentNameOption);
            var tenantIdFlag = context.ParseResult.GetValueForOption(tenantIdOption);
            var yes = context.ParseResult.GetValueForOption(yesOption);
            var dryRun = context.ParseResult.GetValueForOption(dryRunOption);
            _ = context.ParseResult.GetValueForOption(verboseOption); // consumed by Program.cs startup via args

            if (dryRun)
            {
                var dryRunConfig = await DryRunHelper.TryLoadConfigForDryRunAsync(
                    agentName, tenantIdFlag, configFile, resolver, configService, isCleanupMode: true, context.GetCancellationToken());

                logger.LogInformation("Dry run: a365 cleanup --dry-run");
                logger.LogInformation("");
                logger.LogInformation("Full cleanup preview (would run blueprint, azure, and instance steps):");
                if (!string.IsNullOrWhiteSpace(dryRunConfig?.AgentBlueprintId))
                {
                    logger.LogInformation("  Would delete blueprint application: {BlueprintDisplayName} ({BlueprintId})",
                        dryRunConfig.AgentBlueprintDisplayName, dryRunConfig.AgentBlueprintId);
                    if (!string.IsNullOrWhiteSpace(dryRunConfig.AgenticAppId))
                        logger.LogInformation("  Would delete agent identity SP: {SpId}", dryRunConfig.AgenticAppId);
                    if (!string.IsNullOrWhiteSpace(dryRunConfig.AgentInstanceId))
                        logger.LogInformation("  Would deregister agent instance: {InstanceId}", dryRunConfig.AgentInstanceId);
                    if (!string.IsNullOrWhiteSpace(dryRunConfig.BotId))
                        logger.LogInformation("  Would delete Azure Bot: {BotId}", dryRunConfig.BotId);
                }
                else
                {
                    logger.LogInformation("  Would delete: blueprint Entra ID application (if present)");
                    logger.LogInformation("  Would delete: agent identity service principal (if present)");
                    logger.LogInformation("  Would deregister: agent instance (if present)");
                    logger.LogInformation("  Would delete: Azure Bot (if present)");
                    logger.LogInformation("");
                    logger.LogInformation("  Pass --agent-name <name> to preview specific resource IDs.");
                }
                logger.LogInformation("");
                logger.LogInformation("No changes made. Run without --dry-run to proceed, or use a subcommand for granular cleanup:");
                logger.LogInformation("  a365 cleanup blueprint --dry-run");
                logger.LogInformation("  a365 cleanup azure     --dry-run");
                logger.LogInformation("  a365 cleanup instance  --dry-run");
                return;
            }

            // Generate correlation ID at workflow entry point
            var correlationId = HttpClientFactory.GenerateCorrelationId();
            logger.LogInformation("Starting cleanup (CorrelationId: {CorrelationId})", correlationId);

            Agent365Config? bootstrapConfig = null;
            if (!string.IsNullOrWhiteSpace(agentName))
            {
                bootstrapConfig = resolver != null
                    ? await resolver.ResolveAsync(agentName, tenantIdFlag, configFile, isCleanupMode: true, context.GetCancellationToken())
                    : await BuildBootstrapConfigForCleanupAsync(agentName, tenantIdFlag, executor, graphApiService, logger);
                if (bootstrapConfig is null)
                {
                    context.ExitCode = 1;
                    return;
                }
            }
            else
            {
                try
                {
                    bootstrapConfig = await LoadConfigAsync(configFile, logger, configService);
                }
                catch (ConfigFileNotFoundException ex)
                {
                    context.ExitCode = ex.ExitCode;
                    return;
                }
                if (bootstrapConfig is null)
                {
                    context.ExitCode = 1;
                    return;
                }
            }

            IConfirmationProvider effectiveConfirmationProvider = yes
                ? new NonInteractiveConfirmationProvider()
                : confirmationProvider;

            var allSucceeded = await ExecuteAllCleanupAsync(logger, configService, executor, agentBlueprintService, effectiveConfirmationProvider, federatedCredentialService, configFile, graphApiService, correlationId: correlationId, configOverride: bootstrapConfig, ct: context.GetCancellationToken());
            if (!allSucceeded)
            {
                context.ExitCode = 1;
            }
        });

        // Add subcommands for granular control
        cleanupCommand.AddCommand(CreateBlueprintCleanupCommand(logger, configService, backendConfigurator, executor, agentBlueprintService, confirmationProvider, federatedCredentialService, graphApiService: graphApiService, resolver: resolver));
        cleanupCommand.AddCommand(CreateAzureCleanupCommand(logger, configService, executor, authValidator, resolver: resolver));
        cleanupCommand.AddCommand(CreateInstanceCleanupCommand(logger, configService, executor, agentBlueprintService, resolver: resolver));

        return cleanupCommand;
    }

    private static Command CreateBlueprintCleanupCommand(
        ILogger<CleanupCommand> logger,
        IConfigService configService,
        ITeamsGraphBackendConfigurator backendConfigurator,
        CommandExecutor executor,
        AgentBlueprintService agentBlueprintService,
        IConfirmationProvider confirmationProvider,
        FederatedCredentialService federatedCredentialService,
        string? correlationId = null,
        GraphApiService? graphApiService = null,
        IBootstrapConfigResolver? resolver = null)
    {
        var command = new Command("blueprint", "Remove Entra ID blueprint application and service principal");

        var agentNameOption = new Option<string?>(
            new[] { "--agent-name", "-n" },
            description: "Agent base name. When provided, no config file is required.");

        var tenantIdOption = new Option<string?>(
            "--tenant-id",
            description: "Azure AD tenant ID. Overrides auto-detection. Use with --agent-name.");

        var verboseOption = new Option<bool>(
            new[] { "--verbose", "-v" },
            description: "Enable verbose logging");

        var endpointOnlyOption = new Option<bool>(
            new[] { "--endpoint-only" },
            description: "Delete only the messaging endpoint, keep the blueprint application");

        var m365Option = new Option<bool>(
            new[] { "--m365" },
            description: "Treat this agent as an M365 agent. Optional — --endpoint-only already clears the " +
                        "messaging endpoint via Teams Graph automatically. Ignored (with a warning) for full " +
                        "blueprint cleanup, since deleting the blueprint application removes the messaging " +
                        "endpoint on the server side.");

        var dryRunOption = new Option<bool>("--dry-run", "Show what would be deleted without making any changes");

        var yesOption = new Option<bool>(
            ["--yes", "-y"],
            description: "Skip confirmation prompts and proceed automatically");

        command.AddOption(agentNameOption);
        command.AddOption(tenantIdOption);
        command.AddOption(verboseOption);
        command.AddOption(dryRunOption);
        command.AddOption(endpointOnlyOption);
        command.AddOption(m365Option);
        command.AddOption(yesOption);

        command.SetHandler(async (System.CommandLine.Invocation.InvocationContext context) =>
        {
            var configFile = new FileInfo("a365.config.json");
            var agentName = context.ParseResult.GetValueForOption(agentNameOption);
            var tenantIdFlag = context.ParseResult.GetValueForOption(tenantIdOption);
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var dryRun = context.ParseResult.GetValueForOption(dryRunOption);
            var endpointOnly = context.ParseResult.GetValueForOption(endpointOnlyOption);
            var isM365 = context.ParseResult.GetValueForOption(m365Option);
            // Endpoint clearing goes through Teams Graph (the M365 path), so infer --m365 for
            // --endpoint-only — users shouldn't have to pass it (mirrors 'setup blueprint').
            if (endpointOnly)
                isM365 = true;
            var yes = context.ParseResult.GetValueForOption(yesOption);
            var ct = context.GetCancellationToken();

            // Dry-run: attempt config resolution gracefully so the flag works without a config file.
            if (dryRun)
            {
                var dryRunConfig = await DryRunHelper.TryLoadConfigForDryRunAsync(
                    agentName, tenantIdFlag, configFile, resolver, configService, isCleanupMode: true, ct);

                logger.LogInformation("Dry run: a365 cleanup blueprint --dry-run");
                logger.LogInformation("");
                if (!string.IsNullOrWhiteSpace(dryRunConfig?.AgentBlueprintId))
                {
                    logger.LogInformation("  Will delete blueprint application: {BlueprintDisplayName} ({BlueprintId})",
                        dryRunConfig.AgentBlueprintDisplayName, dryRunConfig.AgentBlueprintId);
                    if (!string.IsNullOrWhiteSpace(dryRunConfig.AgenticAppId))
                        logger.LogInformation("  Will delete agent identity SP: {SpId}", dryRunConfig.AgenticAppId);
                    if (!string.IsNullOrWhiteSpace(dryRunConfig.AgentInstanceId))
                        logger.LogInformation("  Will deregister agent instance: {InstanceId}", dryRunConfig.AgentInstanceId);
                }
                else
                {
                    logger.LogInformation("  Would delete: blueprint Entra ID application");
                    logger.LogInformation("  Would delete: agent identity service principal (if present)");
                    logger.LogInformation("  Would delete: agent instances linked to this blueprint (if any)");
                    logger.LogInformation("");
                    logger.LogInformation("  Pass --agent-name <name> to preview specific resource IDs.");
                }
                logger.LogInformation("");
                logger.LogInformation("No changes made. Run without --dry-run to proceed.");
                return;
            }

            try
            {
                Agent365Config? config;
                if (resolver != null)
                    config = await resolver.ResolveAsync(agentName, tenantIdFlag, configFile, isCleanupMode: true, ct);
                else
                    config = await LoadConfigAsync(configFile, logger, configService);
                if (config == null) { context.ExitCode = 1; return; }

                // Generate correlation ID at workflow entry point
                var correlationId = HttpClientFactory.GenerateCorrelationId();
                logger.LogInformation("Starting blueprint cleanup (CorrelationId: {CorrelationId})", correlationId);

                // Configure AgentBlueprintService with custom client app ID if available
                if (!string.IsNullOrWhiteSpace(config.ClientAppId))
                {
                    agentBlueprintService.CustomClientAppId = config.ClientAppId;
                }

                // Endpoint-only: clear just the messaging endpoint (--m365 is inferred above).
                if (endpointOnly)
                {
                    await ExecuteEndpointOnlyCleanupAsync(logger, config, backendConfigurator, correlationId: correlationId, ct: ct);
                    return;
                }

                // Full cleanup path — --m365 has no effect here because blueprint deletion cascades
                // the backend configuration on the server side. Warn the user so they aren't misled.
                if (isM365)
                {
                    logger.LogWarning(
                        "--m365 has no effect on full blueprint cleanup. The messaging endpoint is " +
                        "removed automatically when the blueprint is deleted. " +
                        "Use 'a365 cleanup blueprint --endpoint-only' to clear the endpoint " +
                        "while preserving the blueprint.");
                }

                // Full blueprint cleanup with cascade instance deletion
                logger.LogInformation("Starting blueprint cleanup...");

                if (string.IsNullOrWhiteSpace(config.AgentBlueprintId))
                {
                    logger.LogInformation("No blueprint application found to clean up");
                    return;
                }

                // Query for agent instances linked to this blueprint before showing preview
                logger.LogInformation("Querying for agent instances linked to blueprint...");
                List<AgentInstanceInfo> instances;
                try
                {
                    instances = (await agentBlueprintService.GetAgentInstancesForBlueprintAsync(
                        config.TenantId,
                        config.AgentBlueprintId))?.ToList() ?? new List<AgentInstanceInfo>();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to query agent instances for blueprint {BlueprintId}. Aborting cleanup.", config.AgentBlueprintId);
                    context.ExitCode = 1;
                    return;
                }

                // Show preview
                logger.LogDebug(
                    "Blueprint cleanup targets resolved (CorrelationId: {CorrelationId}, tenant: {TenantId}, agent: {AgentName}, blueprint: {BlueprintId}, identitySp: {IdentitySpId}, registration: {RegistrationId}, instance: {InstanceId}, linkedInstances: {LinkedCount}).",
                    correlationId,
                    LogRedactionService.RedactTenantId(config.TenantId),
                    LogRedactionService.RedactAgentName(config.AgentBlueprintDisplayName),
                    LogRedactionService.RedactObjectId(config.AgentBlueprintId),
                    LogRedactionService.RedactObjectId(config.AgenticAppId),
                    LogRedactionService.RedactObjectId(config.AgentRegistrationId),
                    LogRedactionService.RedactObjectId(config.AgentInstanceId),
                    instances.Count);
                logger.LogInformation("");
                logger.LogInformation("Blueprint Cleanup Preview:");
                logger.LogInformation("=============================");
                logger.LogInformation("Will delete Entra ID application: {BlueprintId}", config.AgentBlueprintId);
                logger.LogInformation("  Name: {DisplayName}", config.AgentBlueprintDisplayName);

                if (!string.IsNullOrWhiteSpace(config.AgenticAppId))
                {
                    logger.LogInformation("");
                    logger.LogInformation("Will also delete Agent Identity Service Principal: {SpId}", config.AgenticAppId);
                }
                if (!string.IsNullOrWhiteSpace(config.AgentInstanceId))
                {
                    logger.LogInformation("");
                    logger.LogInformation("Will also deregister Agent Instance: {InstanceId}", config.AgentInstanceId);
                }
                if (instances.Count > 0)
                {
                    logger.LogInformation("");
                    logger.LogInformation("Will also delete {Count} agent instance(s) linked to this blueprint:", instances.Count);
                    foreach (var instance in instances)
                    {
                        logger.LogInformation("  Instance: {DisplayName} (SP: {SpId})", instance.DisplayName ?? "(unnamed)", instance.IdentitySpId);
                        if (!string.IsNullOrWhiteSpace(instance.AgentUserId))
                            logger.LogInformation("    Agentic user: {UserId}", instance.AgentUserId);
                    }
                }

                logger.LogInformation("");

                IConfirmationProvider effectiveConfirmationProvider = yes
                    ? new NonInteractiveConfirmationProvider()
                    : confirmationProvider;
                if (!await effectiveConfirmationProvider.ConfirmAsync("Continue with blueprint cleanup? (y/N): "))
                {
                    logger.LogInformation("Cleanup cancelled by user");
                    return;
                }

                if (!string.IsNullOrWhiteSpace(config.AgenticAppId))
                {
                    logger.LogInformation("Deleting agent identity service principal {SpId}...", config.AgenticAppId);
                    var identityDeleted = await agentBlueprintService.DeleteAgentIdentityAsync(
                        config.TenantId,
                        config.AgenticAppId);

                    if (identityDeleted)
                    {
                        logger.LogInformation("Agent identity service principal deleted");
                        config.AgenticAppId = string.Empty;
                        await configService.SaveStateAsync(config);
                    }
                    else
                    {
                        logger.LogWarning("Failed to delete agent identity service principal {SpId} -- will continue with cleanup", config.AgenticAppId);
                    }
                }

                if (!string.IsNullOrWhiteSpace(config.AgentRegistrationId))
                {
                    if (graphApiService is null)
                    {
                        logger.LogWarning("Agent registration deletion skipped (GraphApiService not available). Delete registration {RegistrationId} manually.", config.AgentRegistrationId);
                    }
                    else
                    {
                        logger.LogInformation("Deleting agent registration {RegistrationId} via Graph API...", config.AgentRegistrationId);
                        var registrationDeleted = await graphApiService.DeleteAgentRegistrationAsync(
                            config.TenantId,
                            config.AgentRegistrationId,
                            ct);

                        if (registrationDeleted)
                        {
                            logger.LogInformation("Agent registration deleted");
                            config.AgentRegistrationId = string.Empty;
                            await configService.SaveStateAsync(config);
                        }
                        else
                        {
                            logger.LogWarning("Failed to delete agent registration {RegistrationId} -- will continue with cleanup", config.AgentRegistrationId);
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(config.AgentInstanceId))
                {
                    if (graphApiService is null)
                    {
                        logger.LogWarning("Agent instance deletion skipped (GraphApiService not available). Delete instance {InstanceId} manually via the M365 Admin Center.", config.AgentInstanceId);
                    }
                    else
                    {
                        logger.LogInformation("Deleting agent instance {InstanceId} from Agent Registry...", config.AgentInstanceId);
                        var instanceDeleted = await graphApiService.DeleteAgentInstanceAsync(
                            config.TenantId,
                            config.AgentInstanceId,
                            ct);

                        if (instanceDeleted)
                        {
                            logger.LogInformation("Agent instance deleted from registry");
                            config.AgentInstanceId = string.Empty;
                            await configService.SaveStateAsync(config);
                        }
                        else
                        {
                            logger.LogWarning("Failed to delete agent instance {InstanceId} -- will continue with blueprint deletion", config.AgentInstanceId);
                        }
                    }
                }

                // Delete instances first (warn and continue on failure)
                var failedResources = new Dictionary<string, List<string>>
                {
                    [AgenticUsersKey] = new List<string>(),
                    [IdentitySpsKey] = new List<string>()
                };

                foreach (var instance in instances)
                {
                    // Delete agentic user before identity SP
                    if (!string.IsNullOrWhiteSpace(instance.AgentUserId))
                    {
                        logger.LogInformation("Deleting agentic user {UserId} for instance {DisplayName}...",
                            instance.AgentUserId, instance.DisplayName ?? instance.IdentitySpId);

                        var userDeleted = await agentBlueprintService.DeleteAgentUserAsync(
                            config.TenantId,
                            instance.AgentUserId);

                        if (!userDeleted)
                        {
                            logger.LogWarning("Failed to delete agentic user {UserId} -- will continue", instance.AgentUserId);
                            failedResources[AgenticUsersKey].Add(instance.AgentUserId!);
                        }
                        else
                        {
                            logger.LogInformation("Agentic user deleted");
                        }
                    }

                    // Delete identity SP
                    logger.LogInformation("Deleting agent identity SP {SpId} for instance {DisplayName}...",
                        instance.IdentitySpId, instance.DisplayName ?? instance.IdentitySpId);

                    var spDeleted = await agentBlueprintService.DeleteAgentIdentityAsync(
                        config.TenantId,
                        instance.IdentitySpId);

                    if (!spDeleted)
                    {
                        logger.LogWarning("Failed to delete agent identity SP {SpId} -- will continue", instance.IdentitySpId);
                        failedResources[IdentitySpsKey].Add(instance.IdentitySpId);
                    }
                    else
                    {
                        logger.LogInformation("Agent identity SP deleted");
                    }
                }

                // Delete federated credentials first before deleting the blueprint
                logger.LogInformation("");
                logger.LogInformation("Deleting federated credentials from blueprint...");

                // Configure FederatedCredentialService with custom client app ID if available
                if (!string.IsNullOrWhiteSpace(config.ClientAppId))
                    federatedCredentialService.CustomClientAppId = config.ClientAppId;

                var ficsDeleted = await federatedCredentialService.DeleteAllFederatedCredentialsAsync(
                    config.TenantId,
                    config.AgentBlueprintId);

                if (!ficsDeleted)
                {
                    logger.LogWarning("Some federated credentials may not have been deleted successfully");
                    logger.LogWarning("Continuing with blueprint deletion...");
                }
                else
                {
                    logger.LogInformation("Federated credentials deleted successfully");
                }

                // Delete the agent blueprint
                logger.LogInformation("");
                logger.LogInformation("Deleting agent blueprint application...");
                var deleted = await agentBlueprintService.DeleteAgentBlueprintAsync(
                    config.TenantId,
                    config.AgentBlueprintId);

                if (!deleted)
                {
                    logger.LogDebug(
                        "Blueprint cleanup finished (CorrelationId: {CorrelationId}, tenant: {TenantId}, blueprint: {BlueprintId}, outcome: failed, orphanedUsers: {OrphanedUsers}, orphanedSps: {OrphanedSps}).",
                        correlationId,
                        LogRedactionService.RedactTenantId(config.TenantId),
                        LogRedactionService.RedactObjectId(config.AgentBlueprintId),
                        failedResources[AgenticUsersKey].Count,
                        failedResources[IdentitySpsKey].Count);
                    logger.LogWarning("");
                    logger.LogWarning("Blueprint deletion failed. The blueprint still exists in Entra ID.");
                    PrintOrphanSummary(logger, failedResources);
                    if (!HasOrphanedResources(failedResources))
                    {
                        logger.LogWarning("All agent instances were deleted. Retry 'a365 cleanup blueprint' or delete the blueprint manually via the Entra portal or Graph API.");
                    }
                    context.ExitCode = 1;
                    return;
                }

                var blueprintOutcome = agentBlueprintService.LastBlueprintDeleteOutcome == GraphApiService.GraphDeleteOutcome.AlreadyAbsent
                    ? "already-absent"
                    : "deleted";
                logger.LogDebug(
                    "Blueprint cleanup finished (CorrelationId: {CorrelationId}, tenant: {TenantId}, blueprint: {BlueprintId}, outcome: {Outcome}, orphanedUsers: {OrphanedUsers}, orphanedSps: {OrphanedSps}).",
                    correlationId,
                    LogRedactionService.RedactTenantId(config.TenantId),
                    LogRedactionService.RedactObjectId(config.AgentBlueprintId),
                    blueprintOutcome,
                    failedResources[AgenticUsersKey].Count,
                    failedResources[IdentitySpsKey].Count);
                logger.LogInformation(blueprintOutcome == "already-absent"
                    ? "Agent blueprint application was already absent in Entra ID"
                    : "Agent blueprint application deleted successfully");

                // The messaging endpoint is a child resource of the blueprint and is removed on the
                // server side when the blueprint is deleted. No separate clear call is needed here.
                // Use `a365 cleanup blueprint --endpoint-only` to clear just the messaging endpoint
                // while preserving the blueprint.
                PrintOrphanSummary(logger, failedResources);

                // Clear configuration after successful blueprint deletion
                logger.LogInformation("");
                logger.LogInformation("Clearing blueprint data from local configuration...");

                config.AgentBlueprintId = string.Empty;
                config.AgentBlueprintClientSecret = string.Empty;
                config.AgenticAppId = string.Empty;
                config.AgentInstanceId = string.Empty;
                config.ResourceConsents.Clear();

                await configService.SaveStateAsync(config);
                logger.LogInformation("Local configuration cleared");

                if (!HasOrphanedResources(failedResources))
                {
                    logger.LogInformation("");
                    logger.LogInformation("Blueprint cleanup completed successfully!");
                }
            }
            catch (ConfigFileNotFoundException ex)
            {
                context.ExitCode = ex.ExitCode;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Blueprint cleanup failed");
                context.ExitCode = 1;
            }
        });

        return command;
    }

    /// <summary>
    /// Returns the requirement checks for the <c>cleanup azure</c> subcommand.
    /// </summary>
    internal static List<Services.Requirements.IRequirementCheck> GetAzureCleanupChecks(AzureAuthValidator auth)
        => GetBaseChecks(auth);

    private static Command CreateAzureCleanupCommand(
        ILogger<CleanupCommand> logger,
        IConfigService configService,
        CommandExecutor executor,
        AzureAuthValidator authValidator,
        IBootstrapConfigResolver? resolver = null)
    {
        var command = new Command("azure", "Remove Azure resources (App Service, App Service Plan)");

        var agentNameOption = new Option<string?>(
            new[] { "--agent-name", "-n" },
            description: "Agent base name. When provided, no config file is required.");

        var tenantIdOption = new Option<string?>(
            "--tenant-id",
            description: "Azure AD tenant ID. Overrides auto-detection. Use with --agent-name.");

        var verboseOption = new Option<bool>(
            new[] { "--verbose", "-v" },
            description: "Enable verbose logging");

        var dryRunOption = new Option<bool>("--dry-run", "Show resources that would be deleted without making any changes");

        var yesOption = new Option<bool>(
            ["--yes", "-y"],
            description: "Skip confirmation prompts and proceed automatically");

        command.AddOption(agentNameOption);
        command.AddOption(tenantIdOption);
        command.AddOption(verboseOption);
        command.AddOption(dryRunOption);
        command.AddOption(yesOption);

        command.SetHandler(async (System.CommandLine.Invocation.InvocationContext context) =>
        {
            var configFile = new FileInfo("a365.config.json");
            var agentName = context.ParseResult.GetValueForOption(agentNameOption);
            var tenantIdFlag = context.ParseResult.GetValueForOption(tenantIdOption);
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var dryRun = context.ParseResult.GetValueForOption(dryRunOption);
            var yes = context.ParseResult.GetValueForOption(yesOption);
            var ct = context.GetCancellationToken();

            // Dry-run: attempt config resolution gracefully so the flag works without a config file.
            if (dryRun)
            {
                var dryRunConfig = await DryRunHelper.TryLoadConfigForDryRunAsync(
                    agentName, tenantIdFlag, configFile, resolver, configService, isCleanupMode: true, ct);

                logger.LogInformation("Dry run: a365 cleanup azure --dry-run");
                logger.LogInformation("");
                logger.LogInformation("Azure Cleanup Preview:");
                logger.LogInformation("=========================");
                if (!string.IsNullOrWhiteSpace(dryRunConfig?.BotId))
                    logger.LogInformation("    Azure Bot: {BotId}", dryRunConfig!.BotId);
                else
                    logger.LogInformation("    Azure Bot (if present — pass --agent-name to preview)");
                logger.LogInformation("");
                logger.LogInformation("No changes made. Run without --dry-run to proceed.");
                return;
            }

            try
            {
                Agent365Config? config;
                if (resolver != null)
                    config = await resolver.ResolveAsync(agentName, tenantIdFlag, configFile, isCleanupMode: true, ct);
                else
                    config = await LoadConfigAsync(configFile, logger, configService);
                if (config == null) { context.ExitCode = 1; return; }

                var azureCorrelationId = HttpClientFactory.GenerateCorrelationId();
                logger.LogDebug(
                    "Starting Azure cleanup (CorrelationId: {CorrelationId}, tenant: {TenantId}, agent: {AgentName}, bot: {BotId}).",
                    azureCorrelationId,
                    LogRedactionService.RedactTenantId(config.TenantId),
                    LogRedactionService.RedactAgentName(config.AgentBlueprintDisplayName),
                    LogRedactionService.RedactObjectId(config.BotId));
                logger.LogInformation("Starting Azure cleanup...");

                var checks = GetAzureCleanupChecks(authValidator);
                await RequirementsSubcommand.RunChecksOrExitAsync(checks, config, logger, ct);

                logger.LogInformation("");
                logger.LogInformation("Azure Cleanup Preview:");
                logger.LogInformation("=========================");
                if (!string.IsNullOrWhiteSpace(config.BotId))
                    logger.LogInformation("    Azure Bot: {BotId}", config.BotId);
                logger.LogInformation("");

                if (yes)
                {
                    logger.LogInformation("Skipping confirmation (--yes).");
                }
                else
                {
                    Console.Write("Continue with Azure cleanup? (y/N): ");
                    var response = Console.ReadLine()?.Trim().ToLowerInvariant();
                    if (response != "y" && response != "yes")
                    {
                        logger.LogInformation("Cleanup cancelled by user");
                        return;
                    }
                }

                logger.LogInformation("No Azure Web App resources to clean up.");
                logger.LogInformation("Azure infrastructure is managed externally.");
                logger.LogInformation("Azure cleanup completed!");
            }
            catch (ConfigFileNotFoundException ex)
            {
                context.ExitCode = ex.ExitCode;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Azure cleanup failed with exception");
                context.ExitCode = 1;
            }
        });

        return command;
    }

    private static Command CreateInstanceCleanupCommand(
        ILogger<CleanupCommand> logger,
        IConfigService configService,
        CommandExecutor executor,
        AgentBlueprintService agentBlueprintService,
        IBootstrapConfigResolver? resolver = null)
    {
        var command = new Command("instance", "Remove agent instance identity and user from Entra ID");

        var agentNameOption = new Option<string?>(
            new[] { "--agent-name", "-n" },
            description: "Agent base name. When provided, no config file is required.");

        var tenantIdOption = new Option<string?>(
            "--tenant-id",
            description: "Azure AD tenant ID. Overrides auto-detection. Use with --agent-name.");

        var verboseOption = new Option<bool>(
            new[] { "--verbose", "-v" },
            description: "Enable verbose logging");

        var dryRunOption = new Option<bool>("--dry-run", "Show what would be deleted without making any changes");

        var yesOption = new Option<bool>(
            ["--yes", "-y"],
            description: "Skip confirmation prompts and proceed automatically");

        command.AddOption(agentNameOption);
        command.AddOption(tenantIdOption);
        command.AddOption(verboseOption);
        command.AddOption(dryRunOption);
        command.AddOption(yesOption);

        command.SetHandler(async (System.CommandLine.Invocation.InvocationContext context) =>
        {
            var configFile = new FileInfo("a365.config.json");
            var agentName = context.ParseResult.GetValueForOption(agentNameOption);
            var tenantIdFlag = context.ParseResult.GetValueForOption(tenantIdOption);
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var dryRun = context.ParseResult.GetValueForOption(dryRunOption);
            var yes = context.ParseResult.GetValueForOption(yesOption);
            var ct = context.GetCancellationToken();

            // Dry-run: attempt config resolution gracefully so the flag works without a config file.
            if (dryRun)
            {
                var dryRunConfig = await DryRunHelper.TryLoadConfigForDryRunAsync(
                    agentName, tenantIdFlag, configFile, resolver, configService, isCleanupMode: true, ct);

                logger.LogInformation("Dry run: a365 cleanup instance --dry-run");
                logger.LogInformation("");
                logger.LogInformation("  Would delete the following resources:");
                if (!string.IsNullOrWhiteSpace(dryRunConfig?.AgenticAppId))
                    logger.LogInformation("    Agent Identity Service Principal: {SpId}", dryRunConfig.AgenticAppId);
                else
                    logger.LogInformation("    Agent Identity Service Principal (if present)");
                if (!string.IsNullOrWhiteSpace(dryRunConfig?.AgenticUserId))
                    logger.LogInformation("    Agent User: {UserId}", dryRunConfig.AgenticUserId);
                else
                    logger.LogInformation("    Agent User (if present)");
                logger.LogInformation("    Generated configuration file (instance fields)");
                if (dryRunConfig == null)
                {
                    logger.LogInformation("");
                    logger.LogInformation("  Pass --agent-name <name> to preview specific resource IDs.");
                }
                logger.LogInformation("");
                logger.LogInformation("No changes made. Run without --dry-run to proceed.");
                return;
            }

            try
            {
                Agent365Config? config;
                if (resolver != null)
                    config = await resolver.ResolveAsync(agentName, tenantIdFlag, configFile, isCleanupMode: true, ct);
                else
                    config = await LoadConfigAsync(configFile, logger, configService);
                if (config == null) { context.ExitCode = 1; return; }

                var instanceCorrelationId = HttpClientFactory.GenerateCorrelationId();
                logger.LogDebug(
                    "Starting instance cleanup (CorrelationId: {CorrelationId}, tenant: {TenantId}, agent: {AgentName}, identitySp: {IdentitySpId}, agentUser: {AgentUserId}).",
                    instanceCorrelationId,
                    LogRedactionService.RedactTenantId(config.TenantId),
                    LogRedactionService.RedactAgentName(config.AgentBlueprintDisplayName),
                    LogRedactionService.RedactObjectId(config.AgenticAppId),
                    LogRedactionService.RedactObjectId(config.AgenticUserId));
                logger.LogInformation("Starting instance cleanup...");

                logger.LogInformation("");
                logger.LogInformation("Instance Cleanup Preview:");
                logger.LogInformation("============================");
                logger.LogInformation("Will delete the following resources:");

                if (!string.IsNullOrWhiteSpace(config.AgenticAppId))
                    logger.LogInformation("    Agent Identity Service Principal: {SpId}", config.AgenticAppId);
                if (!string.IsNullOrWhiteSpace(config.AgenticUserId))
                    logger.LogInformation("    Agent User: {UserId}", config.AgenticUserId);
                logger.LogInformation("    Generated configuration file");
                logger.LogInformation("");

                if (yes)
                {
                    logger.LogInformation("Skipping confirmation (--yes).");
                }
                else
                {
                    Console.Write("Continue with instance cleanup? (y/N): ");
                    var response = Console.ReadLine()?.Trim().ToLowerInvariant();
                    if (response != "y" && response != "yes")
                    {
                        logger.LogInformation("Cleanup cancelled by user");
                        return;
                    }
                }

                var instanceHasFailures = false;

                if (!string.IsNullOrWhiteSpace(config.ClientAppId))
                    agentBlueprintService.CustomClientAppId = config.ClientAppId;

                // Delete agent user before its parent agent identity service principal via Graph.
                if (!string.IsNullOrWhiteSpace(config.AgenticUserId))
                {
                    var agentUserId = CommandArgumentGuard.RequireGuid(config.AgenticUserId, nameof(config.AgenticUserId));
                    logger.LogInformation("Deleting agent user...");
                    var userDeleted = await agentBlueprintService.DeleteAgentUserAsync(config.TenantId, agentUserId, ct);
                    if (userDeleted)
                    {
                        logger.LogInformation(
                            agentBlueprintService.LastUserDeleteOutcome == GraphApiService.GraphDeleteOutcome.AlreadyAbsent
                                ? "Agent user was already absent in Entra ID"
                                : "Agent user deleted");
                    }
                    else
                    {
                        logger.LogWarning("Failed to delete agent user {UserId}", agentUserId);
                        instanceHasFailures = true;
                    }
                }

                // Delete agent identity service principal via Graph (handles SP object ID and 404 retries).
                if (!string.IsNullOrWhiteSpace(config.AgenticAppId))
                {
                    var identitySpId = CommandArgumentGuard.RequireGuid(config.AgenticAppId, nameof(config.AgenticAppId));
                    logger.LogInformation("Deleting agent identity service principal...");
                    var spDeleted = await agentBlueprintService.DeleteAgentIdentityAsync(config.TenantId, identitySpId, ct);
                    if (spDeleted)
                    {
                        logger.LogInformation(
                            agentBlueprintService.LastIdentityDeleteOutcome == GraphApiService.GraphDeleteOutcome.AlreadyAbsent
                                ? "Agent identity service principal was already absent in Entra ID"
                                : "Agent identity service principal deleted");
                    }
                    else
                    {
                        logger.LogWarning("Failed to delete agent identity service principal {SpId}", identitySpId);
                        instanceHasFailures = true;
                    }
                }

                if (instanceHasFailures)
                {
                    logger.LogDebug(
                        "Instance cleanup finished (CorrelationId: {CorrelationId}, tenant: {TenantId}, agent: {AgentName}, outcome: failed).",
                        instanceCorrelationId,
                        LogRedactionService.RedactTenantId(config.TenantId),
                        LogRedactionService.RedactAgentName(config.AgentBlueprintDisplayName));
                    logger.LogWarning("Instance cleanup failed for one or more resources. Generated configuration preserved.");
                    context.ExitCode = 1;
                    return;
                }

                // Clear instance-related fields from generated config while preserving blueprint data
                var generatedConfigPath = "a365.generated.config.json";
                if (File.Exists(generatedConfigPath))
                {
                    logger.LogInformation("Clearing instance data from generated configuration...");
                    
                    // Load current config
                    var generatedConfigJson = await File.ReadAllTextAsync(generatedConfigPath);
                    var generatedConfig = JsonSerializer.Deserialize<JsonElement>(generatedConfigJson);
                    
                    // Create new config with instance fields cleared
                    var updatedConfig = new Dictionary<string, object?>();
                    
                    // Copy all existing properties
                    foreach (var property in generatedConfig.EnumerateObject())
                    {
                        updatedConfig[property.Name] = JsonSerializer.Deserialize<object>(property.Value);
                    }
                    
                    // Clear instance-specific fields
                    updatedConfig["AgenticAppId"] = null;
                    updatedConfig["AgenticUserId"] = null;
                    updatedConfig["agentUserPrincipalName"] = null;
                    updatedConfig["agentIdentityConsentUrlGraph"] = null;
                    updatedConfig["agentIdentityConsentUrlBlueprint"] = null;
                    updatedConfig["consent1Granted"] = false;
                    updatedConfig["consent3Granted"] = false;
                    updatedConfig["lastUpdated"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ");
                    
                    // Save updated config
                    var options = new JsonSerializerOptions { WriteIndented = true };
                    var updatedJson = JsonSerializer.Serialize(updatedConfig, options);
                    await File.WriteAllTextAsync(generatedConfigPath, updatedJson);
                    
                    logger.LogInformation("Instance data cleared from generated configuration (blueprint data preserved)");
                }
                else
                {
                    logger.LogInformation("No generated configuration file found");
                }

                logger.LogDebug(
                    "Instance cleanup finished (CorrelationId: {CorrelationId}, tenant: {TenantId}, agent: {AgentName}, outcome: succeeded).",
                    instanceCorrelationId,
                    LogRedactionService.RedactTenantId(config.TenantId),
                    LogRedactionService.RedactAgentName(config.AgentBlueprintDisplayName));
                logger.LogInformation("Instance cleanup completed");
            }
            catch (ConfigFileNotFoundException ex)
            {
                context.ExitCode = ex.ExitCode;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Instance cleanup failed: {Message}", ex.Message);
                context.ExitCode = 1;
            }
        });

        return command;
    }

    // Shared method for complete cleanup logic - used by both default handler and 'all' subcommand
    private static async Task<bool> ExecuteAllCleanupAsync(
        ILogger<CleanupCommand> logger,
        IConfigService configService,
        CommandExecutor executor,
        AgentBlueprintService agentBlueprintService,
        IConfirmationProvider confirmationProvider,
        FederatedCredentialService federatedCredentialService,
        FileInfo? configFile,
        GraphApiService? graphApiService = null,
        string? correlationId = null,
        Agent365Config? configOverride = null,
        CancellationToken ct = default)
    {
        var cleanupSucceeded = false;
        var hasFailures = false;
        var userCancelled = false;
        try
        {
            logger.LogInformation("Starting complete cleanup...");

            var config = configOverride ?? await LoadConfigAsync(configFile, logger, configService);
            if (config == null) return false;
            
            // Configure AgentBlueprintService with custom client app ID if available
            if (!string.IsNullOrWhiteSpace(config.ClientAppId))
            {
                agentBlueprintService.CustomClientAppId = config.ClientAppId;
            }

            logger.LogDebug(
                "Complete cleanup targets resolved (CorrelationId: {CorrelationId}, tenant: {TenantId}, agent: {AgentName}, blueprint: {BlueprintId}, blueprintSp: {BlueprintSpId}, identitySp: {IdentitySpId}, registration: {RegistrationId}, instance: {InstanceId}, agentUser: {AgentUserId}).",
                correlationId ?? "(none)",
                LogRedactionService.RedactTenantId(config.TenantId),
                LogRedactionService.RedactAgentName(config.AgentBlueprintDisplayName),
                LogRedactionService.RedactObjectId(config.AgentBlueprintId),
                LogRedactionService.RedactObjectId(config.AgentBlueprintServicePrincipalObjectId),
                LogRedactionService.RedactObjectId(config.AgenticAppId),
                LogRedactionService.RedactObjectId(config.AgentRegistrationId),
                LogRedactionService.RedactObjectId(config.AgentInstanceId),
                LogRedactionService.RedactObjectId(config.AgenticUserId));

            logger.LogInformation("");
            logger.LogInformation("Complete Cleanup Preview:");
            logger.LogInformation("============================");
            logger.LogInformation("WARNING: ALL RESOURCES WILL BE DELETED:");
            if (!string.IsNullOrWhiteSpace(config.AgentBlueprintId))
                logger.LogInformation("    Blueprint Application: {BlueprintId}", config.AgentBlueprintId);
            if (!string.IsNullOrWhiteSpace(config.AgentBlueprintServicePrincipalObjectId))
                logger.LogInformation("    Blueprint Service Principal: {SpId}", config.AgentBlueprintServicePrincipalObjectId);
            if (!string.IsNullOrWhiteSpace(config.AgenticAppId))
                logger.LogInformation("    Agent Identity Service Principal: {SpId}", config.AgenticAppId);
            if (!string.IsNullOrWhiteSpace(config.AgentRegistrationId))
                logger.LogInformation("    Agent Registration (AgentX): {RegistrationId}", config.AgentRegistrationId);
            if (!string.IsNullOrWhiteSpace(config.AgentInstanceId))
                logger.LogInformation("    Agent Registry Instance: {InstanceId}", config.AgentInstanceId);
            if (!string.IsNullOrWhiteSpace(config.AgenticUserId))
                logger.LogInformation("    Agent User: {UserId}", config.AgenticUserId);
            if (!string.IsNullOrWhiteSpace(config.BotName))
                logger.LogInformation("    Azure Messaging Endpoint: {BotName}", config.BotName);
            var previewLocalGen = Path.Combine(Environment.CurrentDirectory, "a365.generated.config.json");
            var previewGlobalGen = Path.Combine(ConfigService.GetGlobalConfigDirectory(), "a365.generated.config.json");
            if (File.Exists(previewLocalGen) || File.Exists(previewGlobalGen))
                logger.LogInformation("    Generated configuration file");
            logger.LogInformation("");

            if (!await confirmationProvider.ConfirmAsync("Are you sure you want to DELETE ALL resources? (y/N): "))
            {
                logger.LogInformation("Cleanup cancelled by user");
                userCancelled = true;
                return true;
            }
            
            if (!await confirmationProvider.ConfirmWithTypedResponseAsync("Type 'DELETE' to confirm: ", "DELETE"))
            {
                logger.LogInformation("Cleanup cancelled - confirmation not received");
                userCancelled = true;
                return true;
            }

            logger.LogInformation("Starting complete cleanup...");

            // 1a. For non-DW blueprint flow: delete AgentX agent registration before blueprint
            if (!string.IsNullOrWhiteSpace(config.AgentRegistrationId))
            {
                if (graphApiService is null)
                {
                    logger.LogWarning("Agent registration deletion skipped (GraphApiService not available). Delete registration {RegistrationId} manually.", config.AgentRegistrationId);
                    hasFailures = true;
                }
                else
                {
                    logger.LogInformation("Deleting agent registration {RegistrationId} via Graph API...", config.AgentRegistrationId);
                    var registrationDeleted = await graphApiService.DeleteAgentRegistrationAsync(
                        config.TenantId,
                        config.AgentRegistrationId,
                        ct);

                    if (registrationDeleted)
                    {
                        logger.LogInformation("Agent registration deleted");
                        config.AgentRegistrationId = string.Empty;
                    }
                    else
                    {
                        logger.LogWarning("Failed to delete agent registration {RegistrationId} -- will continue with blueprint deletion", config.AgentRegistrationId);
                        hasFailures = true;
                    }
                }
            }

            // 1b. For non-DW blueprint flow: delete Agent Registry instance before blueprint
            if (!string.IsNullOrWhiteSpace(config.AgentInstanceId))
            {
                if (graphApiService is null)
                {
                    logger.LogWarning("Agent instance deletion skipped (GraphApiService not available). Delete instance {InstanceId} manually via the M365 Admin Center.", config.AgentInstanceId);
                    hasFailures = true;
                }
                else
                {
                    logger.LogInformation("Deleting agent instance {InstanceId} from Agent Registry...", config.AgentInstanceId);
                    var instanceDeleted = await graphApiService.DeleteAgentInstanceAsync(
                        config.TenantId,
                        config.AgentInstanceId,
                        ct);

                    if (instanceDeleted)
                    {
                        logger.LogInformation("Agent instance deleted from registry");
                        config.AgentInstanceId = string.Empty;
                    }
                    else
                    {
                        logger.LogWarning("Failed to delete agent instance {InstanceId} -- will continue with blueprint deletion", config.AgentInstanceId);
                        hasFailures = true;
                    }
                }
            }

            // 1. Delete federated credentials from agent blueprint (if exists)
            if (!string.IsNullOrWhiteSpace(config.AgentBlueprintId))
            {
                logger.LogInformation("Deleting federated credentials from blueprint...");
                
                // Configure FederatedCredentialService with custom client app ID if available
                if (!string.IsNullOrWhiteSpace(config.ClientAppId))
                {
                    federatedCredentialService.CustomClientAppId = config.ClientAppId;
                }
                
                var ficsDeleted = await federatedCredentialService.DeleteAllFederatedCredentialsAsync(
                    config.TenantId,
                    config.AgentBlueprintId);

                if (!ficsDeleted)
                {
                    logger.LogWarning("Some federated credentials may not have been deleted successfully");
                    logger.LogWarning("Continuing with blueprint deletion...");
                    hasFailures = true;
                }
                else
                {
                    logger.LogInformation("Federated credentials deleted successfully");
                }
            }

            // 2. Delete agent blueprint application
            if (!string.IsNullOrWhiteSpace(config.AgentBlueprintId))
            {
                logger.LogInformation("Deleting agent blueprint application...");
                var deleted = await agentBlueprintService.DeleteAgentBlueprintAsync(
                    config.TenantId,
                    config.AgentBlueprintId);

                if (deleted)
                {
                    logger.LogInformation(
                        agentBlueprintService.LastBlueprintDeleteOutcome == GraphApiService.GraphDeleteOutcome.AlreadyAbsent
                            ? "Agent blueprint application was already absent in Entra ID"
                            : "Agent blueprint application deleted successfully");
                }
                else
                {
                    logger.LogWarning("Failed to delete agent blueprint application (will continue with other resources)");
                    hasFailures = true;
                }
            }

            // 3. Delete agent user before its parent agent identity service principal(s).
            var deletedUserIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(config.AgenticUserId))
            {
                var agentUserId = CommandArgumentGuard.RequireGuid(config.AgenticUserId, nameof(config.AgenticUserId));
                logger.LogInformation("Deleting agent user...");
                var userDeleted = await agentBlueprintService.DeleteAgentUserAsync(config.TenantId, agentUserId, ct);
                if (userDeleted)
                {
                    deletedUserIds.Add(agentUserId);
                    logger.LogInformation(
                        agentBlueprintService.LastUserDeleteOutcome == GraphApiService.GraphDeleteOutcome.AlreadyAbsent
                            ? "Agent user was already absent in Entra ID"
                            : "Agent user deleted");
                }
                else
                {
                    logger.LogWarning("Failed to delete agent user {UserId}", agentUserId);
                    hasFailures = true;
                }
            }

            // 4. Delete agent identity service principal(s).
            // First delete the one recorded in config (fast path, no extra Graph query).
            // Then query Entra for any additional identities linked to the blueprint that
            // may not be in config -- mirrors what 'cleanup blueprint' does, and handles the
            // case where AgenticAppId is missing (e.g. bootstrap cleanup without --agent-name).
            var deletedIdentityIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var confirmedDeletedIdentitySps = 0;
            var alreadyAbsentIdentitySps = 0;
            if (!string.IsNullOrWhiteSpace(config.AgenticAppId))
            {
                logger.LogInformation("Deleting agent identity service principal...");

                var deleted = await agentBlueprintService.DeleteAgentIdentityAsync(
                    config.TenantId,
                    config.AgenticAppId,
                    ct);

                if (deleted)
                {
                    deletedIdentityIds.Add(config.AgenticAppId);
                    if (agentBlueprintService.LastIdentityDeleteOutcome == GraphApiService.GraphDeleteOutcome.AlreadyAbsent)
                    {
                        alreadyAbsentIdentitySps++;
                        logger.LogInformation("Agent identity service principal was already absent in Entra ID");
                    }
                    else
                    {
                        confirmedDeletedIdentitySps++;
                        logger.LogInformation("Agent identity service principal deleted successfully");
                    }
                }
                else
                {
                    logger.LogWarning("Failed to delete agent identity service principal (will continue with other resources)");
                    hasFailures = true;
                }
            }

            // Discover any remaining linked identities via Entra (handles IDs missing from config).
            if (!string.IsNullOrWhiteSpace(config.AgentBlueprintId) && graphApiService != null)
            {
                try
                {
                    var linkedInstances = await agentBlueprintService.GetAgentInstancesForBlueprintAsync(
                        config.TenantId, config.AgentBlueprintId, ct);

                    foreach (var instance in linkedInstances)
                    {
                        if (!string.IsNullOrWhiteSpace(instance.AgentUserId) &&
                            !deletedUserIds.Contains(instance.AgentUserId))
                        {
                            logger.LogInformation("Deleting linked agent user {UserId} for instance {DisplayName}...",
                                instance.AgentUserId, instance.DisplayName ?? "(unnamed)");

                            var linkedUserDeleted = await agentBlueprintService.DeleteAgentUserAsync(
                                config.TenantId, instance.AgentUserId, ct);
                            if (linkedUserDeleted)
                            {
                                deletedUserIds.Add(instance.AgentUserId);
                                logger.LogInformation(
                                    agentBlueprintService.LastUserDeleteOutcome == GraphApiService.GraphDeleteOutcome.AlreadyAbsent
                                        ? "Linked agent user was already absent in Entra ID"
                                        : "Linked agent user deleted");
                            }
                            else
                            {
                                logger.LogWarning("Failed to delete linked agent user {UserId}", instance.AgentUserId);
                                hasFailures = true;
                            }
                        }

                        if (string.IsNullOrWhiteSpace(instance.IdentitySpId) ||
                            deletedIdentityIds.Contains(instance.IdentitySpId))
                            continue;

                        logger.LogInformation("Deleting linked agent identity SP {SpId} ({DisplayName})...",
                            instance.IdentitySpId, instance.DisplayName ?? "(unnamed)");

                        var deleted = await agentBlueprintService.DeleteAgentIdentityAsync(
                            config.TenantId, instance.IdentitySpId, ct);

                        if (deleted)
                        {
                            deletedIdentityIds.Add(instance.IdentitySpId);
                            if (agentBlueprintService.LastIdentityDeleteOutcome == GraphApiService.GraphDeleteOutcome.AlreadyAbsent)
                                alreadyAbsentIdentitySps++;
                            else
                                confirmedDeletedIdentitySps++;
                            logger.LogInformation("Linked agent identity SP deleted");
                        }
                        else
                        {
                            logger.LogWarning("Failed to delete linked agent identity SP {SpId}", instance.IdentitySpId);
                            hasFailures = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Could not query linked agent identities from Entra: {Message}", ex.Message);
                    hasFailures = true;
                }
            }

            // 5. Messaging endpoint deletion is temporarily disabled.

            // Azure infrastructure cleanup removed — deploy command no longer manages Azure resources.

            // Mark cleanup as successful only if no failures occurred
            if (!hasFailures)
            {
                cleanupSucceeded = true;
                logger.LogDebug(
                    "Complete cleanup finished (CorrelationId: {CorrelationId}, tenant: {TenantId}, agent: {AgentName}, outcome: succeeded, deletedIdentitySps: {DeletedCount}, alreadyAbsentIdentitySps: {AlreadyAbsentCount}).",
                    correlationId ?? "(none)",
                    LogRedactionService.RedactTenantId(config.TenantId),
                    LogRedactionService.RedactAgentName(config.AgentBlueprintDisplayName),
                    confirmedDeletedIdentitySps,
                    alreadyAbsentIdentitySps);
                logger.LogInformation("Complete cleanup finished successfully!");
            }
            else
            {
                logger.LogDebug(
                    "Complete cleanup finished (CorrelationId: {CorrelationId}, tenant: {TenantId}, agent: {AgentName}, outcome: failed, deletedIdentitySps: {DeletedCount}, alreadyAbsentIdentitySps: {AlreadyAbsentCount}).",
                    correlationId ?? "(none)",
                    LogRedactionService.RedactTenantId(config.TenantId),
                    LogRedactionService.RedactAgentName(config.AgentBlueprintDisplayName),
                    confirmedDeletedIdentitySps,
                    alreadyAbsentIdentitySps);
                logger.LogWarning("Cleanup completed with some failures. Review warnings above.");
                logger.LogWarning("Generated configuration preserved. Fix issues and re-run cleanup if needed.");
            }
        }
        catch (Exception ex)
        {
            hasFailures = true;
            logger.LogDebug(
                "Complete cleanup finished (CorrelationId: {CorrelationId}, outcome: failed).",
                correlationId ?? "(none)");
            logger.LogError(ex, "Complete cleanup failed: {Message}", ex.Message);
            logger.LogWarning("Generated configuration file preserved due to cleanup failure. Fix issues and re-run cleanup.");
        }
        finally
        {
            // Only clean up generated config if all cleanup steps succeeded
            if (cleanupSucceeded)
            {
                try
                {
                    var timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
                    
                    // Delete local generated config
                    var localGeneratedPath = "a365.generated.config.json";
                    if (File.Exists(localGeneratedPath))
                    {
                        var backupPath = $"a365.generated.config.backup-{timestamp}.json";
                        
                        logger.LogInformation("Backing up generated configuration to: {BackupPath}", backupPath);
                        File.Copy(localGeneratedPath, backupPath);
                        
                        logger.LogInformation("Deleting local generated configuration file...");
                        File.Delete(localGeneratedPath);
                        logger.LogInformation("Local generated configuration deleted (backup saved)");
                    }
                    
                    // Also delete global generated config (uses ConfigService for cross-platform path)
                    var globalGeneratedPath = Path.Combine(
                        ConfigService.GetGlobalConfigDirectory(),
                        "a365.generated.config.json");

                    if (File.Exists(globalGeneratedPath))
                    {
                        var globalBackupPath = Path.Combine(
                            ConfigService.GetGlobalConfigDirectory(),
                            $"a365.generated.config.backup-{timestamp}.json");

                        logger.LogInformation("Backing up global generated configuration to: {BackupPath}", globalBackupPath);
                        File.Copy(globalGeneratedPath, globalBackupPath);

                        logger.LogInformation("Deleting global generated configuration file...");
                        File.Delete(globalGeneratedPath);
                        logger.LogInformation("Global generated configuration deleted (backup saved)");
                    }

                    // Delete static config file
                    var staticConfigPath = configFile?.FullName ?? "a365.config.json";
                    if (File.Exists(staticConfigPath))
                    {
                        var staticBackupPath = Path.ChangeExtension(staticConfigPath, null) + $".backup-{timestamp}.json";

                        logger.LogInformation("Backing up configuration to: {BackupPath}", staticBackupPath);
                        File.Copy(staticConfigPath, staticBackupPath);

                        logger.LogInformation("Deleting configuration file...");
                        File.Delete(staticConfigPath);
                        logger.LogInformation("Configuration file deleted (backup saved)");
                    }
                }
                catch (Exception ex)
                {
                    hasFailures = true;
                    logger.LogWarning(ex, "Failed to clean up generated configuration file: {Message}", ex.Message);
                }
            }
        }

        return userCancelled || (cleanupSucceeded && !hasFailures);
    }

    /// <summary>
    /// Shared helper method to delete a messaging endpoint.
    /// Validates configuration, gets endpoint name, and calls the bot configurator to delete.
    /// </summary>
    /// <param name="logger">Logger instance for diagnostic messages</param>
    /// <param name="config">Configuration containing endpoint and blueprint information</param>
    /// <param name="backendConfigurator">Bot configurator service for endpoint operations</param>
    /// <param name="correlationId">Optional correlation ID for request tracing</param>
    /// <returns>True if endpoint was deleted successfully; false otherwise</returns>
    private static async Task<bool> DeleteMessagingEndpointAsync(
        ILogger<CleanupCommand> logger,
        Agent365Config config,
        ITeamsGraphBackendConfigurator backendConfigurator,
        string? correlationId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.AgentBlueprintId))
        {
            logger.LogError("Agent Blueprint ID not found. It is required to remove the messaging endpoint.");
            return false;
        }

        logger.LogInformation("Removing messaging endpoint...");
        using (logger.Indent())
        {
            // The service logs the "Removed successfully." / "already removed" outcome under this header.
            var cleared = await backendConfigurator.ClearBackendConfigurationAsync(
                config.AgentBlueprintId,
                correlationId: correlationId,
                ct: ct);

            if (cleared)
                return true;

            logger.LogWarning("Failed to remove the messaging endpoint.");
            return false;
        }
    }

    /// <summary>
    /// Executes endpoint-only cleanup — clears the Teams Graph backend configuration while
    /// preserving the blueprint application.
    /// </summary>
    private static async Task ExecuteEndpointOnlyCleanupAsync(
        ILogger<CleanupCommand> logger,
        Agent365Config config,
        ITeamsGraphBackendConfigurator backendConfigurator,
        string? correlationId = null,
        CancellationToken ct = default)
    {
        logger.LogInformation("Starting endpoint-only cleanup...");

        if (string.IsNullOrWhiteSpace(config.AgentBlueprintId))
        {
            logger.LogError("Agent Blueprint ID not found. Blueprint ID is required for endpoint deletion.");
            logger.LogInformation("Please ensure blueprint is configured before attempting endpoint cleanup.");
            return;
        }

        logger.LogInformation("");
        logger.LogInformation("Endpoint Cleanup Preview:");
        logger.LogInformation("============================");
        logger.LogInformation("Will clear messaging endpoint for blueprint: {BlueprintId}", config.AgentBlueprintId);
        logger.LogInformation("");

        Console.Write("Continue with endpoint cleanup? (y/N): ");
        var response = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (response != "y" && response != "yes")
        {
            logger.LogInformation("Cleanup cancelled by user");
            return;
        }

        var deleted = await DeleteMessagingEndpointAsync(logger, config, backendConfigurator, correlationId: correlationId, ct: ct);

        if (!deleted)
        {
            return;
        }

        logger.LogInformation("");
        logger.LogInformation("Endpoint cleanup completed successfully!");
        logger.LogInformation("");
    }

    private static readonly Regex AzureResourceNotFoundPattern = new(
        @"\b(?:Request_ResourceNotFound|ResourceNotFound|Directory_ObjectNotFound|HTTP\s+404|Status(?:\s*Code)?\s*[:=]\s*404|404\s+Not\s*Found|NotFound)\b|\(404\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Returns true only when an Azure CLI delete failed with an explicit resource-not-found code,
    /// excluding Entra authentication errors (AADSTS*) that also contain "does not exist".
    /// </summary>
    internal static bool IsAzureResourceNotFound(CommandResult result)
    {
        var error = result.StandardError;
        if (string.IsNullOrWhiteSpace(error))
            return false;

        if (error.Contains("AADSTS", StringComparison.OrdinalIgnoreCase))
            return false;

        return AzureResourceNotFoundPattern.IsMatch(error);
    }

    /// <summary>
    /// Checks whether any instance deletions were recorded as failures.
    /// </summary>
    private static bool HasOrphanedResources(Dictionary<string, List<string>> failedResources)
    {
        return failedResources[AgenticUsersKey].Count + failedResources[IdentitySpsKey].Count > 0;
    }

    /// <summary>
    /// Prints a summary of orphaned Entra ID resources that could not be deleted.
    /// This should be called whenever instance deletions have failed, regardless of
    /// whether the blueprint deletion itself succeeded or failed.
    /// </summary>
    private static void PrintOrphanSummary(
        ILogger<CleanupCommand> logger,
        Dictionary<string, List<string>> failedResources)
    {
        if (!HasOrphanedResources(failedResources))
        {
            return;
        }

        logger.LogWarning("Blueprint cleanup encountered warnings.");
        logger.LogWarning("The following resources could not be deleted and remain orphaned in Entra ID:");
        foreach (var userId in failedResources[AgenticUsersKey])
            logger.LogWarning("  Orphaned agentic user: {ResourceId}", userId);
        foreach (var spId in failedResources[IdentitySpsKey])
            logger.LogWarning("  Orphaned identity SP: {ResourceId}", spId);
        logger.LogWarning("Delete them manually via the Entra portal or Graph API.");
    }

    /// <summary>
    /// Builds a cleanup config from the global generated config without requiring a static config file.
    /// Used when cleanup is invoked with <c>--agent-name</c> after a bootstrap setup.
    /// Loads resource IDs (blueprint, agent identity, registration) from the generated config saved
    /// to the global config directory by <c>setup all --agent-name</c>.
    /// </summary>
    private static async Task<Agent365Config?> BuildBootstrapConfigForCleanupAsync(
        string agentName,
        string? tenantIdFlag,
        CommandExecutor executor,
        GraphApiService? graphApiService,
        ILogger<CleanupCommand> logger)
    {
        // Step 1: Resolve tenant ID
        var tenantId = await SetupHelpers.ResolveBootstrapTenantIdAsync(tenantIdFlag, executor, logger);
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            logger.LogError("Could not detect tenant ID. Sign in with 'az login' or pass --tenant-id.");
            return null;
        }

        var environment = await SetupHelpers.ResolveBootstrapEnvironmentAsync(
            executor, logger, CancellationToken.None);
        graphApiService?.ConfigureCloudEndpoints(new Agent365Config { Environment = environment });

        // Step 2: Resolve client app ID.
        // Prefer a365.config.json when it exists locally and its tenant matches the current tenant.
        // Otherwise prefer the first-party service principal, then the named custom-app fallback.
        var clientAppId = await SetupHelpers.ResolveBootstrapClientAppIdAsync(
            tenantId,
            graphApiService,
            logger,
            CancellationToken.None,
            preferLocalConfig: true);
        if (!string.IsNullOrWhiteSpace(clientAppId) && graphApiService != null)
            graphApiService.CustomClientAppId = clientAppId;

        // Step 3: Resolve blueprint ID from Entra by display name (authoritative source).
        var blueprintDisplayName = $"{agentName} Blueprint";
        string? resolvedBlueprintId = null;
        if (graphApiService != null)
        {
            resolvedBlueprintId = await graphApiService.FindApplicationByDisplayNameAsync(
                tenantId, blueprintDisplayName);
            if (string.IsNullOrWhiteSpace(resolvedBlueprintId))
                logger.LogWarning("Blueprint '{BlueprintDisplayName}' not found in Entra — resource IDs may be incomplete.", blueprintDisplayName);
        }

        // Step 4: Load generated config.
        // Only take agentRegistrationId from the file when the blueprint IDs match,
        // confirming the file belongs to this agent.
        // Project-local only — the global-directory fallback was removed because it could
        // pull resource IDs from a different project's leftover state. Mirrors the same
        // policy applied to BootstrapConfigResolver.BuildBootstrapConfigForCleanupAsync.
        // TODO: this method is a near-duplicate of the resolver copy; collapse into a single
        // shared helper in a follow-up PR.
        var generatedConfigPath = Path.Combine(Environment.CurrentDirectory, "a365.generated.config.json");

        string? agentRegistrationId = null;
        string? agenticAppId = null;
        string? agentBlueprintSpObjectId = null;
        string? configBlueprintId = null;

        if (File.Exists(generatedConfigPath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(generatedConfigPath);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                configBlueprintId = SetupHelpers.GetJsonString(root, "agentBlueprintId");

                if (!string.IsNullOrWhiteSpace(resolvedBlueprintId) &&
                    string.Equals(resolvedBlueprintId, configBlueprintId, StringComparison.OrdinalIgnoreCase))
                {
                    agentRegistrationId = SetupHelpers.GetJsonString(root, "agentRegistrationId");
                    agenticAppId = SetupHelpers.GetJsonString(root, "AgenticAppId");
                    agentBlueprintSpObjectId = SetupHelpers.GetJsonString(root, "agentBlueprintServicePrincipalObjectId");
                    logger.LogInformation("Loaded resource IDs from {Path}", generatedConfigPath);
                }
                else if (!string.IsNullOrWhiteSpace(configBlueprintId) && !string.IsNullOrWhiteSpace(resolvedBlueprintId))
                {
                    logger.LogWarning(
                        "Generated config blueprint ID ({ConfigId}) does not match Entra-resolved ID ({ResolvedId}). Skipping resource IDs from file.",
                        configBlueprintId, resolvedBlueprintId);
                }
                else if (string.IsNullOrWhiteSpace(resolvedBlueprintId))
                {
                    // Entra lookup failed — fall back to file values for all IDs
                    agentRegistrationId = SetupHelpers.GetJsonString(root, "agentRegistrationId");
                    agenticAppId = SetupHelpers.GetJsonString(root, "AgenticAppId");
                    agentBlueprintSpObjectId = SetupHelpers.GetJsonString(root, "agentBlueprintServicePrincipalObjectId");
                    logger.LogInformation("Loaded resource IDs from {Path} (Entra lookup unavailable)", generatedConfigPath);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning("Could not read generated config at {Path}: {Message}", generatedConfigPath, ex.Message);
            }
        }
        else
        {
            logger.LogWarning("No generated config found at {Path}. Resource IDs may be missing — resources must be deleted manually.", generatedConfigPath);
        }

        var blueprintId = resolvedBlueprintId ?? configBlueprintId;

        var config = new Agent365Config
        {
            TenantId = tenantId,
            ClientAppId = clientAppId ?? string.Empty,
            Environment = environment,
            GraphBaseUrl = graphApiService?.GraphBaseUrl ?? ConfigConstants.GetGraphBaseUrl(environment),
            AuthorityHost = graphApiService?.AuthorityHost ?? ConfigConstants.GetAuthorityHost(environment),
            AgentIdentityDisplayName = $"{agentName} Identity",
            AgentBlueprintDisplayName = blueprintDisplayName,
            AgentDescription = agentName,
            AiTeammate = false,
            UseBlueprint = true,
        };

        config.AgentBlueprintId = blueprintId;
        config.AgentBlueprintServicePrincipalObjectId = agentBlueprintSpObjectId;
        config.AgentRegistrationId = agentRegistrationId;
        config.AgenticAppId = agenticAppId;

        logger.LogDebug("Bootstrap cleanup config:");
        logger.LogDebug("  TenantId:        {TenantId}", LogRedactionService.RedactTenantId(tenantId));
        logger.LogDebug("  Agent:           {AgentName}", LogRedactionService.RedactAgentName(agentName));
        logger.LogDebug("  ClientAppId:     {ClientAppId}", LogRedactionService.RedactObjectId(clientAppId ?? "(not found)"));
        logger.LogDebug("  BlueprintId:     {BlueprintId}", LogRedactionService.RedactObjectId(blueprintId ?? "(not found)"));
        logger.LogDebug("  BlueprintSP:     {SpId}", LogRedactionService.RedactObjectId(agentBlueprintSpObjectId ?? "(not found)"));
        logger.LogDebug("  AgentIdentitySP: {SpId}", LogRedactionService.RedactObjectId(agenticAppId ?? "(not found)"));
        logger.LogDebug("  RegistrationId:  {RegId}", LogRedactionService.RedactObjectId(agentRegistrationId ?? "(not found)"));

        return config;
    }

    private static async Task<Agent365Config?> LoadConfigAsync(
        FileInfo? configFile,
        ILogger<CleanupCommand> logger,
        IConfigService configService)
    {
        try
        {
            var configPath = configFile?.FullName ?? "a365.config.json";
            var config = await configService.LoadAsync(configPath);
            logger.LogInformation("Loaded configuration successfully from {ConfigFile}", configPath);
            return config;
        }
        catch (ConfigFileNotFoundException)
        {
            logger.LogError("Agent name required. Use --agent-name to specify it:");
            logger.LogInformation("");
            logger.LogInformation("  a365 cleanup --agent-name <name>");
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load configuration: {Message}", ex.Message);
            return null;
        }
    }

}