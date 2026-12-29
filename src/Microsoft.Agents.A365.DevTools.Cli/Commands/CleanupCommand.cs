// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.CommandLine;
using System.Text.Json;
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

        var skipOwnershipCheckOption = CreateSkipOwnershipCheckOption();

        cleanupCommand.AddOption(agentNameOption);
        cleanupCommand.AddOption(tenantIdOption);
        cleanupCommand.AddOption(yesOption);
        cleanupCommand.AddOption(verboseOption);
        cleanupCommand.AddOption(dryRunOption);
        cleanupCommand.AddOption(skipOwnershipCheckOption);

        // Set default handler for 'a365 cleanup' (without subcommand) - cleans up everything
        cleanupCommand.SetHandler(async (System.CommandLine.Invocation.InvocationContext context) =>
        {
            var configFile = new FileInfo("a365.config.json");
            if (!TryValidateCleanupOptions(context, agentNameOption, tenantIdOption, logger, out var agentName, out var tenantIdFlag))
            {
                return;
            }
            var yes = context.ParseResult.GetValueForOption(yesOption);
            var dryRun = context.ParseResult.GetValueForOption(dryRunOption);
            var skipOwnershipCheck = context.ParseResult.GetValueForOption(skipOwnershipCheckOption);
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
                    logger.LogInformation("  Would delete blueprint application: {Name} ({Id})",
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

            var resolvedByAgentName = !string.IsNullOrWhiteSpace(agentName);
            Agent365Config? bootstrapConfig = null;
            if (resolvedByAgentName)
            {
                bootstrapConfig = resolver != null
                    ? await resolver.ResolveAsync(agentName, tenantIdFlag, configFile, isCleanupMode: true, context.GetCancellationToken())
                    : await BuildBootstrapConfigForCleanupAsync(agentName!, tenantIdFlag, executor, graphApiService, logger);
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

            var succeeded = await ExecuteAllCleanupAsync(
                logger, configService, executor, agentBlueprintService, effectiveConfirmationProvider,
                federatedCredentialService, configFile, graphApiService,
                correlationId: correlationId, configOverride: bootstrapConfig,
                resolvedByAgentName: resolvedByAgentName, skipOwnershipCheck: skipOwnershipCheck,
                ct: context.GetCancellationToken());
            if (!succeeded)
            {
                context.ExitCode = 1;
            }
        });

        // Add subcommands for granular control
        cleanupCommand.AddCommand(CreateBlueprintCleanupCommand(logger, configService, backendConfigurator, executor, agentBlueprintService, confirmationProvider, federatedCredentialService, graphApiService: graphApiService, resolver: resolver));
        cleanupCommand.AddCommand(CreateAzureCleanupCommand(logger, configService, executor, authValidator, resolver: resolver));
        cleanupCommand.AddCommand(CreateInstanceCleanupCommand(logger, configService, executor, agentBlueprintService, graphApiService: graphApiService, resolver: resolver));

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

        var skipOwnershipCheckOption = CreateSkipOwnershipCheckOption();

        command.AddOption(agentNameOption);
        command.AddOption(tenantIdOption);
        command.AddOption(verboseOption);
        command.AddOption(dryRunOption);
        command.AddOption(endpointOnlyOption);
        command.AddOption(m365Option);
        command.AddOption(yesOption);
        command.AddOption(skipOwnershipCheckOption);

        command.SetHandler(async (System.CommandLine.Invocation.InvocationContext context) =>
        {
            var configFile = new FileInfo("a365.config.json");
            if (!TryValidateCleanupOptions(context, agentNameOption, tenantIdOption, logger, out var agentName, out var tenantIdFlag))
            {
                return;
            }
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var dryRun = context.ParseResult.GetValueForOption(dryRunOption);
            var endpointOnly = context.ParseResult.GetValueForOption(endpointOnlyOption);
            var isM365 = context.ParseResult.GetValueForOption(m365Option);
            // Endpoint clearing goes through Teams Graph (the M365 path), so infer --m365 for
            // --endpoint-only - users shouldn't have to pass it (mirrors 'setup blueprint').
            if (endpointOnly)
                isM365 = true;
            var yes = context.ParseResult.GetValueForOption(yesOption);
            var skipOwnershipCheck = context.ParseResult.GetValueForOption(skipOwnershipCheckOption);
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
                    logger.LogInformation("  Will delete blueprint application: {Name} ({Id})",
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
                var resolvedByAgentName = !string.IsNullOrWhiteSpace(agentName);
                Agent365Config? config;
                if (resolver != null)
                    config = await resolver.ResolveAsync(agentName, tenantIdFlag, configFile, isCleanupMode: true, ct);
                else if (resolvedByAgentName)
                    config = await BuildBootstrapConfigForCleanupAsync(agentName!, tenantIdFlag, executor, graphApiService, logger);
                else
                    config = await LoadConfigAsync(configFile, logger, configService);
                if (config == null) { context.ExitCode = 1; return; }

                if (!TryCanonicalizeCleanupConfigIds(config, logger))
                {
                    context.ExitCode = 1;
                    return;
                }

                // Generate correlation ID at workflow entry point
                var correlationId = HttpClientFactory.GenerateCorrelationId();
                logger.LogInformation("Starting blueprint cleanup (CorrelationId: {CorrelationId})", correlationId);

                // Configure AgentBlueprintService with custom client app ID if available
                if (!string.IsNullOrWhiteSpace(config.ClientAppId))
                {
                    agentBlueprintService.CustomClientAppId = config.ClientAppId;
                }

                // Verify blueprint ownership when resolved via --agent-name before mutating or deleting.
                if (resolvedByAgentName &&
                    !await VerifyAgentNameBlueprintOwnershipAsync(graphApiService, config, skipOwnershipCheck, logger, ct))
                {
                    context.ExitCode = 1;
                    return;
                }

                // Endpoint-only: clear just the messaging endpoint (--m365 is inferred above).
                if (endpointOnly)
                {
                    var endpointCleanupOk = await ExecuteEndpointOnlyCleanupAsync(logger, config, backendConfigurator, correlationId: correlationId, ct: ct);
                    if (!endpointCleanupOk)
                    {
                        context.ExitCode = 1;
                    }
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

                var hasBlueprintId = !string.IsNullOrWhiteSpace(config.AgentBlueprintId) ||
                                     !string.IsNullOrWhiteSpace(config.AgentBlueprintObjectId);
                var hasRetainedChildResources = !string.IsNullOrWhiteSpace(config.AgenticAppId) ||
                                                !string.IsNullOrWhiteSpace(config.AgentRegistrationId) ||
                                                !string.IsNullOrWhiteSpace(config.AgentInstanceId) ||
                                                !string.IsNullOrWhiteSpace(config.AgenticUserId);
                if (!hasBlueprintId && !hasRetainedChildResources)
                {
                    logger.LogInformation("No blueprint application found to clean up");
                    return;
                }

                // Snapshot target identity before mutating config so --agent-name runs never overwrite unrelated local state.
                var targetIdentity = CleanupTargetIdentity.FromConfig(config);
                var localGeneratedPath = Path.Combine(Environment.CurrentDirectory, "a365.generated.config.json");
                var canSaveLocalState = !resolvedByAgentName ||
                    GeneratedConfigFileMatchesTarget(localGeneratedPath, targetIdentity, requireExplicitMatch: true, logger);

                // Query for agent instances linked to this blueprint before showing preview (when blueprint ID is still present).
                List<AgentInstanceInfo> instances = new();
                if (!string.IsNullOrWhiteSpace(config.AgentBlueprintId))
                {
                    logger.LogInformation("Querying for agent instances linked to blueprint...");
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
                }

                // Show preview
                logger.LogInformation("");
                logger.LogInformation("Blueprint Cleanup Preview:");
                logger.LogInformation("=============================");
                if (hasBlueprintId)
                {
                    logger.LogInformation("Will delete Entra ID application: {BlueprintId}", config.AgentBlueprintId ?? config.AgentBlueprintObjectId);
                    logger.LogInformation("  Name: {DisplayName}", config.AgentBlueprintDisplayName);
                }
                else
                {
                    logger.LogInformation("Blueprint already deleted; retrying remaining child resource(s):");
                }

                if (!hasBlueprintId && !string.IsNullOrWhiteSpace(config.AgenticUserId))
                {
                    logger.LogInformation("");
                    logger.LogInformation("Will also delete Agent User: {UserId}", config.AgenticUserId);
                }
                if (!string.IsNullOrWhiteSpace(config.AgenticAppId))
                {
                    logger.LogInformation("");
                    logger.LogInformation("Will also delete Agent Identity Service Principal: {SpId}", config.AgenticAppId);
                }
                if (!string.IsNullOrWhiteSpace(config.AgentRegistrationId))
                {
                    logger.LogInformation("");
                    logger.LogInformation("Will also delete Agent Registration: {RegistrationId}", config.AgentRegistrationId);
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

                var userDeleteSucceeded = true;
                var deletedConfigUserFromInstances = false;
                var identityDeleteSucceeded = true;
                var registrationDeleteSucceeded = true;
                var instanceDeleteSucceeded = true;

                // On retry after blueprint deletion, remove any retained agentic user before the identity SP.
                if (!hasBlueprintId && !string.IsNullOrWhiteSpace(config.AgenticUserId))
                {
                    logger.LogInformation("Deleting retained agentic user {UserId}...", config.AgenticUserId);
                    var userDeleted = await agentBlueprintService.DeleteAgentUserAsync(
                        config.TenantId,
                        config.AgenticUserId,
                        ct);

                    if (userDeleted)
                    {
                        logger.LogInformation("Agentic user deleted");
                        config.AgenticUserId = string.Empty;
                        if (canSaveLocalState)
                            await configService.SaveStateAsync(config);
                    }
                    else
                    {
                        userDeleteSucceeded = false;
                        logger.LogWarning("Failed to delete agentic user {UserId} -- will continue with cleanup", config.AgenticUserId);
                    }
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
                        if (canSaveLocalState)
                            await configService.SaveStateAsync(config);
                    }
                    else
                    {
                        identityDeleteSucceeded = false;
                        logger.LogWarning("Failed to delete agent identity service principal {SpId} -- will continue with cleanup", config.AgenticAppId);
                    }
                }

                if (!string.IsNullOrWhiteSpace(config.AgentRegistrationId))
                {
                    if (graphApiService is null)
                    {
                        registrationDeleteSucceeded = false;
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
                            if (canSaveLocalState)
                                await configService.SaveStateAsync(config);
                        }
                        else
                        {
                            registrationDeleteSucceeded = false;
                            logger.LogWarning("Failed to delete agent registration {RegistrationId} -- will continue with cleanup", config.AgentRegistrationId);
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(config.AgentInstanceId))
                {
                    if (graphApiService is null)
                    {
                        instanceDeleteSucceeded = false;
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
                            if (canSaveLocalState)
                                await configService.SaveStateAsync(config);
                        }
                        else
                        {
                            instanceDeleteSucceeded = false;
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
                            if (string.Equals(config.AgenticUserId, instance.AgentUserId, StringComparison.OrdinalIgnoreCase))
                            {
                                userDeleteSucceeded = false;
                            }
                            else if (string.IsNullOrWhiteSpace(config.AgenticUserId) &&
                                     CommandArgumentGuard.TryCanonicalizeGuid(instance.AgentUserId, out var failedUserGuid))
                            {
                                config.AgenticUserId = failedUserGuid;
                                userDeleteSucceeded = false;
                            }
                        }
                        else
                        {
                            logger.LogInformation("Agentic user deleted");
                            if (string.Equals(config.AgenticUserId, instance.AgentUserId, StringComparison.OrdinalIgnoreCase))
                                deletedConfigUserFromInstances = true;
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
                        if (string.IsNullOrWhiteSpace(config.AgenticAppId) &&
                            CommandArgumentGuard.TryCanonicalizeGuid(instance.IdentitySpId, out var failedSpGuid))
                        {
                            config.AgenticAppId = failedSpGuid;
                            identityDeleteSucceeded = false;
                        }
                    }
                    else
                    {
                        logger.LogInformation("Agent identity SP deleted");
                    }
                }

                var ficsDeleted = true;
                var deleted = true;
                if (hasBlueprintId)
                {
                    // Resolve directory object ID (id) for FIC and blueprint deletion; never substitute an unresolved appId.
                    var blueprintLookup = await ResolveBlueprintObjectIdForDeletionAsync(graphApiService, config, ct);
                    if (blueprintLookup.Status == GraphApiService.ApplicationObjectIdLookupStatus.LookupFailed)
                    {
                        logger.LogError(
                            "Failed to resolve directory object ID for blueprint {BlueprintId} (HTTP {StatusCode}): {Error}.",
                            config.AgentBlueprintId,
                            blueprintLookup.StatusCode,
                            blueprintLookup.ErrorMessage ?? "Unknown error");
                        logger.LogWarning("Local configuration preserved so you can retry 'a365 cleanup blueprint'.");
                        PrintOrphanSummary(logger, failedResources);
                        context.ExitCode = 1;
                        return;
                    }

                    if (blueprintLookup.Status == GraphApiService.ApplicationObjectIdLookupStatus.NotFound)
                    {
                        logger.LogInformation("Agent blueprint {BlueprintId} was not found in Entra ID (already deleted).", config.AgentBlueprintId);
                    }
                    else
                    {
                        var blueprintDeleteTargetId = blueprintLookup.ObjectId!;

                        // Delete federated credentials first before deleting the blueprint
                        logger.LogInformation("");
                        logger.LogInformation("Deleting federated credentials from blueprint...");

                        // Configure FederatedCredentialService with custom client app ID if available
                        if (!string.IsNullOrWhiteSpace(config.ClientAppId))
                            federatedCredentialService.CustomClientAppId = config.ClientAppId;

                        ficsDeleted = await federatedCredentialService.DeleteAllFederatedCredentialsAsync(
                            config.TenantId,
                            blueprintDeleteTargetId);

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
                        deleted = await agentBlueprintService.DeleteAgentBlueprintAsync(
                            config.TenantId,
                            blueprintDeleteTargetId);
                    }

                    if (!deleted)
                    {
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

                    logger.LogInformation("Agent blueprint application deleted successfully");
                }

                // The messaging endpoint is a child resource of the blueprint and is removed on the
                // server side when the blueprint is deleted. No separate clear call is needed here.
                // Use `a365 cleanup blueprint --endpoint-only` to clear just the messaging endpoint
                // while preserving the blueprint.
                PrintOrphanSummary(logger, failedResources);

                // Clear configuration after successful blueprint deletion, preserving any ID whose delete failed.
                config.AgentBlueprintId = string.Empty;
                config.AgentBlueprintObjectId = string.Empty;
                config.AgentBlueprintServicePrincipalObjectId = string.Empty;
                config.AgentBlueprintClientSecret = string.Empty;
                if (identityDeleteSucceeded)
                    config.AgenticAppId = string.Empty;
                if (registrationDeleteSucceeded)
                    config.AgentRegistrationId = string.Empty;
                if (instanceDeleteSucceeded)
                    config.AgentInstanceId = string.Empty;
                if (userDeleteSucceeded && (!hasBlueprintId || deletedConfigUserFromInstances))
                    config.AgenticUserId = string.Empty;
                config.ResourceConsents.Clear();

                if (canSaveLocalState)
                {
                    logger.LogInformation("");
                    logger.LogInformation("Clearing blueprint data from local configuration...");
                    await configService.SaveStateAsync(config);
                    logger.LogInformation("Local configuration cleared");
                }
                else
                {
                    logger.LogInformation("Skipping local generated configuration update because no matching local file belongs to this agent.");
                }

                if (HasOrphanedResources(failedResources) ||
                    !userDeleteSucceeded ||
                    !identityDeleteSucceeded ||
                    !registrationDeleteSucceeded ||
                    !instanceDeleteSucceeded ||
                    !ficsDeleted)
                {
                    logger.LogWarning("Blueprint cleanup completed with failed child resource deletions. Review warnings above.");
                    context.ExitCode = 1;
                    return;
                }

                logger.LogInformation("");
                logger.LogInformation("Blueprint cleanup completed successfully!");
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
            if (!TryValidateCleanupOptions(context, agentNameOption, tenantIdOption, logger, out var agentName, out var tenantIdFlag))
            {
                return;
            }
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

                if (!TryCanonicalizeCleanupConfigIds(config, logger))
                {
                    context.ExitCode = 1;
                    return;
                }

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
        GraphApiService? graphApiService = null,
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

        var skipOwnershipCheckOption = CreateSkipOwnershipCheckOption();

        command.AddOption(agentNameOption);
        command.AddOption(tenantIdOption);
        command.AddOption(verboseOption);
        command.AddOption(dryRunOption);
        command.AddOption(yesOption);
        command.AddOption(skipOwnershipCheckOption);

        command.SetHandler(async (System.CommandLine.Invocation.InvocationContext context) =>
        {
            var configFile = new FileInfo("a365.config.json");
            if (!TryValidateCleanupOptions(context, agentNameOption, tenantIdOption, logger, out var agentName, out var tenantIdFlag))
            {
                return;
            }
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var dryRun = context.ParseResult.GetValueForOption(dryRunOption);
            var yes = context.ParseResult.GetValueForOption(yesOption);
            var skipOwnershipCheck = context.ParseResult.GetValueForOption(skipOwnershipCheckOption);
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
                var resolvedByAgentName = !string.IsNullOrWhiteSpace(agentName);
                Agent365Config? config;
                if (resolver != null)
                    config = await resolver.ResolveAsync(agentName, tenantIdFlag, configFile, isCleanupMode: true, ct);
                else if (resolvedByAgentName)
                    config = await BuildBootstrapConfigForCleanupAsync(agentName!, tenantIdFlag, executor, graphApiService, logger);
                else
                    config = await LoadConfigAsync(configFile, logger, configService);
                if (config == null) { context.ExitCode = 1; return; }

                if (!TryCanonicalizeCleanupConfigIds(config, logger))
                {
                    context.ExitCode = 1;
                    return;
                }

                if (!string.IsNullOrWhiteSpace(config.ClientAppId))
                {
                    agentBlueprintService.CustomClientAppId = config.ClientAppId;
                }

                // Verify blueprint ownership when resolved via --agent-name before deleting instance resources.
                if (resolvedByAgentName &&
                    !await VerifyAgentNameBlueprintOwnershipAsync(graphApiService, config, skipOwnershipCheck, logger, ct))
                {
                    context.ExitCode = 1;
                    return;
                }

                logger.LogInformation("Starting instance cleanup...");

                logger.LogInformation("");
                logger.LogInformation("Instance Cleanup Preview:");
                logger.LogInformation("============================");
                logger.LogInformation("Will delete the following resources:");

                if (!string.IsNullOrWhiteSpace(config.AgenticUserId))
                    logger.LogInformation("    Agent User: {UserId}", config.AgenticUserId);
                if (!string.IsNullOrWhiteSpace(config.AgenticAppId))
                    logger.LogInformation("    Agent Identity Service Principal: {SpId}", config.AgenticAppId);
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

                var userDeleted = false;
                var userFailed = false;
                var identityDeleted = false;
                var identityFailed = false;

                // Delete agentic user BEFORE the identity SP so removing the identity does not orphan the user.
                if (!string.IsNullOrWhiteSpace(config.AgenticUserId))
                {
                    logger.LogInformation("Deleting agent user...");
                    if (await agentBlueprintService.DeleteAgentUserAsync(
                        config.TenantId,
                        config.AgenticUserId,
                        ct))
                    {
                        userDeleted = true;
                        logger.LogInformation("Agent user deleted");
                    }
                    else
                    {
                        userFailed = true;
                        logger.LogError(
                            "Failed to delete agent user {UserId}. Preserving AgenticUserId in local configuration; remove it manually via the Entra portal or retry cleanup.",
                            config.AgenticUserId);
                    }
                }

                // AgenticAppId is an agent identity service principal object ID, not an app registration.
                if (!string.IsNullOrWhiteSpace(config.AgenticAppId))
                {
                    logger.LogInformation("Deleting agent identity service principal...");
                    if (await agentBlueprintService.DeleteAgentIdentityAsync(
                        config.TenantId,
                        config.AgenticAppId,
                        ct))
                    {
                        identityDeleted = true;
                        logger.LogInformation("Agent identity service principal deleted");
                    }
                    else
                    {
                        identityFailed = true;
                        logger.LogError("Failed to delete agent identity service principal {SpId}", config.AgenticAppId);
                    }
                }

                // Only update local generated config when resources were actually deleted AND the file belongs to this project.
                var generatedConfigPath = "a365.generated.config.json";
                if ((userDeleted || identityDeleted) && File.Exists(generatedConfigPath))
                {
                    var generatedConfigJson = await File.ReadAllTextAsync(generatedConfigPath, ct);
                    var generatedConfig = JsonSerializer.Deserialize<JsonElement>(generatedConfigJson);

                    if (!GeneratedConfigMatchesTarget(generatedConfig, CleanupTargetIdentity.FromConfig(config), requireExplicitMatch: resolvedByAgentName, logger))
                    {
                        logger.LogWarning("Skipping update of {Path} because it does not belong to the targeted agent.", generatedConfigPath);
                    }
                    else
                    {
                        logger.LogInformation("Updating instance data in generated configuration...");

                        var updatedConfig = new Dictionary<string, object?>(StringComparer.Ordinal);
                        foreach (var property in generatedConfig.EnumerateObject())
                        {
                            updatedConfig[property.Name] = JsonSerializer.Deserialize<object>(property.Value);
                        }

                        if (identityDeleted)
                        {
                            updatedConfig.Remove("agenticAppId");
                            updatedConfig["AgenticAppId"] = null;
                        }

                        if (userDeleted)
                        {
                            updatedConfig.Remove("agenticUserId");
                            updatedConfig["AgenticUserId"] = null;
                            updatedConfig["agentUserPrincipalName"] = null;
                        }

                        var hasRemainingAppId = updatedConfig.TryGetValue("AgenticAppId", out var remApp) && remApp is not null ||
                                                updatedConfig.TryGetValue("agenticAppId", out var remAppLower) && remAppLower is not null;
                        var hasRemainingUserId = updatedConfig.TryGetValue("AgenticUserId", out var remUser) && remUser is not null ||
                                                 updatedConfig.TryGetValue("agenticUserId", out var remUserLower) && remUserLower is not null;

                        if (!identityFailed && !userFailed && !hasRemainingAppId && !hasRemainingUserId)
                        {
                            updatedConfig["agentIdentityConsentUrlGraph"] = null;
                            updatedConfig["agentIdentityConsentUrlBlueprint"] = null;
                            updatedConfig["consent1Granted"] = false;
                            updatedConfig["consent3Granted"] = false;
                        }

                        updatedConfig["lastUpdated"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ");

                        var options = new JsonSerializerOptions { WriteIndented = true };
                        var updatedJson = JsonSerializer.Serialize(updatedConfig, options);
                        await File.WriteAllTextAsync(generatedConfigPath, updatedJson, ct);

                        logger.LogInformation("Generated configuration updated (blueprint data and any failed IDs preserved)");
                    }
                }
                else if (!File.Exists(generatedConfigPath))
                {
                    logger.LogInformation("No generated configuration file found");
                }

                if (identityFailed || userFailed)
                {
                    logger.LogError("Instance cleanup completed with failures. Review errors above and retry.");
                    context.ExitCode = 1;
                    return;
                }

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
    // Returns false when pre-flight checks, mandatory deletions, or fatal exceptions fail (exit code 1).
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
        bool resolvedByAgentName = false,
        bool skipOwnershipCheck = false,
        CancellationToken ct = default)
    {
        var cleanupSucceeded = false;
        var hasFailures = false;
        var hasDeleteFailure = false;
        var fatalException = false;
        CleanupTargetIdentity? targetIdentity = null;
        try
        {
            logger.LogInformation("Starting complete cleanup...");

            var config = configOverride ?? await LoadConfigAsync(configFile, logger, configService);
            if (config == null) return false;

            if (!TryCanonicalizeCleanupConfigIds(config, logger))
            {
                return false;
            }

            // Snapshot target identity before deletions clear IDs so file cleanup only touches matching project files.
            targetIdentity = CleanupTargetIdentity.FromConfig(config);
            
            // Configure AgentBlueprintService with custom client app ID if available
            if (!string.IsNullOrWhiteSpace(config.ClientAppId))
            {
                agentBlueprintService.CustomClientAppId = config.ClientAppId;
            }

            // Verify blueprint ownership when resolved via --agent-name before mutating or deleting.
            if (resolvedByAgentName &&
                !await VerifyAgentNameBlueprintOwnershipAsync(graphApiService, config, skipOwnershipCheck, logger, ct))
            {
                return false;
            }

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
            var hasMatchingLocalGen = File.Exists(previewLocalGen) &&
                (!resolvedByAgentName || GeneratedConfigFileMatchesTarget(previewLocalGen, targetIdentity, requireExplicitMatch: true, logger: null));
            var hasMatchingGlobalGen = File.Exists(previewGlobalGen) &&
                GeneratedConfigFileMatchesTarget(previewGlobalGen, targetIdentity, requireExplicitMatch: true, logger: null);
            if (hasMatchingLocalGen || hasMatchingGlobalGen)
                logger.LogInformation("    Generated configuration file");
            logger.LogInformation("");

            if (!await confirmationProvider.ConfirmAsync("Are you sure you want to DELETE ALL resources? (y/N): "))
            {
                logger.LogInformation("Cleanup cancelled by user");
                return true;
            }
            
            if (!await confirmationProvider.ConfirmWithTypedResponseAsync("Type 'DELETE' to confirm: ", "DELETE"))
            {
                logger.LogInformation("Cleanup cancelled - confirmation not received");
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
                    hasDeleteFailure = true;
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
                        hasDeleteFailure = true;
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
                    hasDeleteFailure = true;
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
                        hasDeleteFailure = true;
                    }
                }
            }

            // Resolve directory object ID (id) for FIC and blueprint deletion; never substitute an unresolved appId.
            var blueprintLookup = await ResolveBlueprintObjectIdForDeletionAsync(graphApiService, config, ct);
            if (blueprintLookup.Status == GraphApiService.ApplicationObjectIdLookupStatus.LookupFailed)
            {
                logger.LogError(
                    "Failed to resolve directory object ID for blueprint {BlueprintId} (HTTP {StatusCode}): {Error}.",
                    config.AgentBlueprintId,
                    blueprintLookup.StatusCode,
                    blueprintLookup.ErrorMessage ?? "Unknown error");
                logger.LogWarning("Local configuration will be preserved so you can retry cleanup");
                hasFailures = true;
                hasDeleteFailure = true;
            }
            else if (blueprintLookup.Status == GraphApiService.ApplicationObjectIdLookupStatus.NotFound &&
                     !string.IsNullOrWhiteSpace(config.AgentBlueprintId))
            {
                logger.LogInformation("Agent blueprint {BlueprintId} was not found in Entra ID (already deleted).", config.AgentBlueprintId);
            }
            else if (blueprintLookup.Status == GraphApiService.ApplicationObjectIdLookupStatus.Found &&
                     !string.IsNullOrWhiteSpace(blueprintLookup.ObjectId))
            {
                var blueprintDeleteTargetId = blueprintLookup.ObjectId;

                // 1. Delete federated credentials from agent blueprint (if exists)
                logger.LogInformation("Deleting federated credentials from blueprint...");

                // Configure FederatedCredentialService with custom client app ID if available
                if (!string.IsNullOrWhiteSpace(config.ClientAppId))
                {
                    federatedCredentialService.CustomClientAppId = config.ClientAppId;
                }

                var ficsDeleted = await federatedCredentialService.DeleteAllFederatedCredentialsAsync(
                    config.TenantId,
                    blueprintDeleteTargetId);

                if (!ficsDeleted)
                {
                    logger.LogWarning("Some federated credentials may not have been deleted successfully");
                    logger.LogWarning("Continuing with blueprint deletion...");
                    hasFailures = true;
                    hasDeleteFailure = true;
                }
                else
                {
                    logger.LogInformation("Federated credentials deleted successfully");
                }

                // 2. Delete agent blueprint application
                logger.LogInformation("Deleting agent blueprint application...");
                var deleted = await agentBlueprintService.DeleteAgentBlueprintAsync(
                    config.TenantId,
                    blueprintDeleteTargetId);

                if (deleted)
                {
                    logger.LogInformation("Agent blueprint application deleted successfully");
                }
                else
                {
                    logger.LogWarning("Failed to delete agent blueprint application (will continue with other resources)");
                    logger.LogWarning("Local configuration will be preserved so you can retry cleanup");
                    hasFailures = true;
                    hasDeleteFailure = true;
                }
            }

            // 3. Delete agentic user BEFORE agent identity service principal(s) so removing the identity does not orphan the user.
            var deletedUserIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(config.AgenticUserId))
            {
                logger.LogInformation("Deleting agent user...");
                var userDeleted = await agentBlueprintService.DeleteAgentUserAsync(
                    config.TenantId,
                    config.AgenticUserId,
                    ct);
                if (userDeleted)
                {
                    deletedUserIds.Add(config.AgenticUserId);
                    logger.LogInformation("Agent user deleted");
                }
                else
                {
                    logger.LogWarning(
                        "Failed to delete agent user {UserId}. Preserving local configuration; remove the user manually via the Entra portal or retry cleanup.",
                        config.AgenticUserId);
                    hasFailures = true;
                    hasDeleteFailure = true;
                }
            }

            // 4. Delete agent identity service principal(s).
            // First delete the one recorded in config (fast path, no extra Graph query).
            // Then query Entra for any additional identities linked to the blueprint that
            // may not be in config - mirrors what 'cleanup blueprint' does, and handles the
            // case where AgenticAppId is missing (e.g. bootstrap cleanup without --agent-name).
            var deletedIdentityIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
                    logger.LogInformation("Agent identity service principal deleted successfully");
                }
                else
                {
                    logger.LogWarning("Failed to delete agent identity service principal (will continue with other resources)");
                    hasFailures = true;
                    hasDeleteFailure = true;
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
                            logger.LogInformation("Deleting linked agentic user {UserId} ({DisplayName})...",
                                instance.AgentUserId, instance.DisplayName ?? "(unnamed)");

                            var userDeleted = await agentBlueprintService.DeleteAgentUserAsync(
                                config.TenantId, instance.AgentUserId, ct);
                            if (userDeleted)
                            {
                                deletedUserIds.Add(instance.AgentUserId);
                                logger.LogInformation("Linked agentic user deleted");
                            }
                            else
                            {
                                logger.LogWarning("Failed to delete linked agentic user {UserId}", instance.AgentUserId);
                                hasFailures = true;
                                hasDeleteFailure = true;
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
                            logger.LogInformation("Linked agent identity SP deleted");
                        }
                        else
                        {
                            logger.LogWarning("Failed to delete linked agent identity SP {SpId}", instance.IdentitySpId);
                            hasFailures = true;
                            hasDeleteFailure = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Could not query linked agent identities from Entra: {Message}", ex.Message);
                    hasFailures = true;
                    hasDeleteFailure = true;
                }
            }

            // 5. Messaging endpoint deletion is temporarily disabled.

            // Azure infrastructure cleanup removed - deploy command no longer manages Azure resources.

            // Mark cleanup as successful only if no failures occurred
            if (!hasFailures)
            {
                cleanupSucceeded = true;
                logger.LogInformation("Complete cleanup finished successfully!");
            }
            else
            {
                logger.LogWarning("Cleanup completed with some failures. Review warnings above.");
                logger.LogWarning("Generated configuration preserved. Fix issues and re-run cleanup if needed.");
            }
        }
        catch (Exception ex)
        {
            fatalException = true;
            logger.LogError(ex, "Complete cleanup failed: {Message}", ex.Message);
            logger.LogWarning("Generated configuration file preserved due to cleanup failure. Fix issues and re-run cleanup.");
        }
        finally
        {
            // Only clean up generated/static config files that belong to the targeted agent.
            if (cleanupSucceeded && targetIdentity is not null)
            {
                try
                {
                    var timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
                    
                    // Delete local generated config when it belongs to this target.
                    var localGeneratedPath = "a365.generated.config.json";
                    var localGeneratedExists = File.Exists(localGeneratedPath);
                    var localGeneratedMatches = localGeneratedExists &&
                        (!resolvedByAgentName || GeneratedConfigFileMatchesTarget(localGeneratedPath, targetIdentity, requireExplicitMatch: true, logger));

                    if (localGeneratedMatches)
                    {
                        var backupPath = $"a365.generated.config.backup-{timestamp}.json";
                        
                        logger.LogInformation("Backing up generated configuration to: {BackupPath}", backupPath);
                        File.Copy(localGeneratedPath, backupPath);
                        
                        logger.LogInformation("Deleting local generated configuration file...");
                        File.Delete(localGeneratedPath);
                        logger.LogInformation("Local generated configuration deleted (backup saved)");
                    }
                    else if (localGeneratedExists)
                    {
                        logger.LogWarning("Preserving local {Path} because it does not match the targeted agent.", localGeneratedPath);
                    }
                    
                    // Delete global generated config only when it explicitly matches the targeted agent.
                    var globalGeneratedPath = Path.Combine(
                        ConfigService.GetGlobalConfigDirectory(),
                        "a365.generated.config.json");

                    if (File.Exists(globalGeneratedPath))
                    {
                        if (GeneratedConfigFileMatchesTarget(globalGeneratedPath, targetIdentity, requireExplicitMatch: true, logger))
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
                        else
                        {
                            logger.LogWarning("Preserving global {Path} because it does not match the targeted agent.", globalGeneratedPath);
                        }
                    }

                    // Delete static config file only when loaded directly or explicitly matching the --agent-name target.
                    var staticConfigPath = configFile?.FullName ?? "a365.config.json";
                    if (File.Exists(staticConfigPath))
                    {
                        var staticMatches = !resolvedByAgentName ||
                            ((!localGeneratedExists || localGeneratedMatches) &&
                             StaticConfigFileMatchesTarget(staticConfigPath, targetIdentity, localGeneratedMatches, logger));

                        if (staticMatches)
                        {
                            var staticBackupPath = Path.ChangeExtension(staticConfigPath, null) + $".backup-{timestamp}.json";

                            logger.LogInformation("Backing up configuration to: {BackupPath}", staticBackupPath);
                            File.Copy(staticConfigPath, staticBackupPath);

                            logger.LogInformation("Deleting configuration file...");
                            File.Delete(staticConfigPath);
                            logger.LogInformation("Configuration file deleted (backup saved)");
                        }
                        else
                        {
                            logger.LogWarning("Preserving {Path} because it does not match the targeted agent.", staticConfigPath);
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to clean up generated configuration file: {Message}", ex.Message);
                }
            }
        }

        return !fatalException && !hasDeleteFailure && !hasFailures;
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
    /// Executes endpoint-only cleanup - clears the Teams Graph backend configuration while
    /// preserving the blueprint application. Returns false if the delete call itself failed.
    /// </summary>
    private static async Task<bool> ExecuteEndpointOnlyCleanupAsync(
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
            return false;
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
            return true;
        }

        var deleted = await DeleteMessagingEndpointAsync(logger, config, backendConfigurator, correlationId: correlationId, ct: ct);

        if (!deleted)
        {
            return false;
        }

        logger.LogInformation("");
        logger.LogInformation("Endpoint cleanup completed successfully!");
        logger.LogInformation("");
        return true;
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
        if (!CommandArgumentGuard.TryValidateAndCanonicalizeAgentName(
                agentName, out var canonicalAgentName, out var validationError))
        {
            logger.LogError("Invalid --agent-name value: {Error}", validationError);
            return null;
        }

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

        // Step 3: Resolve unique blueprint ID and directory object ID directly from Entra (propagating HTTP errors).
        var blueprintDisplayName = $"{canonicalAgentName} Blueprint";
        string? resolvedBlueprintId = null;
        string? resolvedBlueprintObjectId = null;
        if (graphApiService != null)
        {
            var lookup = await graphApiService.FindApplicationByDisplayNameWithDetailsAsync(
                tenantId, blueprintDisplayName);
            if (!lookup.IsSuccess)
            {
                logger.LogError("{Message}", lookup.ErrorMessage ?? $"Failed to look up blueprint '{blueprintDisplayName}' in Entra ID.");
                if (lookup.ConflictingMatches.Count > 1)
                {
                    logger.LogError("Refusing to proceed with ambiguous blueprint match. Disambiguate in Entra ID or run cleanup from a directory with a365.config.json.");
                }
                return null;
            }

            if (lookup.Match is null)
            {
                logger.LogWarning("Blueprint '{Name}' not found in Entra - resource IDs may be incomplete.", blueprintDisplayName);
            }
            else if (!CommandArgumentGuard.TryCanonicalizeGuid(lookup.Match.AppId, out var canonicalResolvedId))
            {
                logger.LogError("Entra blueprint lookup returned a non-GUID blueprint ID '{BlueprintId}'. Aborting cleanup.", lookup.Match.AppId);
                return null;
            }
            else
            {
                resolvedBlueprintId = canonicalResolvedId;
                if (CommandArgumentGuard.TryCanonicalizeGuid(lookup.Match.ObjectId, out var canonicalObjectId))
                {
                    resolvedBlueprintObjectId = canonicalObjectId;
                    graphApiService.RememberApplicationObjectId(tenantId, canonicalObjectId);
                }
                else if (graphApiService.TryGetCachedApplicationObjectId(tenantId, canonicalResolvedId, out var cachedObjectId))
                {
                    resolvedBlueprintObjectId = cachedObjectId;
                }
            }
        }

        // Step 4: Load generated config, validate all locally read IDs, and cross-validate blueprint IDs.
        var generatedConfigPath = Path.Combine(Environment.CurrentDirectory, "a365.generated.config.json");

        string? agentRegistrationId = null;
        string? agenticAppId = null;
        string? agentBlueprintSpObjectId = null;
        string? agentBlueprintObjectId = null;
        string? agentInstanceId = null;
        string? agenticUserId = null;
        string? configBlueprintId = null;

        if (File.Exists(generatedConfigPath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(generatedConfigPath);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                configBlueprintId = SetupHelpers.GetJsonString(root, "agentBlueprintId");
                if (!TryValidateOptionalLocalGuid(configBlueprintId, "agentBlueprintId", generatedConfigPath, logger, out configBlueprintId))
                    return null;

                if (!string.IsNullOrWhiteSpace(resolvedBlueprintId) &&
                    string.Equals(resolvedBlueprintId, configBlueprintId, StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryValidateOptionalLocalRegistrationId(SetupHelpers.GetJsonString(root, "agentRegistrationId"), "agentRegistrationId", generatedConfigPath, logger, out agentRegistrationId) ||
                        !TryValidateOptionalLocalGuid(SetupHelpers.GetJsonString(root, "AgenticAppId") ?? SetupHelpers.GetJsonString(root, "agenticAppId"), "AgenticAppId", generatedConfigPath, logger, out agenticAppId) ||
                        !TryValidateOptionalLocalGuid(SetupHelpers.GetJsonString(root, "agentBlueprintObjectId"), "agentBlueprintObjectId", generatedConfigPath, logger, out agentBlueprintObjectId) ||
                        !TryValidateOptionalLocalGuid(SetupHelpers.GetJsonString(root, "agentBlueprintServicePrincipalObjectId"), "agentBlueprintServicePrincipalObjectId", generatedConfigPath, logger, out agentBlueprintSpObjectId) ||
                        !TryValidateOptionalLocalGuid(SetupHelpers.GetJsonString(root, "agentInstanceId"), "agentInstanceId", generatedConfigPath, logger, out agentInstanceId) ||
                        !TryValidateOptionalLocalGuid(SetupHelpers.GetJsonString(root, "AgenticUserId") ?? SetupHelpers.GetJsonString(root, "agenticUserId"), "AgenticUserId", generatedConfigPath, logger, out agenticUserId))
                    {
                        return null;
                    }

                    logger.LogInformation("Loaded resource IDs from {Path}", generatedConfigPath);
                }
                else if (!string.IsNullOrWhiteSpace(configBlueprintId) && !string.IsNullOrWhiteSpace(resolvedBlueprintId))
                {
                    logger.LogWarning(
                        "Generated config blueprint ID ({ConfigId}) does not match Entra-resolved ID ({ResolvedId}). Skipping resource IDs from file.",
                        configBlueprintId, resolvedBlueprintId);
                }
                else if (string.IsNullOrWhiteSpace(resolvedBlueprintId) && !string.IsNullOrWhiteSpace(configBlueprintId))
                {
                    // Refuse to delete a different blueprint from local config when --agent-name was not found in Entra.
                    logger.LogError(
                        "Blueprint '{Name}' not found in Entra, and the local a365.generated.config.json references a different blueprint ({ConfigId}).",
                        blueprintDisplayName, configBlueprintId);
                    logger.LogInformation("Run 'a365 cleanup' without --agent-name to clean up the local config's blueprint.");
                    return null;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning("Could not read generated config at {Path}: {Message}", generatedConfigPath, ex.Message);
            }
        }
        else
        {
            logger.LogWarning("No generated config found at {Path}. Resource IDs may be missing - resources must be deleted manually.", generatedConfigPath);
        }

        var blueprintId = resolvedBlueprintId ?? configBlueprintId;

        var config = new Agent365Config
        {
            TenantId = tenantId,
            ClientAppId = clientAppId ?? string.Empty,
            Environment = environment,
            GraphBaseUrl = graphApiService?.GraphBaseUrl ?? ConfigConstants.GetGraphBaseUrl(environment),
            AuthorityHost = graphApiService?.AuthorityHost ?? ConfigConstants.GetAuthorityHost(environment),
            AgentIdentityDisplayName = $"{canonicalAgentName} Identity",
            AgentBlueprintDisplayName = blueprintDisplayName,
            AgentDescription = canonicalAgentName,
            AiTeammate = false,
            UseBlueprint = true,
        };

        config.AgentBlueprintId = blueprintId;
        config.AgentBlueprintObjectId = resolvedBlueprintObjectId ?? agentBlueprintObjectId;
        config.AgentBlueprintServicePrincipalObjectId = agentBlueprintSpObjectId;
        config.AgentRegistrationId = agentRegistrationId;
        config.AgenticAppId = agenticAppId;
        config.AgentInstanceId = agentInstanceId;
        config.AgenticUserId = agenticUserId;

        logger.LogInformation("Bootstrap cleanup config:");
        using (logger.Indent())
        {
            logger.LogInformation("TenantId:        {TenantId}", tenantId);
            logger.LogInformation("ClientAppId:     {ClientAppId}", clientAppId ?? "(not found)");
            logger.LogInformation("BlueprintId:     {BlueprintId}", blueprintId ?? "(not found)");
            logger.LogInformation("BlueprintObjId:  {ObjectId}", config.AgentBlueprintObjectId ?? "(not found)");
            logger.LogInformation("BlueprintSP:     {SpId}", agentBlueprintSpObjectId ?? "(not found)");
            logger.LogInformation("AgentIdentitySP: {SpId}", agenticAppId ?? "(not found)");
            logger.LogInformation("RegistrationId:  {RegId}", agentRegistrationId ?? "(not found)");
        }

        return config;
    }

    private static Option<bool> CreateSkipOwnershipCheckOption() => new(
        "--skip-ownership-check",
        description: "Skip Microsoft Graph blueprint ownership verification when cleaning up by --agent-name (for tenant administrators).");

    internal static async Task<GraphApiService.ApplicationObjectIdLookupResult> ResolveBlueprintObjectIdForDeletionAsync(
        GraphApiService? graphApiService,
        Agent365Config config,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(config.AgentBlueprintObjectId))
        {
            graphApiService?.RememberApplicationObjectId(config.TenantId, config.AgentBlueprintObjectId);
            return new GraphApiService.ApplicationObjectIdLookupResult(
                GraphApiService.ApplicationObjectIdLookupStatus.Found,
                config.AgentBlueprintObjectId,
                StatusCode: 200);
        }

        if (string.IsNullOrWhiteSpace(config.AgentBlueprintId))
        {
            return new GraphApiService.ApplicationObjectIdLookupResult(
                GraphApiService.ApplicationObjectIdLookupStatus.NotFound);
        }

        // Never fall back to passing an unresolved appId to object-ID delete routes when Graph is unavailable.
        if (graphApiService is null)
        {
            return new GraphApiService.ApplicationObjectIdLookupResult(
                GraphApiService.ApplicationObjectIdLookupStatus.LookupFailed,
                ErrorMessage: "Microsoft Graph service is unavailable to resolve the blueprint directory object ID.");
        }

        var result = await graphApiService.ResolveApplicationObjectIdByAppIdWithStatusAsync(
            config.TenantId, config.AgentBlueprintId, ct);
        if (result.Status == GraphApiService.ApplicationObjectIdLookupStatus.Found &&
            !string.IsNullOrWhiteSpace(result.ObjectId))
        {
            config.AgentBlueprintObjectId = result.ObjectId;
        }

        return result;
    }

    private sealed record CleanupTargetIdentity(
        string? AgentBlueprintId,
        string? AgentBlueprintObjectId,
        string? AgentBlueprintDisplayName,
        string? AgentIdentityDisplayName,
        string? AgentDescription,
        string? AgenticAppId,
        string? AgenticUserId,
        string? AgentRegistrationId,
        string? AgentInstanceId,
        string? TenantId)
    {
        internal static CleanupTargetIdentity FromConfig(Agent365Config config) => new(
            config.AgentBlueprintId,
            config.AgentBlueprintObjectId,
            config.AgentBlueprintDisplayName,
            config.AgentIdentityDisplayName,
            config.AgentDescription,
            config.AgenticAppId,
            config.AgenticUserId,
            config.AgentRegistrationId,
            config.AgentInstanceId,
            config.TenantId);
    }

    private static bool GeneratedConfigFileMatchesTarget(
        string filePath,
        CleanupTargetIdentity target,
        bool requireExplicitMatch,
        ILogger? logger)
    {
        if (!File.Exists(filePath))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(filePath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return !requireExplicitMatch;

            return GeneratedConfigMatchesTarget(doc.RootElement, target, requireExplicitMatch, logger);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger?.LogWarning("Could not verify ownership of {Path}: {Message}", filePath, ex.Message);
            return !requireExplicitMatch;
        }
    }

    private static bool GeneratedConfigMatchesTarget(
        JsonElement generatedConfig,
        CleanupTargetIdentity target,
        bool requireExplicitMatch,
        ILogger? logger)
    {
        static bool ValuesMatch(string? expected, string? actual) =>
            !string.IsNullOrWhiteSpace(expected) &&
            !string.IsNullOrWhiteSpace(actual) &&
            string.Equals(expected.Trim(), actual.Trim(), StringComparison.OrdinalIgnoreCase);

        static bool ValuesConflict(string? expected, string? actual) =>
            !string.IsNullOrWhiteSpace(expected) &&
            !string.IsNullOrWhiteSpace(actual) &&
            !string.Equals(expected.Trim(), actual.Trim(), StringComparison.OrdinalIgnoreCase);

        var fileBlueprintId = SetupHelpers.GetJsonString(generatedConfig, "agentBlueprintId");
        var fileBlueprintObjectId = SetupHelpers.GetJsonString(generatedConfig, "agentBlueprintObjectId");
        var fileAppId = SetupHelpers.GetJsonString(generatedConfig, "AgenticAppId")
            ?? SetupHelpers.GetJsonString(generatedConfig, "agenticAppId");
        var fileUserId = SetupHelpers.GetJsonString(generatedConfig, "AgenticUserId")
            ?? SetupHelpers.GetJsonString(generatedConfig, "agenticUserId");
        var fileRegistrationId = SetupHelpers.GetJsonString(generatedConfig, "agentRegistrationId");
        var fileInstanceId = SetupHelpers.GetJsonString(generatedConfig, "agentInstanceId");

        if (ValuesConflict(target.AgentBlueprintId, fileBlueprintId))
        {
            logger?.LogWarning(
                "Generated config blueprint ID ({FileBlueprintId}) does not match targeted blueprint ({TargetBlueprintId}).",
                fileBlueprintId, target.AgentBlueprintId);
            return false;
        }

        if (ValuesConflict(target.AgentBlueprintObjectId, fileBlueprintObjectId))
        {
            logger?.LogWarning(
                "Generated config blueprint object ID ({FileObjectId}) does not match targeted blueprint ({TargetObjectId}).",
                fileBlueprintObjectId, target.AgentBlueprintObjectId);
            return false;
        }

        if (ValuesConflict(target.AgenticAppId, fileAppId) ||
            ValuesConflict(target.AgenticUserId, fileUserId) ||
            ValuesConflict(target.AgentRegistrationId, fileRegistrationId) ||
            ValuesConflict(target.AgentInstanceId, fileInstanceId))
        {
            return false;
        }

        if (!requireExplicitMatch)
            return true;

        var blueprintIdMatched = ValuesMatch(target.AgentBlueprintId, fileBlueprintId);
        var blueprintObjectIdMatched = ValuesMatch(target.AgentBlueprintObjectId, fileBlueprintObjectId);
        if (blueprintIdMatched || blueprintObjectIdMatched)
            return true;

        // If the file belongs to a blueprint that was not matched, never treat it as ours.
        if (!string.IsNullOrWhiteSpace(fileBlueprintId) || !string.IsNullOrWhiteSpace(fileBlueprintObjectId))
        {
            logger?.LogWarning(
                "Generated config belongs to blueprint {FileBlueprintId}, which does not match the targeted agent.",
                fileBlueprintId ?? fileBlueprintObjectId);
            return false;
        }

        return ValuesMatch(target.AgenticAppId, fileAppId) ||
               ValuesMatch(target.AgenticUserId, fileUserId) ||
               ValuesMatch(target.AgentRegistrationId, fileRegistrationId) ||
               ValuesMatch(target.AgentInstanceId, fileInstanceId);
    }

    private static bool StaticConfigFileMatchesTarget(
        string filePath,
        CleanupTargetIdentity target,
        bool localGeneratedMatched,
        ILogger? logger)
    {
        if (!File.Exists(filePath))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(filePath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            var root = doc.RootElement;

            static bool ValuesMatch(string? expected, string? actual) =>
                !string.IsNullOrWhiteSpace(expected) &&
                !string.IsNullOrWhiteSpace(actual) &&
                string.Equals(expected.Trim(), actual.Trim(), StringComparison.OrdinalIgnoreCase);

            static bool ValuesConflict(string? expected, string? actual) =>
                !string.IsNullOrWhiteSpace(expected) &&
                !string.IsNullOrWhiteSpace(actual) &&
                !string.Equals(expected.Trim(), actual.Trim(), StringComparison.OrdinalIgnoreCase);

            var fileTenantId = SetupHelpers.GetJsonString(root, "tenantId");
            var fileBlueprintId = SetupHelpers.GetJsonString(root, "agentBlueprintId");
            var fileBlueprintObjectId = SetupHelpers.GetJsonString(root, "agentBlueprintObjectId");
            var fileBlueprintDisplayName = SetupHelpers.GetJsonString(root, "agentBlueprintDisplayName");
            var fileIdentityDisplayName = SetupHelpers.GetJsonString(root, "agentIdentityDisplayName");
            var fileAgentDescription = SetupHelpers.GetJsonString(root, "agentDescription");

            if (ValuesConflict(target.TenantId, fileTenantId) ||
                ValuesConflict(target.AgentBlueprintId, fileBlueprintId) ||
                ValuesConflict(target.AgentBlueprintObjectId, fileBlueprintObjectId) ||
                ValuesConflict(target.AgentBlueprintDisplayName, fileBlueprintDisplayName) ||
                ValuesConflict(target.AgentIdentityDisplayName, fileIdentityDisplayName))
            {
                return false;
            }

            return localGeneratedMatched ||
                   ValuesMatch(target.AgentBlueprintId, fileBlueprintId) ||
                   ValuesMatch(target.AgentBlueprintObjectId, fileBlueprintObjectId) ||
                   ValuesMatch(target.AgentBlueprintDisplayName, fileBlueprintDisplayName) ||
                   ValuesMatch(target.AgentIdentityDisplayName, fileIdentityDisplayName) ||
                   ValuesMatch(target.AgentDescription, fileAgentDescription);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger?.LogWarning("Could not verify ownership of {Path}: {Message}", filePath, ex.Message);
            return false;
        }
    }

    private static bool TryValidateCleanupOptions(
        System.CommandLine.Invocation.InvocationContext context,
        Option<string?> agentNameOption,
        Option<string?> tenantIdOption,
        ILogger logger,
        out string? canonicalAgentName,
        out string? canonicalTenantId)
    {
        canonicalAgentName = null;
        canonicalTenantId = null;

        if (context.ParseResult.CommandResult.FindResultFor(agentNameOption) is not null)
        {
            var rawAgentName = context.ParseResult.GetValueForOption(agentNameOption);
            if (!CommandArgumentGuard.TryValidateAndCanonicalizeAgentName(
                    rawAgentName, out var parsedAgentName, out var error))
            {
                logger.LogError("Invalid --agent-name value: {Error}", error);
                context.ExitCode = 1;
                return false;
            }

            canonicalAgentName = parsedAgentName;
        }

        if (context.ParseResult.CommandResult.FindResultFor(tenantIdOption) is not null)
        {
            var rawTenantId = context.ParseResult.GetValueForOption(tenantIdOption);
            if (string.IsNullOrWhiteSpace(rawTenantId))
            {
                logger.LogError("Invalid --tenant-id value: tenant ID cannot be empty or whitespace.");
                context.ExitCode = 1;
                return false;
            }

            canonicalTenantId = rawTenantId.Trim();
        }

        return true;
    }

    private static bool TryCanonicalizeCleanupConfigIds(Agent365Config config, ILogger logger)
    {
        static bool CheckOptionalGuid(string? value, string fieldName, ILogger log, out string? canonical)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                canonical = value;
                return true;
            }

            if (!CommandArgumentGuard.TryCanonicalizeGuid(value, out var parsed))
            {
                log.LogError("Invalid {FieldName} value '{Value}' in configuration: must be a valid GUID.", fieldName, value);
                canonical = null;
                return false;
            }

            canonical = parsed;
            return true;
        }

        static bool CheckOptionalRegistrationId(string? value, string fieldName, ILogger log, out string? canonical)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                canonical = value;
                return true;
            }

            if (!CommandArgumentGuard.TryValidateRegistrationId(value, out var parsed))
            {
                log.LogError("Invalid {FieldName} value '{Value}' in configuration: contains disallowed characters.", fieldName, value);
                canonical = null;
                return false;
            }

            canonical = parsed;
            return true;
        }

        if (!CheckOptionalGuid(config.AgentBlueprintId, nameof(config.AgentBlueprintId), logger, out var blueprintId) ||
            !CheckOptionalGuid(config.AgentBlueprintObjectId, nameof(config.AgentBlueprintObjectId), logger, out var blueprintObjId) ||
            !CheckOptionalGuid(config.AgentBlueprintServicePrincipalObjectId, nameof(config.AgentBlueprintServicePrincipalObjectId), logger, out var blueprintSpId) ||
            !CheckOptionalGuid(config.AgenticAppId, nameof(config.AgenticAppId), logger, out var agenticAppId) ||
            !CheckOptionalGuid(config.AgenticUserId, nameof(config.AgenticUserId), logger, out var agenticUserId) ||
            !CheckOptionalRegistrationId(config.AgentRegistrationId, nameof(config.AgentRegistrationId), logger, out var registrationId) ||
            !CheckOptionalGuid(config.AgentInstanceId, nameof(config.AgentInstanceId), logger, out var instanceId) ||
            !CheckOptionalGuid(config.BotId, nameof(config.BotId), logger, out var botId) ||
            !CheckOptionalGuid(config.BotMsaAppId, nameof(config.BotMsaAppId), logger, out var botMsaAppId))
        {
            return false;
        }

        config.AgentBlueprintId = blueprintId;
        config.AgentBlueprintObjectId = blueprintObjId;
        config.AgentBlueprintServicePrincipalObjectId = blueprintSpId;
        config.AgenticAppId = agenticAppId;
        config.AgenticUserId = agenticUserId;
        config.AgentRegistrationId = registrationId;
        config.AgentInstanceId = instanceId;
        config.BotId = botId;
        config.BotMsaAppId = botMsaAppId;
        return true;
    }

    private static async Task<bool> VerifyAgentNameBlueprintOwnershipAsync(
        GraphApiService? graphApiService,
        Agent365Config config,
        bool skipOwnershipCheck,
        ILogger logger,
        CancellationToken ct)
    {
        if (skipOwnershipCheck)
        {
            logger.LogWarning("Skipping Microsoft Graph blueprint ownership verification (--skip-ownership-check).");
            return true;
        }

        if (string.IsNullOrWhiteSpace(config.AgentBlueprintId) &&
            string.IsNullOrWhiteSpace(config.AgentBlueprintObjectId))
        {
            return true;
        }

        var displayId = config.AgentBlueprintId ?? config.AgentBlueprintObjectId;
        if (graphApiService is null)
        {
            logger.LogError(
                "Aborting cleanup: Microsoft Graph service is unavailable to verify ownership of blueprint '{DisplayName}' ({BlueprintId}). " +
                "Re-run with --skip-ownership-check if you are a tenant administrator.",
                config.AgentBlueprintDisplayName, displayId);
            return false;
        }

        // Fail closed on both false and null (indeterminate) so --yes never bypasses ownership verification.
        string[] ownershipScopes =
        [
            AuthenticationConstants.ApplicationReadAllScope,
            AuthenticationConstants.UserReadScope
        ];
        bool? isOwner = !string.IsNullOrWhiteSpace(config.AgentBlueprintObjectId)
            ? await graphApiService.IsApplicationOwnerAsync(
                config.TenantId, config.AgentBlueprintObjectId, userObjectId: null, ct: ct, scopes: ownershipScopes)
            : await graphApiService.IsApplicationOwnerByAppIdAsync(
                config.TenantId, config.AgentBlueprintId!, ct, scopes: ownershipScopes);

        if (isOwner == true)
        {
            logger.LogDebug("Verified signed-in user is an owner of blueprint {BlueprintId}.", displayId);
            return true;
        }

        if (isOwner == false)
        {
            logger.LogError(
                "Aborting cleanup: signed-in user is not an owner of blueprint '{DisplayName}' ({BlueprintId}). " +
                "Re-run with --skip-ownership-check if you are a tenant administrator.",
                config.AgentBlueprintDisplayName, displayId);
            return false;
        }

        logger.LogError(
            "Aborting cleanup: could not verify ownership of blueprint '{DisplayName}' ({BlueprintId}) via Microsoft Graph. " +
            "Re-run with --skip-ownership-check if you are a tenant administrator.",
            config.AgentBlueprintDisplayName, displayId);
        return false;
    }

    private static bool TryValidateOptionalLocalGuid(
        string? rawValue,
        string fieldName,
        string path,
        ILogger logger,
        out string? canonicalValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            canonicalValue = null;
            return true;
        }

        if (!CommandArgumentGuard.TryCanonicalizeGuid(rawValue, out var parsed))
        {
            logger.LogError("Invalid {FieldName} value '{Value}' in {Path}: must be a valid GUID.", fieldName, rawValue, path);
            canonicalValue = null;
            return false;
        }

        canonicalValue = parsed;
        return true;
    }

    private static bool TryValidateOptionalLocalRegistrationId(
        string? rawValue,
        string fieldName,
        string path,
        ILogger logger,
        out string? canonicalValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            canonicalValue = null;
            return true;
        }

        if (!CommandArgumentGuard.TryValidateRegistrationId(rawValue, out var parsed))
        {
            logger.LogError("Invalid {FieldName} value '{Value}' in {Path}: contains disallowed characters.", fieldName, rawValue, path);
            canonicalValue = null;
            return false;
        }

        canonicalValue = parsed;
        return true;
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