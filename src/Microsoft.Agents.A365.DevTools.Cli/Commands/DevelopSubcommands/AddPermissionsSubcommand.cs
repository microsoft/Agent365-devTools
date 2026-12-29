// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Extensions.Logging;
using System.CommandLine;

namespace Microsoft.Agents.A365.DevTools.Cli.Commands.DevelopSubcommands;

/// <summary>
/// AddPermissions subcommand - Adds MCP server API permissions to a custom application
/// </summary>
internal static class AddPermissionsSubcommand
{
    public static Command CreateCommand(
        ILogger logger,
        IConfigService configService,
        GraphApiService graphApiService,
        AgentBlueprintService blueprintService)
    {
        var command = new Command(
            "add-permissions",
            "Add MCP server API permissions to a custom application");

        var manifestOption = new Option<FileInfo?>(
            ["--manifest", "-m"],
            description: "Path to ToolingManifest.json (defaults to current directory)");

        var appIdOption = new Option<string>(
            ["--app-id"],
            description: "Application (client) ID to add permissions to. If not specified, uses the clientAppId from config")
        {
            IsRequired = false
        };

        var scopesOption = new Option<string[]?>(
            ["--scopes"],
            description: "Specific scopes to add (e.g., McpServers.Mail.All McpServers.Calendar.All). If not specified, uses all scopes from ToolingManifest.json")
        {
            AllowMultipleArgumentsPerToken = true
        };

        var verboseOption = new Option<bool>(
            ["--verbose", "-v"],
            description: "Show detailed output");

        var dryRunOption = new Option<bool>(
            ["--dry-run"],
            description: "Show what would be done without executing");

        command.AddOption(manifestOption);
        command.AddOption(appIdOption);
        command.AddOption(scopesOption);
        command.AddOption(verboseOption);
        command.AddOption(dryRunOption);

        command.SetHandler(async (System.CommandLine.Invocation.InvocationContext context) =>
        {
            var manifest = context.ParseResult.GetValueForOption(manifestOption);
            var appId = context.ParseResult.GetValueForOption(appIdOption);
            var scopes = context.ParseResult.GetValueForOption(scopesOption);
            var dryRun = context.ParseResult.GetValueForOption(dryRunOption);
            _ = context.ParseResult.GetValueForOption(verboseOption);

            try
            {
                var configFile = new FileInfo("a365.config.json");
                logger.LogInformation("Adding MCP server permissions to application...");
                logger.LogInformation("");

                // Check if config file exists or if --app-id was provided
                var setupConfig = File.Exists(configFile.FullName)
                    ? await configService.LoadAsync(configFile.FullName)
                    : null;
                graphApiService.ConfigureCloudEndpoints(setupConfig ?? new Agent365Config
                {
                    Environment = Environment.GetEnvironmentVariable("A365_ENVIRONMENT") ?? "prod"
                });

                if (setupConfig == null && string.IsNullOrWhiteSpace(appId))
                {
                    logger.LogError("Application ID required. Use --app-id to specify it, or run from your agent project directory.");
                    logger.LogInformation("");
                    logger.LogInformation("  a365 develop addpermissions --app-id <your-app-id>");
                    context.ExitCode = 1;
                    return;
                }

                // Determine target application ID
                string targetAppId;
                if (!string.IsNullOrWhiteSpace(appId))
                {
                    targetAppId = appId;
                    logger.LogInformation("Target Application ID (from --app-id): {AppId}", targetAppId);
                }
                else if (setupConfig != null && !string.IsNullOrWhiteSpace(setupConfig.ClientAppId))
                {
                    targetAppId = setupConfig.ClientAppId;
                    logger.LogInformation("Target Application ID (from config): {AppId}", targetAppId);
                }
                else
                {
                    logger.LogError("No application ID specified. Use --app-id or ensure ClientAppId is set in config.");
                    logger.LogInformation("");
                    logger.LogInformation("Example: a365 develop addpermissions --app-id <your-app-id>");
                    context.ExitCode = 1;
                    return;
                }

                // Determine manifest path
                var manifestPath = manifest?.FullName
                    ?? Path.Combine(setupConfig?.DeploymentProjectPath ?? Environment.CurrentDirectory, McpConstants.ToolingManifestFileName);

                var environment = setupConfig?.Environment ?? "prod";
                var atgResourceAppId = ConfigConstants.GetAgent365ToolsResourceAppId(environment);

                // Determine which scopes to add.
                // Explicit --scopes: single ATG call (no audience info available).
                // Manifest: per-audience calls via GetScopesByAudienceAsync (V1 + V2 support).
                string[]? requestedScopes = null;
                Dictionary<string, string[]>? scopesByAudience = null;

                if (scopes != null && scopes.Length > 0)
                {
                    var invalidScopes = scopes
                        .Where(s => !PermissionIntegrityHelper.IsValidScopeOrRole(s))
                        .ToList();
                    if (invalidScopes.Count > 0)
                    {
                        logger.LogError("Invalid scope value(s): {Scopes}", string.Join(", ", invalidScopes));
                        context.ExitCode = 1;
                        return;
                    }

                    requestedScopes = scopes;
                    logger.LogInformation("Using user-specified scopes: {Scopes}", string.Join(", ", requestedScopes));
                    logger.LogInformation("");
                }
                else
                {
                    if (!File.Exists(manifestPath))
                    {
                        logger.LogError("ToolingManifest.json not found at: {Path}", manifestPath);
                        logger.LogInformation("");
                        logger.LogInformation("Please ensure ToolingManifest.json exists in your project directory");
                        logger.LogInformation("or specify scopes explicitly with --scopes option.");
                        logger.LogInformation("");
                        logger.LogInformation("Example: a365 develop addpermissions --scopes McpServers.Mail.All McpServers.Calendar.All");
                        context.ExitCode = 1;
                        return;
                    }

                    var manifestWarnings = new List<string>();
                    var manifestErrors = await PermissionIntegrityHelper.ValidateToolingManifestFileAsync(
                        manifestPath, warnings: manifestWarnings, logger: logger);
                    foreach (var warning in manifestWarnings)
                        logger.LogWarning("ToolingManifest.json warning: {Warning}", warning);
                    if (manifestErrors.Count > 0)
                    {
                        foreach (var error in manifestErrors)
                            logger.LogError("Invalid ToolingManifest.json: {Error}", error);
                        context.ExitCode = 1;
                        return;
                    }

                    logger.LogInformation("Reading MCP server configuration from: {Path}", manifestPath);

                    scopesByAudience = await ManifestHelper.GetScopesByAudienceAsync(manifestPath, resolvedAtgAppId: atgResourceAppId);

                    if (scopesByAudience.Count == 0)
                    {
                        logger.LogError("No scopes found in ToolingManifest.json");
                        logger.LogInformation("You can specify scopes explicitly with --scopes option.");
                        context.ExitCode = 1;
                        return;
                    }

                    var totalScopes = scopesByAudience.Values.SelectMany(s => s).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                    logger.LogInformation("Found {AudienceCount} audience(s) with {ScopeCount} unique scope(s) from manifest",
                        scopesByAudience.Count, totalScopes);
                }

                logger.LogInformation("");

                // Dry run mode
                if (dryRun)
                {
                    logger.LogInformation("DRY RUN: Add MCP Server Permissions");
                    logger.LogInformation("Would add the following permissions to application {AppId}:", targetAppId);
                    logger.LogInformation("");
                    if (scopesByAudience != null)
                    {
                        foreach (var kvp in scopesByAudience)
                            logger.LogInformation("  {ResourceAppId} — {Scopes}", kvp.Key, string.Join(", ", kvp.Value));
                    }
                    else
                    {
                        logger.LogInformation("  {ResourceAppId} — {Scopes}", atgResourceAppId, string.Join(", ", requestedScopes!));
                    }
                    logger.LogInformation("");
                    logger.LogInformation("No changes made (dry run mode)");
                    return;
                }

                // Add permissions to the application
                logger.LogInformation("Adding permissions to application...");
                logger.LogInformation("");

                string tenantId = await TenantDetectionHelper.DetectTenantIdAsync(setupConfig, logger) ?? string.Empty;

                bool success = true;
                if (scopesByAudience != null)
                {
                    // Per-audience calls — one entry per resource app ID (V1 + V2)
                    foreach (var kvp in scopesByAudience)
                    {
                        logger.LogInformation("Processing resource: {ResourceAppId}", kvp.Key);
                        try
                        {
                            var ok = await blueprintService.AddRequiredResourceAccessAsync(
                                tenantId, targetAppId, kvp.Key, kvp.Value, isDelegated: true);
                            if (ok)
                                logger.LogInformation("  Added permissions for {ResourceAppId}", kvp.Key);
                            else
                            {
                                logger.LogError("  Failed to add permissions for {ResourceAppId}", kvp.Key);
                                success = false;
                            }
                        }
                        catch (Exception ex)
                        {
                            logger.LogError("  {ResourceAppId}: {Message}", kvp.Key, ex.Message);
                            logger.LogDebug("    {StackTrace}", ex.StackTrace);
                            success = false;
                        }
                    }
                }
                else
                {
                    // Explicit --scopes: single ATG call
                    logger.LogInformation("Processing resource: {ResourceAppId}", atgResourceAppId);
                    try
                    {
                        success = await blueprintService.AddRequiredResourceAccessAsync(
                            tenantId, targetAppId, atgResourceAppId, requestedScopes!, isDelegated: true);
                        if (success)
                            logger.LogInformation("  Added permissions for {ResourceAppId}", atgResourceAppId);
                        else
                            logger.LogError("  Failed to add permissions for {ResourceAppId}", atgResourceAppId);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError("  Exception adding permissions for {ResourceAppId}: {Message}", atgResourceAppId, ex.Message);
                        logger.LogDebug("    {StackTrace}", ex.StackTrace);
                        success = false;
                    }
                }

                logger.LogInformation("");

                // Summary
                logger.LogInformation("=== Summary ===");

                if (success)
                {
                    logger.LogInformation("All permissions added successfully");
                    logger.LogInformation("");
                    logger.LogInformation("  Review permissions in Azure Portal: https://portal.azure.com/#view/Microsoft_AAD_RegisteredApps/ApplicationMenuBlade/~/CallAnAPI/appId/{AppId}", targetAppId);
                }
                else
                {
                    logger.LogWarning("Permission addition failed. Review the errors above.");
                    context.ExitCode = 1;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to add MCP server permissions: {Message}", ex.Message);
                context.ExitCode = 1;
            }
        });

        return command;
    }
}
