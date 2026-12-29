// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Core;
using Azure.Identity;
using Microsoft.Agents.A365.DevTools.Cli.Commands;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Services.Requirements;
using Microsoft.Agents.A365.DevTools.Cli.Services.Requirements.RequirementChecks;
using Microsoft.Agents.A365.DevTools.Cli.Services.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using System.CommandLine;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Microsoft.Agents.A365.DevTools.Cli.Commands.SetupSubcommands;

/// <summary>
/// Result of blueprint creation including endpoint registration status
/// </summary>
internal class BlueprintCreationResult
{
    public bool BlueprintCreated { get; set; }
    public bool BlueprintAlreadyExisted { get; set; }
    public bool EndpointRegistered { get; set; }
    public bool EndpointAlreadyExisted { get; set; }
    /// <summary>
    /// Indicates whether endpoint registration was attempted (vs. skipped via --no-endpoint or missing config)
    /// </summary>
    public bool EndpointRegistrationAttempted { get; set; }

    /// <summary>
    /// The reason endpoint registration failed, when EndpointRegistered is false and EndpointRegistrationAttempted is true.
    /// Null if registration succeeded or was not attempted.
    /// </summary>
    public string? EndpointRegistrationFailureReason { get; set; }

    /// <summary>
    /// Indicates whether Graph admin consent (OAuth2 permissions) was granted.
    /// </summary>
    public bool GraphPermissionsConfigured { get; set; }
    /// <summary>
    /// Indicates whether Graph inheritable permissions failed to be configured.
    /// This is critical for agent token exchange functionality.
    /// </summary>
    public bool GraphInheritablePermissionsFailed { get; set; }
    /// <summary>
    /// Error message when Graph inheritable permissions fail.
    /// </summary>
    public string? GraphInheritablePermissionsError { get; set; }

    /// <summary>
    /// True when the client secret could not be created automatically (e.g. Forbidden) and
    /// the user must create it manually and re-run setup. The summary should surface this as
    /// an Action Required item.
    /// </summary>
    public bool ClientSecretManualActionRequired { get; set; }

    /// <summary>
    /// Indicates whether the Federated Identity Credential was successfully configured.
    /// When false and MSI was expected, agent token exchange will not work at runtime.
    /// </summary>
    public bool FederatedCredentialConfigured { get; set; }

    /// <summary>
    /// Error message when Federated Identity Credential configuration fails.
    /// </summary>
    public string? FederatedCredentialError { get; set; }

    /// <summary>
    /// The admin consent URL when consent was not granted because the current user lacks an admin role.
    /// Non-null indicates a tenant administrator must complete consent at this URL.
    /// </summary>
    public string? AdminConsentUrl { get; set; }

    /// <summary>
    /// True when custom blueprint permission reconciliation failed or was aborted (e.g. unapproved expansion).
    /// </summary>
    public bool CustomPermissionsFailed { get; set; }
}

/// <summary>
/// Blueprint subcommand - Creates agent blueprint (Entra ID application)
/// Required Permissions: Agent ID Developer role
/// </summary>
internal static class BlueprintSubcommand
{
    // Client secret validation constants
    private const int ClientSecretValidationMaxRetries = 2;

    /// <summary>
    /// Returns the requirement checks for <c>setup blueprint</c>.
    /// Composes SetupCommand base checks + Location + ClientApp.
    /// </summary>
    public static List<Services.Requirements.IRequirementCheck> GetChecks(
        AzureAuthValidator auth,
        IClientAppValidator clientAppValidator)
    {
        var checks = new List<Services.Requirements.IRequirementCheck>(SetupCommand.GetBaseChecks(auth))
        {
            new ClientAppRequirementCheck(clientAppValidator),
            // Verify the wids optional claim too — its absence is what silently breaks GA role detection
            // in the batch permissions orchestrator and leaves the blueprint with no granted scopes/roles.
            new WidsOptionalClaimRequirementCheck(clientAppValidator),
        };

        return checks;
    }
    private const int ClientSecretValidationRetryDelayMs = 1000;
    private const int ClientSecretValidationTimeoutSeconds = 10;

    public static Command CreateCommand(
        ILogger logger,
        IConfigService configService,
        CommandExecutor executor,
        AzureAuthValidator authValidator,
        PlatformDetector platformDetector,
        ITeamsGraphBackendConfigurator backendConfigurator,
        GraphApiService graphApiService,
        AgentBlueprintService blueprintService,
        IClientAppValidator clientAppValidator,
        BlueprintLookupService blueprintLookupService,
        FederatedCredentialService federatedCredentialService,
        IConfirmationProvider? confirmationProvider = null,
        IBootstrapConfigResolver? resolver = null)
    {
        var command = new Command("blueprint",
            "Create agent blueprint (Entra ID application registration)\n" +
            "Minimum required permissions: Agent ID Developer role\n");

        var agentNameOption = new Option<string?>(
            ["--agent-name", "-n"],
            description: "Agent base name. When provided, no config file is required.\n" +
                         "TenantId is auto-detected from 'az account show' (override with --tenant-id).");

        var tenantIdOption = new Option<string?>(
            "--tenant-id",
            description: "Azure AD tenant ID. Overrides auto-detection. Use with --agent-name.");

        var verboseOption = new Option<bool>(
            ["--verbose", "-v"],
            description: "Show detailed output");

        var dryRunOption = new Option<bool>(
            "--dry-run",
            description: "Show what would be done without executing");

        var skipEndpointRegistrationOption = new Option<bool>(
            "--no-endpoint",
            description: "Do not register messaging endpoint (blueprint only)");

        var endpointOnlyOption = new Option<bool>(
            "--endpoint-only",
            description: "Register messaging endpoint only (requires existing blueprint)");

        var updateEndpointOption = new Option<string?>(
            "--update-endpoint",
            description: "Delete the existing messaging endpoint and register a new one with the specified URL");

        var messagingEndpointOption = new Option<string?>(
            "--messaging-endpoint",
            description: "HTTPS URL to register with --endpoint-only. Overrides the messagingEndpoint value\n" +
                        "in config. Typically used after deploy, once the agent's callback URL is known.");

        var skipRequirementsOption = new Option<bool>(
            "--skip-requirements",
            description: "Skip requirements validation check\n" +
                        "Use with caution: setup may fail if prerequisites are not met");

        var m365Option = new Option<bool>(
            "--m365",
            description: "Treat this agent as an M365 agent. Optional on this command — --endpoint-only and " +
                        "--update-endpoint already use the M365 (Teams Graph) path automatically. To configure " +
                        "the messaging endpoint as part of full setup, use 'a365 setup all --m365'.");

        var showSecretOption = new Option<bool>(
            "--show-secret",
            description: "Display the stored blueprint client secret in plaintext.\n" +
                         "No setup steps are performed.\n" +
                         "Requires the same machine and user account that ran setup.");

        var blueprintAudienceOption = SetupHelpers.CreateBlueprintAudienceOption();
        var approvePermissionChangesOption = SetupHelpers.CreateApprovePermissionChangesOption();

        command.AddOption(agentNameOption);
        command.AddOption(tenantIdOption);
        command.AddOption(verboseOption);
        command.AddOption(dryRunOption);
        command.AddOption(skipEndpointRegistrationOption);
        command.AddOption(endpointOnlyOption);
        command.AddOption(updateEndpointOption);
        command.AddOption(messagingEndpointOption);
        command.AddOption(skipRequirementsOption);
        command.AddOption(m365Option);
        command.AddOption(showSecretOption);
        command.AddOption(blueprintAudienceOption);
        command.AddOption(approvePermissionChangesOption);

        command.SetHandler(async (System.CommandLine.Invocation.InvocationContext context) =>
        {
            var config = new FileInfo("a365.config.json");
            var agentName = context.ParseResult.GetValueForOption(agentNameOption);
            var tenantIdFlag = context.ParseResult.GetValueForOption(tenantIdOption);
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var dryRun = context.ParseResult.GetValueForOption(dryRunOption);
            var skipEndpointRegistration = context.ParseResult.GetValueForOption(skipEndpointRegistrationOption);
            var endpointOnly = context.ParseResult.GetValueForOption(endpointOnlyOption);
            var updateEndpoint = context.ParseResult.GetValueForOption(updateEndpointOption);
            var approvePermissionChanges = context.ParseResult.GetValueForOption(approvePermissionChangesOption);
            // Distinguish "option omitted" from "explicitly passed empty" — the latter is a hard error,
            // not silently treated as omitted (which would later no-op or fall back to config).
            var messagingEndpointSpecified = context.ParseResult.CommandResult.FindResultFor(messagingEndpointOption) != null;
            var messagingEndpointFlag = context.ParseResult.GetValueForOption(messagingEndpointOption)?.Trim();
            var skipRequirements = context.ParseResult.GetValueForOption(skipRequirementsOption);
            var isM365 = context.ParseResult.GetValueForOption(m365Option);
            // Endpoint operations always go through Teams Graph (the M365 path), so infer --m365 for
            // --endpoint-only / --update-endpoint — users shouldn't have to pass it. ('setup all' keeps
            // --m365 explicit because there it also affects the granted permission set.)
            if (endpointOnly || !string.IsNullOrWhiteSpace(updateEndpoint))
                isM365 = true;
            var showSecret = context.ParseResult.GetValueForOption(showSecretOption);
            var ct = context.GetCancellationToken();

            // --show-secret: read-only local operation — reads generated config directly so it works
            // even when a365.config.json is absent (e.g. retrieving from a different machine copy).
            if (showSecret)
            {
                var generatedConfigPath = ConfigService.GetGeneratedConfigFilePath();

                string? storedSecret = null;
                bool storedIsProtected = false;

                if (generatedConfigPath != null)
                {
                    try
                    {
                        FileSecurityHelper.WarnIfOverlyPermissive(generatedConfigPath, logger);
                        var json = await File.ReadAllTextAsync(generatedConfigPath);
                        var node = JsonNode.Parse(json)?.AsObject();
                        storedSecret = node?["agentBlueprintClientSecret"]?.GetValue<string>();
                        storedIsProtected = (node?["agentBlueprintClientSecretProtected"]?.GetValue<bool>() ?? false)
                            || SecretProtectionHelper.IsProtectedEnvelope(storedSecret);
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex, "Could not read stored secret");
                    }
                }

                if (string.IsNullOrWhiteSpace(storedSecret))
                {
                    logger.LogError("No blueprint client secret found.");
                    logger.LogInformation("");
                    logger.LogInformation("To generate one, run:");
                    logger.LogInformation("  a365 setup blueprint --agent-name <name>");
                    logger.LogInformation("");
                    logger.LogInformation("The secret is displayed at creation time.");
                    context.ExitCode = 1;
                    return;
                }

                var plaintext = Helpers.SecretProtectionHelper.UnprotectSecret(storedSecret, storedIsProtected, logger);

                // If the secret was stored as protected but the result equals the input,
                // decryption did not succeed (different machine/user, missing keyring/key file, or corrupt blob).
                // Print an error rather than writing the encrypted blob to the terminal.
                if (storedIsProtected && string.Equals(plaintext, storedSecret, StringComparison.Ordinal))
                {
                    logger.LogError("Cannot decrypt the stored blueprint client secret.");
                    logger.LogInformation("");
                    if (OperatingSystem.IsWindows())
                        logger.LogInformation("The secret was encrypted for a different user account, machine, or platform.");
                    else if (!SecretProtectionHelper.IsProtectedEnvelope(storedSecret))
                        logger.LogInformation("The secret was encrypted with Windows DPAPI and cannot be decrypted on this platform.");
                    else
                        logger.LogInformation("The encryption key was not found in the OS credential store or local key file for this user account.");
                    logger.LogInformation("To generate a new client secret, run:");
                    logger.LogInformation("  a365 setup blueprint --agent-name <name>");
                    context.ExitCode = 1;
                    return;
                }

                logger.LogInformation("");
                Console.WriteLine($"  Blueprint client secret: {plaintext}");
                logger.LogDebug("  Blueprint client secret: [displayed to terminal]");
                logger.LogInformation("");
                return;
            }

            // Generate correlation ID at workflow entry point
            var correlationId = HttpClientFactory.GenerateCorrelationId();
            logger.LogDebug("Starting blueprint setup (CorrelationId: {CorrelationId})", correlationId);

            // Validate mutually exclusive options
            if (!ValidateMutuallyExclusiveOptions(
                updateEndpoint: updateEndpoint,
                endpointOnly: endpointOnly,
                skipEndpointRegistration: skipEndpointRegistration,
                logger: logger))
            {
                context.ExitCode = 1;
                return;
            }

            if (messagingEndpointSpecified && string.IsNullOrWhiteSpace(messagingEndpointFlag))
            {
                logger.LogError("--messaging-endpoint requires an HTTPS URL value (e.g. https://my-agent.example.com/api/messages).");
                context.ExitCode = 1;
                return;
            }

            // --messaging-endpoint is consumed only by the --endpoint-only registration path. Fail fast
            // rather than accepting a value that would be silently ignored on a normal blueprint run.
            if (messagingEndpointSpecified && !endpointOnly)
            {
                logger.LogError("--messaging-endpoint applies only with --endpoint-only. To replace an existing endpoint, use --update-endpoint <url>.");
                context.ExitCode = 1;
                return;
            }

            // --messaging-endpoint validation: must be a well-formed HTTPS URL when supplied.
            if (!string.IsNullOrWhiteSpace(messagingEndpointFlag) &&
                (!Uri.TryCreate(messagingEndpointFlag, UriKind.Absolute, out var msgEndpointUri) ||
                 msgEndpointUri.Scheme != Uri.UriSchemeHttps))
            {
                logger.LogError("Invalid --messaging-endpoint value '{Value}'. Provide a valid HTTPS URL (e.g. https://my-agent.example.com/api/messages).", messagingEndpointFlag);
                context.ExitCode = 1;
                return;
            }

            if (!SetupHelpers.TryGetBlueprintAudienceOption(context, blueprintAudienceOption, logger, out var blueprintAudienceFlag))
                return;

            // Dry-run: attempt config resolution gracefully so the flag works without a config file.
            if (dryRun)
            {
                var dryRunConfig = await DryRunHelper.TryLoadConfigForDryRunAsync(
                    agentName, tenantIdFlag, config, resolver, configService, isCleanupMode: false, ct);
                var dryRunSavedAudience = dryRunConfig?.AgentBlueprintSignInAudience;
                if (!string.IsNullOrWhiteSpace(agentName)
                    && !SetupHelpers.TryResolveBootstrapBlueprintAudience(blueprintAudienceFlag, config.FullName, dryRunConfig?.TenantId, logger, out dryRunSavedAudience))
                {
                    context.ExitCode = 1;
                    return;
                }

                logger.LogInformation("Dry run: a365 setup blueprint --dry-run");
                logger.LogInformation("");
                logger.LogInformation("Would create Entra ID application:");
                if (!string.IsNullOrWhiteSpace(dryRunConfig?.AgentBlueprintDisplayName))
                    logger.LogInformation("  - Display Name: {DisplayName}", dryRunConfig!.AgentBlueprintDisplayName);
                else
                    logger.LogInformation("  - Display Name: (pass --agent-name to preview)");
                if (!string.IsNullOrWhiteSpace(dryRunConfig?.TenantId))
                    logger.LogInformation("  - Tenant: {TenantId}", dryRunConfig!.TenantId);
                var dryRunAudience = ConfigConstants.ResolveBlueprintSignInAudience(
                    blueprintAudienceFlag, dryRunSavedAudience);
                logger.LogInformation("  - Sign-in audience: {Audience} ({Label})",
                    dryRunAudience, ConfigConstants.GetBlueprintAudienceLabel(dryRunAudience));
                logger.LogInformation("  - Would request admin consent for Graph and Connectivity APIs");
                if (!skipEndpointRegistration)
                    logger.LogInformation("  - Would register messaging endpoint");
                logger.LogInformation("");
                logger.LogInformation("No changes made. Run without --dry-run to proceed.");
                return;
            }

            Agent365Config? setupConfig;
            if (resolver != null)
                setupConfig = await resolver.ResolveAsync(agentName, tenantIdFlag, config, isCleanupMode: false, ct);
            else
                setupConfig = await configService.LoadAsync(config.FullName);
            if (setupConfig is null) { context.ExitCode = 1; return; }

            // --agent-name builds config without reading a365.config.json; keep its saved audience.
            if (!string.IsNullOrWhiteSpace(agentName))
            {
                if (!SetupHelpers.TryResolveBootstrapBlueprintAudience(blueprintAudienceFlag, config.FullName, setupConfig.TenantId, logger, out var bootstrapAudience))
                {
                    context.ExitCode = 1;
                    return;
                }
                if (bootstrapAudience is not null)
                    setupConfig = setupConfig.WithBlueprintSignInAudience(bootstrapAudience);
                // Save an explicit audience so a retry without the flag keeps it, as 'setup all --agent-name' does.
                if (blueprintAudienceFlag is not null && resolver != null && !File.Exists(config.FullName))
                    await resolver.WriteBootstrapConfigAsync(setupConfig, config.FullName);
                else
                    await SetupHelpers.PersistBlueprintAudienceOverrideAsync(blueprintAudienceFlag, config.FullName, setupConfig.TenantId, logger);
            }

            // Configure GraphApiService with custom client app ID if available
            // This ensures inheritable permissions operations use the validated custom app
            graphApiService.ConfigureCloudEndpoints(setupConfig);

            // Handle --update-endpoint flag (--m365 is inferred for endpoint operations).
            if (!string.IsNullOrWhiteSpace(updateEndpoint))
            {
                await UpdateEndpointAsync(
                    config.FullName,
                    updateEndpoint,
                    logger,
                    configService,
                    backendConfigurator,
                    platformDetector,
                    correlationId: correlationId,
                    ct: ct);
                return;
            }

            // Run all requirements checks: system checks (PowerShell modules, Frontier Preview)
            // and config checks (Location, ClientApp — includes isFallbackPublicClient auto-fix
            // required for device code auth on macOS/Linux/WSL).
            if (!skipRequirements)
            {
                try
                {
                    var checks = BlueprintSubcommand.GetChecks(authValidator, clientAppValidator);
                    await RequirementsSubcommand.RunChecksOrExitAsync(
                        checks, setupConfig, logger, ct);
                }
                catch (Exception reqEx) when (reqEx is not OperationCanceledException && reqEx is not CleanExitException)
                {
                    logger.LogError("Requirements check failed: {Message}", reqEx.Message);
                    logger.LogDebug(reqEx, "Requirements check exception details");
                    logger.LogInformation("To bypass requirement validation, rerun with --skip-requirements.");
                    ExceptionHandler.ExitWithCleanup(1);
                }
            }

            logger.LogInformation("Starting blueprint setup... (TraceId: {TraceId})", correlationId);

            // On 'setup blueprint' --m365 only tailors the follow-up guidance; it does not register the
            // messaging endpoint. Surface a note when it's passed in isolation so the user isn't misled.
            if (isM365 && !endpointOnly && string.IsNullOrWhiteSpace(updateEndpoint))
            {
                logger.LogInformation(
                    "Note: --m365 does not register the messaging endpoint on 'setup blueprint'. Use 'a365 setup all --m365' to register the messaging endpoint, " +
                    "or 'a365 setup blueprint --endpoint-only' after the blueprint exists.");
            }

            // Handle --endpoint-only flag (--m365 is inferred for endpoint operations).
            if (endpointOnly)
            {
                var endpointResult = await RegisterEndpointAndSyncAsync(
                    config.FullName,
                    logger,
                    configService,
                    backendConfigurator,
                    platformDetector,
                    overrideEndpointUrl: messagingEndpointFlag,
                    correlationId: correlationId,
                    cancellationToken: ct);

                // Non-zero exit when the endpoint did not actually register (not configured, contract
                // mismatch, or other failure) so scripts and CI can detect it.
                if (endpointResult != Models.EndpointRegistrationResult.Created &&
                    endpointResult != Models.EndpointRegistrationResult.AlreadyExists)
                {
                    context.ExitCode = 1;
                }
                return;
            }

            // Normal blueprint creation (with optional endpoint skipping)
            var blueprintCreationResult = await CreateBlueprintImplementationAsync(
                setupConfig,
                config,
                executor,
                authValidator,
                logger,
                false,
                false,
                configService,
                backendConfigurator,
                platformDetector,
                graphApiService,
                blueprintService,
                blueprintLookupService,
                federatedCredentialService,
                skipEndpointRegistration,
                correlationId: correlationId,
                confirmationProvider: confirmationProvider,
                isM365: isM365,
                options: new BlueprintCreationOptions(SignInAudience: blueprintAudienceFlag),
                approvePermissionChanges: approvePermissionChanges,
                isBootstrap: !string.IsNullOrWhiteSpace(agentName)
                );
            if (!blueprintCreationResult.BlueprintCreated ||
                blueprintCreationResult.CustomPermissionsFailed ||
                blueprintCreationResult.GraphInheritablePermissionsFailed ||
                !blueprintCreationResult.GraphPermissionsConfigured ||
                !string.IsNullOrWhiteSpace(blueprintCreationResult.AdminConsentUrl))
            {
                context.ExitCode = 1;
            }

        });

        return command;
    }

    /// <summary>
    /// Validates that mutually exclusive command options are not used together.
    /// </summary>
    /// <returns>True if validation passes, false if conflicting options are detected.</returns>
    internal static bool ValidateMutuallyExclusiveOptions(
        string? updateEndpoint,
        bool endpointOnly,
        bool skipEndpointRegistration,
        ILogger logger)
    {
        var hasUpdateEndpoint = !string.IsNullOrWhiteSpace(updateEndpoint);

        // --update-endpoint cannot be used with --endpoint-only or --no-endpoint
        if (hasUpdateEndpoint)
        {
            if (endpointOnly)
            {
                logger.LogError("Options --update-endpoint and --endpoint-only cannot be used together.");
                logger.LogError("Use --update-endpoint if the endpoint URL needs to be updated, otherwise use --endpoint-only to register a new endpoint.");
                return false;
            }
            if (skipEndpointRegistration)
            {
                logger.LogError("Options --update-endpoint and --no-endpoint cannot be used together.");
                logger.LogError("--update-endpoint updates an endpoint, which conflicts with --no-endpoint.");
                return false;
            }
        }

        // --endpoint-only cannot be used with --no-endpoint
        if (endpointOnly && skipEndpointRegistration)
        {
            logger.LogError("Options --endpoint-only and --no-endpoint cannot be used together.");
            logger.LogError("--endpoint-only registers an endpoint, which conflicts with --no-endpoint.");
            return false;
        }

        return true;
    }

    public static async Task<BlueprintCreationResult> CreateBlueprintImplementationAsync(
        Models.Agent365Config setupConfig,
        FileInfo config,
        CommandExecutor executor,
        AzureAuthValidator authValidator,
        ILogger logger,
        bool skipInfrastructure,
        bool isSetupAll,
        IConfigService configService,
        ITeamsGraphBackendConfigurator backendConfigurator,
        PlatformDetector platformDetector,
        GraphApiService graphApiService,
        AgentBlueprintService blueprintService,
        BlueprintLookupService blueprintLookupService,
        FederatedCredentialService federatedCredentialService,
        bool skipEndpointRegistration = false,
        string? correlationId = null,
        CancellationToken cancellationToken = default,
        BlueprintCreationOptions? options = null,
        Func<Task<string?>>? loginHintResolver = null,
        IConfirmationProvider? confirmationProvider = null,
        bool isM365 = false,
        bool approvePermissionChanges = false,
        bool isBootstrap = false)
    {
        logger.LogInformation("");
        logger.LogInformation("Creating agent blueprint...");

        var generatedConfigPath = Path.Combine(
            config.DirectoryName ?? Environment.CurrentDirectory,
            "a365.generated.config.json");

        // Load existing generated config (for MSI Principal ID)
        JsonObject generatedConfig = new JsonObject();
        string? principalId = null;

        if (File.Exists(generatedConfigPath))
        {
            try
            {
                generatedConfig = JsonNode.Parse(await File.ReadAllTextAsync(generatedConfigPath))?.AsObject() ?? new JsonObject();

                if (generatedConfig.TryGetPropertyValue("managedIdentityPrincipalId", out var existingPrincipalId))
                {
                    principalId = existingPrincipalId?.GetValue<string>();
                    logger.LogDebug("Found existing Managed Identity Principal ID: {Id}", principalId ?? "(none)");
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning("Could not load existing config: {Message}. Starting fresh.", ex.Message);
            }
        }
        else
        {
            logger.LogDebug("No existing configuration found - blueprint will be created without managed identity");
        }

        using var blueprintOuterScope = logger.Indent();

        // Create required services.
        // Pass the caller's logger so consent messages appear in the correct indent scope.
        var cleanLoggerFactory = LoggerFactoryHelper.CreateCleanLoggerFactory();
        var delegatedGraphService = new GraphApiService(
            cleanLoggerFactory.CreateLogger<GraphApiService>(), executor,
            new AuthenticationService(cleanLoggerFactory.CreateLogger<AuthenticationService>()));
        delegatedGraphService.ConfigureCloudEndpoints(setupConfig);
        var delegatedConsentService = new DelegatedConsentService(
            logger, delegatedGraphService);

        // Use DI-provided GraphApiService which already has MicrosoftGraphTokenProvider configured
        var graphService = graphApiService;

        // ========================================================================
        // Phase 2.1: Delegated Consent
        // ========================================================================

        // CRITICAL: Grant AgentApplication.Create permission BEFORE creating blueprint
        // This replaces the PowerShell call to DelegatedAgentApplicationCreateConsent.ps1
        logger.LogDebug("Ensuring AgentApplication.Create permission");

        var consentResult = await EnsureDelegatedConsentWithRetriesAsync(
            delegatedConsentService,
            setupConfig.ClientAppId,
            setupConfig.TenantId,
            logger,
            correlationId: correlationId);

        if (!consentResult)
        {
            logger.LogError("Failed to ensure AgentApplication.Create permission after multiple attempts");
            return new BlueprintCreationResult 
            { 
                BlueprintCreated = false, 
                EndpointRegistered = false, 
                EndpointRegistrationAttempted = false 
            };
        }

        // ========================================================================
        // Phase 2.2: Create Blueprint
        // ========================================================================

        // Validate required config
        if (string.IsNullOrWhiteSpace(setupConfig.AgentBlueprintDisplayName))
        {
            throw new InvalidOperationException("agentBlueprintDisplayName missing in configuration");
        }

        var useManagedIdentity = true;

        var blueprintResult = await CreateAgentBlueprintAsync(
                logger,
                executor,
                graphService,
                blueprintService,
                blueprintLookupService,
                federatedCredentialService,
                setupConfig.TenantId,
                setupConfig.AgentBlueprintDisplayName,
                setupConfig.AgentIdentityDisplayName,
                principalId,
                useManagedIdentity,
                generatedConfig,
                setupConfig,
                configService,
                config,
                cancellationToken,
                options,
                loginHintResolver: loginHintResolver,
                confirmationProvider: confirmationProvider);

        if (!blueprintResult.success)
        {
            return new BlueprintCreationResult
            {
                BlueprintCreated = false,
                EndpointRegistered = false,
                EndpointRegistrationAttempted = false
            };
        }

        var blueprintAppId = blueprintResult.appId;
        var blueprintObjectId = blueprintResult.objectId;
        var blueprintAlreadyExisted = blueprintResult.alreadyExisted;

        logger.LogDebug("Blueprint created: {Name} (Object ID: {ObjectId}, App ID: {AppId})",
            setupConfig.AgentBlueprintDisplayName, blueprintObjectId, blueprintAppId);

        RestoreExistingBlueprintSecret(setupConfig, generatedConfig, blueprintAppId, logger);

        // Update generated config with blueprint details, preserving all existing fields
        generatedConfig["agentBlueprintId"] = blueprintAppId;
        generatedConfig["agentBlueprintObjectId"] = blueprintObjectId;
        generatedConfig["agentBlueprintServicePrincipalObjectId"] = blueprintResult.servicePrincipalId;
        if (generatedConfig["resourceConsents"] == null)
        {
            generatedConfig["resourceConsents"] = new JsonArray();
        }

        // Always write messagingEndpoint to the generated config so it's available
        // for Developer Portal configuration regardless of whether endpoint registration ran.
        var derivedMessagingEndpoint = setupConfig.MessagingEndpoint;
        if (!string.IsNullOrWhiteSpace(derivedMessagingEndpoint))
        {
            generatedConfig["messagingEndpoint"] = derivedMessagingEndpoint;
            setupConfig.BotMessagingEndpoint = derivedMessagingEndpoint;
        }

        if (setupConfig.PermissionBaseline is not null && generatedConfig["permissionBaseline"] is null)
        {
            generatedConfig["permissionBaseline"] = JsonSerializer.SerializeToNode(
                setupConfig.PermissionBaseline,
                new JsonSerializerOptions
                {
                    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
                });
        }

        await FileSecurityHelper.WriteAllTextRestrictedAsync(
            generatedConfigPath,
            generatedConfig.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            logger,
            cancellationToken: cancellationToken);

        // ========================================================================
        // Phase 2.5: Create Client Secret (logging handled by method)
        // ========================================================================

        // Skip secret creation if blueprint already existed and secret is already configured
        bool clientSecretManualActionRequired;
        if (blueprintAlreadyExisted && !string.IsNullOrWhiteSpace(setupConfig.AgentBlueprintClientSecret))
        {
            logger.LogInformation("Validating existing client secret...");
            var isValid = await ValidateClientSecretAsync(
                blueprintAppId!,
                setupConfig.AgentBlueprintClientSecret,
                setupConfig.AgentBlueprintClientSecretProtected,
                setupConfig.TenantId!,
                graphService,
                logger,
                cancellationToken);

            if (isValid)
            {
                logger.LogInformation("Client secret is valid, skipping creation");
                clientSecretManualActionRequired = false;
            }
            else
            {
                logger.LogInformation("Client secret is invalid or expired, creating new secret...");
                var secretCreated = await CreateBlueprintClientSecretAsync(
                    blueprintObjectId!,
                    blueprintAppId!,
                    graphService,
                    setupConfig,
                    configService,
                    logger,
                    generatedConfigPath: generatedConfigPath,
                    loginHintResolver: loginHintResolver);
                clientSecretManualActionRequired = !secretCreated;
            }
        }
        else
        {
            var secretCreated = await CreateBlueprintClientSecretAsync(
                blueprintObjectId!,
                blueprintAppId!,
                graphService,
                setupConfig,
                configService,
                logger,
                generatedConfigPath: generatedConfigPath,
                loginHintResolver: loginHintResolver);
            clientSecretManualActionRequired = !secretCreated;
        }

        blueprintOuterScope.Dispose();
        logger.LogInformation("");
        logger.LogDebug("Generated config saved: {Path}", generatedConfigPath);

        // Endpoint registration is temporarily disabled pending a backend fix.
        // Re-enable by restoring the registration block here and in the --endpoint-only / --update-endpoint
        // paths in CreateCommand. Documentation will be updated when the backend issue is resolved.
        bool endpointRegistered = false;
        bool endpointAlreadyExisted = false;
        string? endpointFailureReason = null;

        // Display verification info — skipped when called from 'setup all' (AllSubcommand shows it at the end)
        if (!isSetupAll)
            await SetupHelpers.DisplayVerificationInfoAsync(config, logger);

        // Reconcile custom blueprint permissions — apply desired and remove stale entries.
        // Always run (even when config is empty) so that permissions removed from config are
        // also removed from Azure AD.
        // (When isSetupAll, AllSubcommand handles this at Step 5 — do not apply twice.)
        var customPermissionsFailed = false;
        if (!isSetupAll)
        {
            var customOk = await PermissionsSubcommand.ConfigureCustomPermissionsAsync(
                config.FullName,
                logger,
                configService,
                executor,
                graphApiService,
                blueprintService,
                setupConfig,
                isSetupAll: false,
                cancellationToken: cancellationToken,
                confirmationProvider: confirmationProvider,
                approvePermissionChanges: approvePermissionChanges,
                isBootstrap: isBootstrap);
            customPermissionsFailed = !customOk;
        }

        if (!isSetupAll)
        {
            // Blueprint-only summary: scopes the shared renderer to the steps this command runs and
            // surfaces the consent-URL / client-secret hand-offs in its Action Required block.
            var summary = new SetupResults
            {
                IsNonDwBlueprintFlow = true,
                IsBlueprintOnlyFlow = true,
                IsM365 = isM365,
                TenantId = setupConfig.TenantId,
                BlueprintCreated = true,
                BlueprintAlreadyExisted = blueprintAlreadyExisted,
                BlueprintId = blueprintResult.appId,
                BlueprintDisplayName = setupConfig.AgentBlueprintDisplayName,
                BlueprintServicePrincipalCreated = !string.IsNullOrWhiteSpace(blueprintResult.servicePrincipalId),
                BatchPermissionsPhase1Completed = true,
                BatchPermissionsPhase2Completed = !blueprintResult.graphInheritablePermissionsFailed,
                TenantWideConsentOutcome = blueprintResult.adminConsentUrl is null
                    ? Models.GrantOutcome.Granted
                    : Models.GrantOutcome.Failed,
                AdminConsentUrl = blueprintResult.adminConsentUrl,
                ClientSecretManualActionRequired = clientSecretManualActionRequired,
                GraphInheritablePermissionsError = blueprintResult.graphInheritablePermissionsError,
                FederatedCredentialError = blueprintResult.ficError,
            };
            SetupHelpers.DisplaySetupSummary(summary, logger, graphApiService.GraphBaseUrl);
        }

        return new BlueprintCreationResult
        {
            BlueprintCreated = true,
            BlueprintAlreadyExisted = blueprintAlreadyExisted,
            ClientSecretManualActionRequired = clientSecretManualActionRequired,
            EndpointRegistered = endpointRegistered,
            EndpointAlreadyExisted = endpointAlreadyExisted,
            EndpointRegistrationAttempted = !skipEndpointRegistration,
            EndpointRegistrationFailureReason = endpointFailureReason,
            GraphPermissionsConfigured = blueprintResult.graphPermissionsConfigured,
            GraphInheritablePermissionsFailed = blueprintResult.graphInheritablePermissionsFailed,
            GraphInheritablePermissionsError = blueprintResult.graphInheritablePermissionsError,
            FederatedCredentialConfigured = blueprintResult.ficConfigured,
            FederatedCredentialError = blueprintResult.ficError,
            AdminConsentUrl = blueprintResult.adminConsentUrl,
            CustomPermissionsFailed = customPermissionsFailed
        };
    }

    internal static void RestoreExistingBlueprintSecret(
        Agent365Config setupConfig,
        JsonObject generatedConfig,
        string? resolvedBlueprintId,
        ILogger logger)
    {
        if (!string.IsNullOrWhiteSpace(setupConfig.AgentBlueprintClientSecret) ||
            string.IsNullOrWhiteSpace(resolvedBlueprintId))
        {
            return;
        }

        var storedBlueprintId = generatedConfig["agentBlueprintId"] is JsonValue blueprintIdNode &&
            blueprintIdNode.TryGetValue<string>(out var blueprintId)
                ? blueprintId
                : null;

        if (!string.Equals(storedBlueprintId, resolvedBlueprintId, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogDebug(
                "Stored blueprint ID does not match the resolved blueprint; the stored client secret will not be reused.");
            return;
        }

        var storedSecret = generatedConfig["agentBlueprintClientSecret"] is JsonValue secretNode &&
            secretNode.TryGetValue<string>(out var secret)
                ? secret
                : null;

        if (string.IsNullOrWhiteSpace(storedSecret))
        {
            return;
        }

        setupConfig.AgentBlueprintClientSecret = storedSecret;
        setupConfig.AgentBlueprintClientSecretProtected =
            (generatedConfig["agentBlueprintClientSecretProtected"] is JsonValue protectedNode &&
             protectedNode.TryGetValue<bool>(out var isProtected) &&
             isProtected)
            || SecretProtectionHelper.IsProtectedEnvelope(storedSecret);
        logger.LogDebug("Loaded the existing blueprint client secret from generated configuration.");
    }

    /// <summary>
    /// Ensures AgentApplication.Create permission with retry logic
    /// </summary>
    public static async Task<bool> EnsureDelegatedConsentWithRetriesAsync(
        DelegatedConsentService delegatedConsentService,
        string clientAppId,
        string tenantId,
        ILogger logger,
        CancellationToken cancellationToken = default,
        string? correlationId = null)
    {
        // Fast fail on invalid config — these are configuration errors, not transient failures.
        // Retrying would waste 35+ seconds with no chance of success.
        if (!Guid.TryParse(clientAppId, out _))
        {
            logger.LogError("Invalid Client App ID format: {AppId}. Configure a valid GUID in a365.config.json.", clientAppId ?? "(null)");
            return false;
        }

        if (!Guid.TryParse(tenantId, out _))
        {
            logger.LogError("Invalid Tenant ID format: {TenantId}. Configure a valid GUID in a365.config.json.", tenantId ?? "(null)");
            return false;
        }

        var retryHelper = new RetryHelper(logger);

        try
        {
            var success = await retryHelper.ExecuteWithRetryAsync(
                async ct =>
                {
                    return await delegatedConsentService.EnsureBlueprintPermissionGrantAsync(
                        clientAppId,
                        tenantId,
                        ct,
                        correlationId: correlationId);
                },
                result => !result,
                maxRetries: 3,
                baseDelaySeconds: 5,
                cancellationToken);

            if (success)
            {
                logger.LogInformation("Successfully ensured delegated application consent");
                return true;
            }

            logger.LogWarning("Consent failed after retries");
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error during delegated consent: {Message}", ex.Message);
            logger.LogError("Common causes:");
            logger.LogError("  1. Insufficient permissions - You need AgentIdentityBlueprint.ReadWrite.All consented on your client app");
            logger.LogError("  2. Not a Global Administrator or similar privileged role");
            logger.LogError("  3. Azure CLI authentication expired - Run 'az login' and retry");
            logger.LogError("  4. Network connectivity issues");
            return false;
        }
    }

    /// <summary>
    /// Points users at the single-tenant option when an Entra app policy blocks the blueprint audience.
    /// </summary>
    internal static void LogSignInAudiencePolicyHint(ILogger logger, string? errorContent, string signInAudience)
    {
        if (string.IsNullOrEmpty(errorContent) ||
            !errorContent.Contains("SignInAudienceNotAllowedAsPerAppPolicy", StringComparison.OrdinalIgnoreCase) ||
            signInAudience == ConfigConstants.BlueprintSignInAudienceSingleTenant)
        {
            return;
        }

        logger.LogError(
            "Your tenant's app management policy does not allow '{SignInAudience}' applications. To create a single-tenant blueprint, set \"agentBlueprintSignInAudience\": \"{SingleTenant}\" in a365.config.json or pass --blueprint-audience {SingleTenant}.",
            signInAudience, ConfigConstants.BlueprintSignInAudienceSingleTenant, ConfigConstants.BlueprintSignInAudienceSingleTenant);
    }

    /// <summary>
    /// Builds the POST /beta/applications body for a new Agent Identity Blueprint; the audience is option, then config, then multi-tenant.
    /// </summary>
    internal static JsonObject BuildBlueprintManifest(
        string displayName,
        BlueprintCreationOptions? options,
        Models.Agent365Config setupConfig,
        string? sponsorUserId,
        string graphBaseUrl)
    {
        var signInAudience = ConfigConstants.ResolveBlueprintSignInAudience(
            options?.SignInAudience, setupConfig.AgentBlueprintSignInAudience);
        var appManifest = new JsonObject
        {
            ["@odata.type"] = "Microsoft.Graph.AgentIdentityBlueprint", // CRITICAL: Required for Agent Blueprint type
            ["displayName"] = displayName,
            ["signInAudience"] = signInAudience,
            ["managerApplications"] = new JsonArray(AuthenticationConstants.A365ManagerAppId) // required to enable manageability for A365
        };

        // Owners must be set at creation; a follow-up owners call fails after an Entra fix.
        // See: https://learn.microsoft.com/en-us/entra/agent-id/identity-platform/create-blueprint?tabs=microsoft-graph-api#create-an-agent-identity-blueprint-1
        if (!string.IsNullOrEmpty(sponsorUserId))
        {
            appManifest["sponsors@odata.bind"] = new JsonArray { $"{graphBaseUrl}/v1.0/users/{sponsorUserId}" };
            appManifest["owners@odata.bind"] = new JsonArray { $"{graphBaseUrl}/v1.0/users/{sponsorUserId}" };
        }

        return appManifest;
    }

    /// <summary>
    /// Creates Agent Blueprint application using Graph API
    /// Implements displayName-first discovery for idempotency: always searches by displayName from a365.config.json (the source of truth).
    /// Cached objectIds are only used for dependent resources (FIC, etc.) after blueprint existence is confirmed.
    /// Returns: (success, appId, objectId, servicePrincipalId, alreadyExisted, graphPermissionsConfigured, graphInheritablePermissionsFailed, graphInheritablePermissionsError, ficConfigured, ficError, adminConsentUrl)
    /// </summary>
    public static async Task<(bool success, string? appId, string? objectId, string? servicePrincipalId, bool alreadyExisted, bool graphPermissionsConfigured, bool graphInheritablePermissionsFailed, string? graphInheritablePermissionsError, bool ficConfigured, string? ficError, string? adminConsentUrl)> CreateAgentBlueprintAsync(
        ILogger logger,
        CommandExecutor executor,
        GraphApiService graphApiService,
        AgentBlueprintService blueprintService,
        BlueprintLookupService blueprintLookupService,
        FederatedCredentialService federatedCredentialService,
        string tenantId,
        string displayName,
        string? agentIdentityDisplayName,
        string? managedIdentityPrincipalId,
        bool useManagedIdentity,
        JsonObject generatedConfig,
        Models.Agent365Config setupConfig,
        IConfigService configService,
        FileInfo configFile,
        CancellationToken ct,
        BlueprintCreationOptions? options = null,
        Func<Task<string?>>? loginHintResolver = null,
        IConfirmationProvider? confirmationProvider = null)
    {
        // ========================================================================
        // Idempotency Check: DisplayName-First Discovery
        // ========================================================================
        // IMPORTANT: a365.config.json is the source of truth for displayName.
        // We always search by displayName first to handle scenarios where the user
        // changes displayName in a365.config.json. Cached objectIds are only used
        // for dependent resources (FIC, etc.) after blueprint is confirmed to exist.

        string? existingObjectId = null;
        string? existingAppId = null;
        string? existingServicePrincipalId = setupConfig.AgentBlueprintServicePrincipalObjectId;
        bool blueprintAlreadyExists = false;
        bool requiresPersistence = false;

        // Always search by displayName from a365.config.json (the master source of truth)
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            logger.LogDebug("Searching for existing blueprint by display name: {DisplayName}...", displayName);
            var lookupResult = await blueprintLookupService.GetApplicationByDisplayNameAsync(
                tenantId,
                displayName,
                preferredObjectId: setupConfig.AgentBlueprintObjectId,
                cancellationToken: ct);

            if (lookupResult.Found)
            {
                logger.LogInformation("Found existing blueprint by display name");
                using (logger.Indent())
                {
                    logger.LogInformation("Blueprint ID: {AppId}", lookupResult.AppId);
                    logger.LogDebug("Object ID: {ObjectId}", lookupResult.ObjectId);
                }

                // Warn only on an explicit request; a default rerun should silently reuse any existing blueprint.
                var explicitAudience = ConfigConstants.NormalizeBlueprintSignInAudience(
                    options?.SignInAudience ?? setupConfig.AgentBlueprintSignInAudience);
                if (explicitAudience is not null &&
                    !string.IsNullOrWhiteSpace(lookupResult.SignInAudience) &&
                    !string.Equals(lookupResult.SignInAudience, explicitAudience, StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogWarning(
                        "Existing blueprint uses sign-in audience '{ExistingAudience}', not the requested '{RequestedAudience}'. Reusing it; the audience only applies when a new blueprint is created.",
                        lookupResult.SignInAudience, explicitAudience);
                }

                existingObjectId = lookupResult.ObjectId;
                existingAppId = lookupResult.AppId;
                blueprintAlreadyExists = true;
                requiresPersistence = lookupResult.RequiresPersistence;
            }
            else if (!string.IsNullOrWhiteSpace(lookupResult.ErrorMessage))
            {
                throw new SetupValidationException(
                    "Could not determine whether the blueprint already exists.",
                    errorDetails: [lookupResult.ErrorMessage],
                    mitigationSteps:
                    [
                        "Confirm the CLI application has Microsoft Graph AgentIdentityBlueprint.ReadWrite.All consent.",
                        "Sign in again, then retry setup."
                    ]);
            }
        }

        // If blueprint exists, verify service principal still exists (cached ID may be stale if SP was deleted externally)
        if (blueprintAlreadyExists && !string.IsNullOrWhiteSpace(existingAppId))
        {
            logger.LogDebug("Looking up service principal for blueprint...");
            var spLookup = await blueprintLookupService.GetServicePrincipalByAppIdAsync(
                tenantId, existingAppId, ct,
                scopes: AuthenticationConstants.RequiredPermissionGrantScopes);

            if (spLookup.Found)
            {
                if (spLookup.ObjectId != existingServicePrincipalId)
                {
                    logger.LogDebug("Service principal ID updated (was: {OldId}, now: {NewId})", existingServicePrincipalId ?? "(none)", spLookup.ObjectId);
                    requiresPersistence = true;
                }
                existingServicePrincipalId = spLookup.ObjectId;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(existingServicePrincipalId))
                    logger.LogDebug("Cached service principal {CachedId} no longer exists — will recreate.", existingServicePrincipalId);
                existingServicePrincipalId = null;
                // SP missing for an existing app — attempt creation so downstream steps have a valid SP.
                logger.LogInformation("Service principal not found for existing blueprint — attempting to create it...");
                var spToken = await graphApiService.GetGraphAccessTokenAsync(tenantId, ct: ct);
                if (!string.IsNullOrWhiteSpace(spToken))
                {
                    using var spHttpClient = Services.Internal.HttpClientFactory.CreateAuthenticatedClient(spToken);
                    var spRetryHelper = new Services.Helpers.RetryHelper(logger);
                    existingServicePrincipalId = await CreateServicePrincipalAsync(
                        existingAppId, spHttpClient, spRetryHelper, logger, graphApiService.GraphBaseUrl, ct);
                    if (!string.IsNullOrWhiteSpace(existingServicePrincipalId))
                    {
                        requiresPersistence = true;
                        // Wait for SP to replicate before OAuth2 grants are attempted.
                        // Directory_ObjectNotFound on oauth2PermissionGrants POST means the SP's
                        // clientId is not yet visible to the grants API replica. Polling GET /servicePrincipals
                        // is insufficient — the object is readable almost immediately, but oauth2PermissionGrants
                        // requires the SP to appear in a different replication index.
                        // Probe oauth2PermissionGrants directly: a 200 (even empty list) means the grants
                        // API can now see the SP's clientId and creation will succeed.
                        //
                        // When the caller lacks DelegatedPermissionGrant.Read.All the GET returns 403
                        // permanently. Detect that and exit the retry loop instead of burning ~8 minutes
                        // on a check that cannot ever succeed for this caller. The subsequent grants
                        // POST will hit its own propagation/consent handling.
                        logger.LogInformation("Waiting for service principal to propagate in directory...");
                        bool spAuthDenied = false;
                        var spPropagated = await spRetryHelper.ExecuteWithRetryAsync(
                            async token =>
                            {
                                if (spAuthDenied) return true;
                                using var checkResp = await spHttpClient.GetAsync(
                                    $"{graphApiService.GraphBaseUrl}/v1.0/oauth2PermissionGrants?$filter=clientId eq '{existingServicePrincipalId}'", token);
                                if (checkResp.StatusCode == System.Net.HttpStatusCode.Forbidden)
                                {
                                    spAuthDenied = true;
                                    return true;
                                }
                                return checkResp.IsSuccessStatusCode;
                            },
                            result => !result,
                            maxRetries: 12,
                            baseDelaySeconds: 5,
                            ct);
                        if (spAuthDenied)
                            logger.LogDebug("Skipping SP propagation verification — caller lacks DelegatedPermissionGrant.Read.All. Subsequent operations will retry on their own if propagation is incomplete.");
                        else if (spPropagated)
                            logger.LogDebug("Service principal propagated and verified");
                        else
                            logger.LogWarning("Service principal propagation check timed out — grants may fail");
                    }
                }
                else
                {
                    logger.LogWarning("Could not acquire Graph token to create missing service principal");
                }
            }

            // Persist objectIds if needed (migration scenario or new discovery)
            if (requiresPersistence)
            {
                logger.LogDebug("Persisting blueprint metadata to config for faster future lookups...");
                setupConfig.AgentBlueprintObjectId = existingObjectId;
                setupConfig.AgentBlueprintServicePrincipalObjectId = existingServicePrincipalId;
                setupConfig.AgentBlueprintId = existingAppId;
                
                await configService.SaveStateAsync(setupConfig);
                logger.LogDebug("Config updated with blueprint identifiers");
            }

            // Blueprint exists - complete configuration (FIC validation + admin consent)
            // Validate required identifiers before proceeding
            if (string.IsNullOrWhiteSpace(existingAppId) || string.IsNullOrWhiteSpace(existingObjectId))
            {
                logger.LogError("Existing blueprint found but required identifiers are missing (AppId: {AppId}, ObjectId: {ObjectId})", 
                    existingAppId, existingObjectId);
                return (false, null, null, null, alreadyExisted: false, graphPermissionsConfigured: false, graphInheritablePermissionsFailed: false, graphInheritablePermissionsError: null, ficConfigured: false, ficError: null, adminConsentUrl: null);
            }

            return await CompleteBlueprintConfigurationAsync(
                logger,
                executor,
                graphApiService,
                blueprintService,
                federatedCredentialService,
                tenantId,
                displayName,
                managedIdentityPrincipalId,
                useManagedIdentity,
                generatedConfig,
                setupConfig,
                existingAppId,
                existingObjectId,
                existingServicePrincipalId,
                alreadyExisted: true,
                ct,
                options,
                confirmationProvider: confirmationProvider);
        }

        // ========================================================================
        // Blueprint Creation: No existing blueprint found
        // ========================================================================
        // The blueprint is the root of every dynamic identifier stored in
        // a365.generated.config.json (agent identity, registration, SP IDs, client secret,
        // resource consents, bot state, infra). Creating a new blueprint orphans every one
        // of those fields by construction. Back up the existing generated config and reset
        // both the on-disk file and the in-memory mirrors (Agent365Config + the JsonObject
        // the caller will write blueprint identifiers into) so nothing downstream acts on
        // stale state.
        var generatedConfigPathForInvalidation = Path.Combine(
            configFile.DirectoryName ?? Environment.CurrentDirectory,
            "a365.generated.config.json");
        var invalidationBackup = await configService.InvalidateGeneratedConfigAsync(
            setupConfig,
            reason: "newblueprint",
            statePath: generatedConfigPathForInvalidation);
        logger.LogDebug(
            "Invalidating generated configuration before creating a new blueprint. Backup: {Backup}",
            invalidationBackup ?? "(no prior file)");
        // Clear the JsonObject the caller will mutate next. SaveStateAsync above has already
        // persisted an empty file; the in-memory JsonObject was loaded earlier in the call
        // chain and must be reset to match, otherwise the subsequent writes (e.g.
        // generatedConfig["agentBlueprintId"] = ...) would re-introduce stale entries.
        var jsonKeysToClear = generatedConfig.Select(kvp => kvp.Key).ToList();
        foreach (var key in jsonKeysToClear)
        {
            generatedConfig.Remove(key);
        }

        try
        {
            logger.LogInformation("Creating blueprint application...");
            using var blueprintAppScope = logger.Indent();

            using GraphServiceClient graphClient = await GetAuthenticatedGraphClientAsync(logger, setupConfig, tenantId, ct);

            // Get current user for sponsors field (mimics PowerShell script behavior)
            string? sponsorUserId = null;
            try
            {
                var me = await graphClient.Me.GetAsync(cancellationToken: ct);
                if (me != null && !string.IsNullOrEmpty(me.Id))
                {
                    sponsorUserId = me.Id;
                    logger.LogInformation("Current user: {DisplayName} <{UPN}>", me.DisplayName, me.UserPrincipalName);
                    logger.LogDebug("Sponsor: {BaseUrl}/v1.0/users/{UserId}", graphApiService.GraphBaseUrl, sponsorUserId);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning("Could not retrieve current user for sponsors field: {Message}", ex.Message);
            }

            var appManifest = BuildBlueprintManifest(displayName, options, setupConfig, sponsorUserId, graphApiService.GraphBaseUrl);
            var signInAudience = appManifest["signInAudience"]!.GetValue<string>();
            logger.LogInformation("Sign-in audience: {SignInAudience} ({AudienceLabel})",
                signInAudience, ConfigConstants.GetBlueprintAudienceLabel(signInAudience));

            var blueprintLoginHint = loginHintResolver != null
                ? await loginHintResolver()
                : await InteractiveGraphAuthService.ResolveAzLoginHintAsync();
            // Explicit scopes — NOT .default. Using .default bundles all consented scopes including
            // AgentIdentityBlueprint.*, which Entra rejects for POST /v1.0/servicePrincipals
            // ("backing application must be in the local tenant").
            // AgentIdentityBlueprintPrincipal.Create is required for POST /v1.0/serviceprincipals/graph.agentIdentityBlueprintPrincipal.
            // AgentIdentityBlueprint.ReadWrite.All is the umbrella for blueprint app operations but does NOT cover
            // blueprint SP creation — that is a separate resource requiring Principal.Create (confirmed Run 1, 2026-05-08).
            logger.LogDebug("Acquiring blueprint httpClient token — scope: AgentIdentityBlueprintPrincipal.Create, loginHint: {LoginHint}", blueprintLoginHint ?? "(none)");
            var graphToken = await AcquireMsalGraphTokenAsync(tenantId, setupConfig.ClientAppId, logger, ct,
                scope: AuthenticationConstants.AgentIdentityBlueprintPrincipalCreateScope,
                loginHint: blueprintLoginHint,
                graphBaseUrl: graphApiService.GraphBaseUrl,
                authorityHost: graphApiService.AuthorityHost);
            if (string.IsNullOrEmpty(graphToken))
            {
                logger.LogError("Failed to extract access token from Graph client");
                return (false, null, null, null, alreadyExisted: false, graphPermissionsConfigured: false, graphInheritablePermissionsFailed: false, graphInheritablePermissionsError: null, ficConfigured: false, ficError: null, adminConsentUrl: null);
            }

            // Create the application using Microsoft Graph SDK
            using var httpClient = HttpClientFactory.CreateAuthenticatedClient(graphToken);
            httpClient.DefaultRequestHeaders.Add("ConsistencyLevel", "eventual");
            httpClient.DefaultRequestHeaders.Add("OData-Version", "4.0"); // Required for @odata.type

            var createAppUrl = $"{graphApiService.GraphBaseUrl}/beta/applications";

            logger.LogInformation("Display Name: {DisplayName}", displayName);
            if (!string.IsNullOrEmpty(sponsorUserId))
            {
                logger.LogInformation("Sponsor and Owner: User ID {UserId}", sponsorUserId);
            }

            var appResponse = await httpClient.PostAsync(
                createAppUrl,
                new StringContent(appManifest.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
                ct);

            if (!appResponse.IsSuccessStatusCode)
            {
                var errorContent = await appResponse.Content.ReadAsStringAsync(ct);

                // If sponsors/owners fields cause error (Bad Request 400), retry selectively.
                // First drop only sponsors — this preserves ownership if sponsors was the sole cause.
                // Only drop owners as a last resort, since losing ownership breaks addPassword for non-admins.
                if (appResponse.StatusCode == System.Net.HttpStatusCode.BadRequest &&
                    !string.IsNullOrEmpty(sponsorUserId))
                {
                    logger.LogWarning("Blueprint creation failed (Bad Request). Error: {Error}. Retrying without sponsors field...", errorContent);
                    appManifest.Remove("sponsors@odata.bind");
                    appResponse.Dispose();

                    appResponse = await httpClient.PostAsync(
                        createAppUrl,
                        new StringContent(appManifest.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
                        ct);

                    if (!appResponse.IsSuccessStatusCode)
                    {
                        errorContent = await appResponse.Content.ReadAsStringAsync(ct);

                        if (appResponse.StatusCode == System.Net.HttpStatusCode.BadRequest)
                        {
                            logger.LogWarning("Blueprint creation without sponsors also failed (Bad Request). Error: {Error}. Retrying without owners field...", errorContent);
                            appManifest.Remove("owners@odata.bind");
                            appResponse.Dispose();

                            appResponse = await httpClient.PostAsync(
                                createAppUrl,
                                new StringContent(appManifest.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
                                ct);

                            if (!appResponse.IsSuccessStatusCode)
                            {
                                errorContent = await appResponse.Content.ReadAsStringAsync(ct);
                                logger.LogError("Failed to create application (all fallbacks exhausted): {Status} - {Error}", appResponse.StatusCode, errorContent);
                                LogSignInAudiencePolicyHint(logger, errorContent, signInAudience);
                                appResponse.Dispose();
                                return (false, null, null, null, alreadyExisted: false, graphPermissionsConfigured: false, graphInheritablePermissionsFailed: false, graphInheritablePermissionsError: null, ficConfigured: false, ficError: null, adminConsentUrl: null);
                            }

                            logger.LogWarning("Agent Blueprint created without owner assignment. Client secret creation may fail — ensure you have Application Administrator role or the blueprint owner is set correctly.");
                        }
                        else
                        {
                            logger.LogError("Failed to create application (fallback): {Status} - {Error}", appResponse.StatusCode, errorContent);
                            LogSignInAudiencePolicyHint(logger, errorContent, signInAudience);
                            appResponse.Dispose();
                            return (false, null, null, null, alreadyExisted: false, graphPermissionsConfigured: false, graphInheritablePermissionsFailed: false, graphInheritablePermissionsError: null, ficConfigured: false, ficError: null, adminConsentUrl: null);
                        }
                    }
                }
                else
                {
                    logger.LogError("Failed to create application: {Status} - {Error}", appResponse.StatusCode, errorContent);
                    LogSignInAudiencePolicyHint(logger, errorContent, signInAudience);
                    appResponse.Dispose();
                    return (false, null, null, null, alreadyExisted: false, graphPermissionsConfigured: false, graphInheritablePermissionsFailed: false, graphInheritablePermissionsError: null, ficConfigured: false, ficError: null, adminConsentUrl: null);
                }
            }

            var appJson = await appResponse.Content.ReadAsStringAsync(ct);
            appResponse.Dispose();
            var app = JsonNode.Parse(appJson)!.AsObject();
            var appId = app["appId"]!.GetValue<string>();
            var objectId = app["id"]!.GetValue<string>();

            blueprintAppScope.Dispose();
            logger.LogInformation("Blueprint application created successfully");
            using (logger.Indent())
            {
                logger.LogInformation("Blueprint ID: {AppId}", appId);
                logger.LogDebug("Object ID: {ObjectId}", objectId);
            }

            // Wait for application propagation using RetryHelper
            var retryHelper = new RetryHelper(logger);
            logger.LogInformation("Waiting for application to propagate in directory...");
            var appAvailable = await retryHelper.ExecuteWithRetryAsync(
                async ct =>
                {
                    var checkResp = await httpClient.GetAsync($"{graphApiService.GraphBaseUrl}/v1.0/applications/{objectId}", ct);
                    return checkResp.IsSuccessStatusCode;
                },
                result => !result,
                maxRetries: 10,
                baseDelaySeconds: 5,
                ct);

            if (!appAvailable)
            {
                logger.LogError("Application object not available after creation and retries. Aborting setup.");
                return (false, null, null, null, alreadyExisted: false, graphPermissionsConfigured: false, graphInheritablePermissionsFailed: false, graphInheritablePermissionsError: null, ficConfigured: false, ficError: null, adminConsentUrl: null);
            }
            
            logger.LogDebug("Application object verified in directory");

            // Update application with identifier URI and expose the access_agent_as_user scope
            // so callers can acquire tokens scoped to this blueprint via the OBO flow.
            var identifierUri = $"api://{appId}";
            var patchAppUrl = $"{graphApiService.GraphBaseUrl}/v1.0/applications/{objectId}";
            var patchBody = new JsonObject
            {
                ["identifierUris"] = new JsonArray { identifierUri },
                ["api"] = new JsonObject
                {
                    ["oauth2PermissionScopes"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["adminConsentDescription"] = "Allow the agent to act on behalf of the signed-in user.",
                            ["adminConsentDisplayName"] = "Access agent on behalf of user",
                            ["id"] = Guid.NewGuid().ToString(),
                            ["isEnabled"] = true,
                            ["type"] = "User",
                            ["value"] = Constants.ConfigConstants.BlueprintOboScope
                        }
                    }
                }
            };

            // PATCH /v1.0/applications/{id} for newly created blueprint apps frequently returns
            // 404 Request_ResourceNotFound for several seconds after creation, even after the GET
            // propagation check above succeeds — the write replica lags the read replica. Retry
            // with backoff until the write replica catches up, otherwise we silently leave the
            // blueprint without an identifier URI or the OBO scope.
            var patchBodyJson = patchBody.ToJsonString();
            var patchSucceeded = false;
            string? lastPatchError = null;
            await retryHelper.ExecuteWithRetryAsync(
                async innerCt =>
                {
                    using var patchContent = new StringContent(patchBodyJson, System.Text.Encoding.UTF8, "application/json");
                    using var patchResponse = await httpClient.PatchAsync(patchAppUrl, patchContent, innerCt);
                    if (patchResponse.IsSuccessStatusCode)
                    {
                        patchSucceeded = true;
                        lastPatchError = null;
                        return true;
                    }
                    lastPatchError = await patchResponse.Content.ReadAsStringAsync(innerCt);

                    // Only the read-replica-lag race is worth retrying: HTTP 404 with
                    // Request_ResourceNotFound after a freshly created application. Any other
                    // failure (400 invalid body, 403 missing permission, 5xx server error) is
                    // unlikely to clear on its own and should fall through to the post-loop
                    // SetupValidationException so the user sees the real error immediately
                    // instead of waiting 10 * 3s of pointless retries.
                    var isReplicaLag = patchResponse.StatusCode == System.Net.HttpStatusCode.NotFound
                        && lastPatchError != null
                        && lastPatchError.Contains("Request_ResourceNotFound", StringComparison.Ordinal);
                    if (isReplicaLag)
                    {
                        logger.LogDebug("Identifier URI / scope PATCH attempt failed (404 Request_ResourceNotFound); waiting for write replica to catch up...");
                        return false;
                    }

                    logger.LogDebug(
                        "Identifier URI / scope PATCH failed with non-retryable status {Status}; aborting retry loop.",
                        (int)patchResponse.StatusCode);
                    // Returning a non-default success token signals 'don't retry'. The post-loop
                    // 'if (!patchSucceeded)' branch will throw with lastPatchError.
                    return true;
                },
                result => !result,
                maxRetries: 10,
                baseDelaySeconds: 3,
                ct);

            if (patchSucceeded)
            {
                logger.LogDebug("Identifier URI set to {Uri}; {Scope} scope added", identifierUri, Constants.ConfigConstants.BlueprintOboScope);
            }
            else
            {
                // Blueprint without an identifier URI cannot perform on-behalf-of token exchange,
                // so the agent will fail at runtime. Surface this as a hard error with a clear
                // remediation step rather than continuing setup silently. The blueprint app object
                // already exists, so re-running the setup command will retry the PATCH against a
                // (by now) caught-up write replica.
                logger.LogError("Identifier URI / scope update did not complete after retries: {Error}", lastPatchError);
                throw new Exceptions.SetupValidationException(
                    issueDescription: $"Blueprint application '{appId}' was created but the identifier URI / OBO scope PATCH did not complete after retries. The blueprint is incomplete and OBO token exchange will fail.",
                    mitigationSteps: new List<string>
                    {
                        "Re-run: a365 setup blueprint --agent-name <name>",
                        "If the failure repeats, wait a few minutes for Entra replication to settle and try again."
                    });
            }

            // Create service principal
            // Retry on 400 NoBackingApplicationObject: Agent Blueprint apps may not yet be indexed
            // by appId in all Graph API replicas even after the application object is visible by
            // objectId. Retry with backoff until the appId index is replicated.
            logger.LogInformation("");
            logger.LogInformation("Creating blueprint service principal...");
            string? servicePrincipalId = await CreateServicePrincipalAsync(
                appId, httpClient, retryHelper, logger, graphApiService.GraphBaseUrl, ct);
            if (string.IsNullOrWhiteSpace(servicePrincipalId))
            {
                logger.LogError("Service principal creation failed after retries");
            }
            else
            {
                using (logger.Indent())
                    logger.LogInformation("Blueprint service principal ID: {SpId}", servicePrincipalId);
            }

            // Wait for service principal propagation using RetryHelper
            if (!string.IsNullOrWhiteSpace(servicePrincipalId))
            {
                logger.LogDebug("Verifying blueprint service principal...");
                // Probe oauth2PermissionGrants for the new SP — a 200 (even empty list) confirms
                // the grants API replica has seen the SP and grants creation will succeed.
                //
                // When the caller lacks DelegatedPermissionGrant.Read.All the GET returns 403
                // permanently. Detect that via GraphGetWithResponseAsync and exit the retry loop
                // instead of burning ~8 minutes on a check that cannot succeed for this caller.
                // Subsequent grants ops handle their own consistency.
                bool propagationAuthDenied = false;
                var spPropagated = await retryHelper.ExecuteWithRetryAsync(
                    async ct =>
                    {
                        if (propagationAuthDenied) return true;
                        var resp = await graphApiService.GraphGetWithResponseAsync(
                            setupConfig.TenantId!,
                            $"/v1.0/oauth2PermissionGrants?$filter=clientId eq '{servicePrincipalId}'",
                            scopes: AuthenticationConstants.RequiredPermissionGrantScopes,
                            ct: ct);
                        try
                        {
                            if (resp.StatusCode == 403)
                            {
                                propagationAuthDenied = true;
                                return true;
                            }
                            return resp.IsSuccess;
                        }
                        finally
                        {
                            resp.Json?.Dispose();
                        }
                    },
                    result => !result,
                    maxRetries: 12,
                    baseDelaySeconds: 5,
                    ct);

                if (propagationAuthDenied)
                {
                    logger.LogDebug("Skipping SP propagation verification — caller lacks DelegatedPermissionGrant.Read.All. Subsequent operations will retry on their own if propagation is incomplete.");
                }
                else if (spPropagated)
                {
                    logger.LogDebug("Service principal verified in directory");
                }
                else
                {
                    logger.LogWarning("Service principal not fully propagated after retries. This may cause issues with federated credentials.");
                }
            }

            // Store blueprint identifiers in config object (will be persisted after secret creation)
            setupConfig.AgentBlueprintObjectId = objectId;
            setupConfig.AgentBlueprintServicePrincipalObjectId = servicePrincipalId;
            setupConfig.AgentBlueprintId = appId;

            logger.LogDebug("Blueprint identifiers staged for persistence: ObjectId={ObjectId}, SPObjectId={SPObjectId}, AppId={AppId}",
                objectId, servicePrincipalId, appId);

            // Complete configuration (FIC validation + admin consent)
            return await CompleteBlueprintConfigurationAsync(
                logger,
                executor,
                graphApiService,
                blueprintService,
                federatedCredentialService,
                tenantId,
                displayName,
                managedIdentityPrincipalId,
                useManagedIdentity,
                generatedConfig,
                setupConfig,
                appId,
                objectId,
                servicePrincipalId,
                alreadyExisted: false,
                ct,
                options,
                ownerSetAtCreation: !string.IsNullOrEmpty(sponsorUserId),
                confirmationProvider: confirmationProvider);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Blueprint creation failed: {Message}", ex.Message);
            return (false, null, null, null, alreadyExisted: false, graphPermissionsConfigured: false, graphInheritablePermissionsFailed: false, graphInheritablePermissionsError: null, ficConfigured: false, ficError: null, adminConsentUrl: null);
        }
    }

    /// <summary>
    /// Creates a service principal for the given appId, retrying on replication lag (400/403).
    /// Returns the SP object ID on success, or null on failure.
    /// </summary>
    private static async Task<string?> CreateServicePrincipalAsync(
        string appId,
        HttpClient httpClient,
        Services.Helpers.RetryHelper retryHelper,
        ILogger logger,
        string graphBaseUrl,
        CancellationToken ct)
    {
        var createSpUrl = $"{graphBaseUrl}/v1.0/serviceprincipals/graph.agentIdentityBlueprintPrincipal";
        var spManifestJson = new JsonObject { ["appId"] = appId }.ToJsonString();
        int forbiddenRetries = 0;
        const int maxForbiddenRetries = 3;

        using var spResponse = await retryHelper.ExecuteWithRetryAsync(
            async token => await httpClient.PostAsync(
                createSpUrl,
                new StringContent(spManifestJson, System.Text.Encoding.UTF8, "application/json"),
                token),
            async (response, token) =>
            {
                if (response.IsSuccessStatusCode) return false;
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest)
                {
                    logger.LogDebug("SP creation returned 400 (Entra appId index not yet replicated) — retrying...");
                    return true;
                }
                if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    await response.Content.LoadIntoBufferAsync();
                    var body = await response.Content.ReadAsStringAsync(token);
                    if (body.Contains("Authorization_RequestDenied", StringComparison.OrdinalIgnoreCase)
                        && body.Contains("backing application", StringComparison.OrdinalIgnoreCase)
                        && forbiddenRetries < maxForbiddenRetries)
                    {
                        forbiddenRetries++;
                        logger.LogDebug("SP creation returned 403 (owner propagation lag, attempt {Attempt}/{Max}) — retrying...", forbiddenRetries, maxForbiddenRetries);
                        return true;
                    }
                }
                return false;
            },
            maxRetries: 10,
            baseDelaySeconds: 8,
            cancellationToken: ct);

        if (spResponse.IsSuccessStatusCode)
        {
            var spJson = await spResponse.Content.ReadAsStringAsync(ct);
            var sp = JsonNode.Parse(spJson)!.AsObject();
            var spId = sp["id"]!.GetValue<string>();
            logger.LogDebug("Service principal created: {SpId}", spId);
            return spId;
        }

        var spError = await spResponse.Content.ReadAsStringAsync(ct);
        logger.LogError("Service principal creation failed after retries: {StatusCode} — {Error}", (int)spResponse.StatusCode, spError);
        return null;
    }

    /// <summary>
    /// Completes blueprint configuration by validating/creating federated credentials and requesting admin consent.
    /// Called by both existing blueprint and new blueprint paths to ensure consistent configuration.
    /// </summary>
    private static async Task<(bool success, string? appId, string? objectId, string? servicePrincipalId, bool alreadyExisted, bool graphPermissionsConfigured, bool graphInheritablePermissionsFailed, string? graphInheritablePermissionsError, bool ficConfigured, string? ficError, string? adminConsentUrl)> CompleteBlueprintConfigurationAsync(
        ILogger logger,
        CommandExecutor executor,
        GraphApiService graphApiService,
        AgentBlueprintService blueprintService,
        FederatedCredentialService federatedCredentialService,
        string tenantId,
        string displayName,
        string? managedIdentityPrincipalId,
        bool useManagedIdentity,
        JsonObject generatedConfig,
        Models.Agent365Config setupConfig,
        string appId,
        string objectId,
        string? servicePrincipalId,
        bool alreadyExisted,
        CancellationToken ct,
        BlueprintCreationOptions? options = null,
        bool ownerSetAtCreation = false,
        IConfirmationProvider? confirmationProvider = null)
    {
        // ========================================================================
        // Application Owner Validation
        // ========================================================================

        // Owner assignment is handled during blueprint creation via owners@odata.bind
        // NOTE: The 2-call pattern (POST blueprint, then POST owner) will fail due to Entra bug fix
        //       For existing blueprints, owners must be manually managed via Azure Portal or Graph API
        //       We cannot add owners after blueprint creation

        if (!alreadyExisted)
        {
            if (ownerSetAtCreation)
            {
                // owners@odata.bind was included in the creation payload and creation returned 201.
                // Trust the response — skip post-creation verification.
                // Agent Blueprint owner endpoints reject tokens that include Directory.AccessAsUser.All
                // (bundled with Application.ReadWrite.All delegated), making any GET/POST to owners/$ref
                // unreliable. The 201 from creation is authoritative.
                logger.LogDebug("Owner set at creation via owners@odata.bind — skipping post-creation verification");
            }
            else
            {
            // owners@odata.bind was not set at creation (current user could not be resolved).
            // Attempt owner assignment as a fallback.
            logger.LogDebug("Validating blueprint owner assignment...");
            var isOwner = await graphApiService.IsApplicationOwnerAsync(
                tenantId,
                objectId,
                userObjectId: null,
                ct,
                scopes: AuthenticationConstants.BlueprintOperationScopes);

            if (isOwner == true)
            {
                logger.LogDebug("Current user is confirmed as blueprint owner");
            }
            else
            {
                logger.LogWarning("Current user is NOT set as blueprint owner — this may have occurred if the owners@odata.bind field was rejected during creation");
                logger.LogInformation("Attempting to assign current user as blueprint owner...");

                // Retrieve the current user's object ID, then POST to owners/$ref
                var meDoc = await graphApiService.GraphGetAsync(tenantId, "/v1.0/me?$select=id", ct);
                var currentUserObjectId = meDoc?.RootElement.TryGetProperty("id", out var idEl) == true
                    ? idEl.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(currentUserObjectId))
                {
                    logger.LogError("Could not retrieve current user ID — cannot assign blueprint owner");
                }
                else
                {
                    var ownerPayload = new Dictionary<string, string>
                    {
                        ["@odata.id"] = $"{graphApiService.GraphBaseUrl}/v1.0/users/{currentUserObjectId}"
                    };

                    var ownerResponse = await graphApiService.GraphPostWithResponseAsync(
                        tenantId,
                        $"/v1.0/applications/{objectId}/owners/$ref",
                        ownerPayload,
                        ct);

                    if (ownerResponse.IsSuccess)
                    {
                        logger.LogInformation("Owner assignment succeeded — current user is now a blueprint owner");
                    }
                    else
                    {
                        logger.LogError("Failed to assign current user as blueprint owner: {Status} {Reason}", ownerResponse.StatusCode, ownerResponse.ReasonPhrase);
                        logger.LogError("Owner assignment error detail: {Body}", ownerResponse.Body);
                        logger.LogWarning("Without owner permissions, federated credential creation will fail for this blueprint");
                        logger.LogWarning("You may need to manually add yourself as owner via Azure Portal:");
                        logger.LogWarning("  1. Go to Azure Portal -> Entra ID -> App registrations");
                        logger.LogWarning("  2. Find application: {DisplayName}", displayName);
                        logger.LogWarning("  3. Navigate to Owners blade and add yourself");
                    }
                }
            }
            } // end else (sponsorUserId was null at creation)
        }
        else
        {
            logger.LogDebug("Skipping owner validation for existing blueprint (owners@odata.bind not applied to existing blueprints)");
        }

        // ========================================================================
        // OBO Scope Reconciliation
        // Ensure the blueprint exposes access_agent_as_user. Idempotent — skipped
        // when the scope is already present. Runs for both new and existing blueprints
        // so that re-runs of setup patch blueprints created before this feature.
        // ========================================================================
        await EnsureOboScopeAsync(graphApiService, tenantId, objectId, logger, ct);

        // ========================================================================
        // Federated Identity Credential Validation/Creation
        // ========================================================================

        // Create Federated Identity Credential ONLY when MSI is relevant (if managed identity provided)
        bool ficConfigured = false;
        string? ficError = null;

        if (useManagedIdentity && !string.IsNullOrWhiteSpace(managedIdentityPrincipalId))
        {
            logger.LogInformation("Configuring Federated Identity Credential for Managed Identity...");
            // Federated credential names are scoped to the application and only need to be unique per app.
            // Use a readable name based on the display name, with whitespace removed and "-MSI" suffix.
            var credentialName = $"{displayName.Replace(" ", "")}-MSI";

            // Create FIC with retry logic - handles both new and existing blueprints
            // The create API returns 409 Conflict if the FIC already exists, which we treat as success
            var retryHelper = new RetryHelper(logger);
            FederatedCredentialCreateResult? ficCreateResult = null;

            await retryHelper.ExecuteWithRetryAsync(
                async ct =>
                {
                    ficCreateResult = await federatedCredentialService.CreateFederatedCredentialAsync(
                        tenantId,
                        objectId,
                        credentialName,
                        $"{graphApiService.AuthorityHost}/{tenantId}/v2.0",
                        managedIdentityPrincipalId,
                        new List<string> { "api://AzureADTokenExchange" },
                        ct);

                    // Return true if successful or already exists
                    // Return false with ShouldRetry=true only for transient errors (e.g. HTTP 404 propagation delay)
                    return ficCreateResult.Success || ficCreateResult.AlreadyExisted;
                },
                result => !result && (ficCreateResult?.ShouldRetry ?? false), // Only retry on transient failures
                maxRetries: 10,
                baseDelaySeconds: 3,
                ct);

            ficConfigured = (ficCreateResult?.Success ?? false) || (ficCreateResult?.AlreadyExisted ?? false);

            if (ficCreateResult?.AlreadyExisted ?? false)
            {
                logger.LogInformation("Federated Identity Credential already configured");
            }
            else if (ficCreateResult?.Success ?? false)
            {
                logger.LogInformation("Federated Identity Credential created successfully");
            }
            else
            {
                ficError = ficCreateResult?.ErrorMessage
                    ?? "Federated Identity Credential creation failed";
                logger.LogWarning("[WARN] Federated Identity Credential creation failed - you may need to create it manually in Entra ID");
                logger.LogWarning("  Ensure the client app has 'AgentIdentityBlueprint.ReadWrite.All' permission consented.");
            }
        }
        else if (!useManagedIdentity)
        {
            logger.LogDebug("Skipping Federated Identity Credential creation (external hosting / no MSI configured)");
        }
        else
        {
            logger.LogDebug("Skipping Federated Identity Credential creation (no MSI Principal ID provided)");
        }

        // ========================================================================
        // Admin Consent
        // ========================================================================
        
        var (consentSuccess, consentUrlGraph, graphInheritablePermissionsConfigured, graphInheritablePermissionsError) = await EnsureAdminConsentAsync(
            logger,
            executor,
            graphApiService,
            blueprintService,
            tenantId,
            appId,
            servicePrincipalId,
            setupConfig,
            ct,
            deferConsent: options?.DeferConsent ?? false,
            confirmationProvider: confirmationProvider);

        // Add Graph API consent to the resource consents collection
        var applicationScopes = GetApplicationScopes(setupConfig, logger);
        var resourceConsents = new JsonArray();
        resourceConsents.Add(new JsonObject
        {
            ["resourceName"] = "Microsoft Graph",
            ["resourceAppId"] = AuthenticationConstants.MicrosoftGraphResourceAppId,
            ["consentUrl"] = consentUrlGraph,
            ["consentGranted"] = consentSuccess,
            ["consentTimestamp"] = consentSuccess ? DateTime.UtcNow.ToString("O") : null,
            ["scopes"] = new JsonArray(applicationScopes.Select(s => JsonValue.Create(s)).ToArray())
        });

        generatedConfig["resourceConsents"] = resourceConsents;

        // Caller-side fallback warning removed — the inner consent function now emits a single
        // self-contained message (with URL) in every failure path. Keeping it here would print
        // the same URL a second time.

        // Track Graph permissions status - this is critical for agent token exchange
        bool graphPermissionsFailed = !graphInheritablePermissionsConfigured;
        string? adminConsentUrl = !consentSuccess ? consentUrlGraph : null;
        return (true, appId, objectId, servicePrincipalId, alreadyExisted, consentSuccess, graphPermissionsFailed, graphInheritablePermissionsError, ficConfigured, ficError, adminConsentUrl);
    }

    /// <summary>
    /// Ensures the blueprint application exposes the <see cref="ConfigConstants.BlueprintOboScope"/>
    /// delegated scope. Idempotent — no-op when the scope already exists.
    /// Preserves any other scopes already configured on the application.
    /// </summary>
    private static async Task EnsureOboScopeAsync(
        GraphApiService graphApiService,
        string tenantId,
        string objectId,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            using var appDoc = await graphApiService.GraphGetAsync(
                tenantId, $"/v1.0/applications/{objectId}?$select=api", ct,
                scopes: AuthenticationConstants.BlueprintOperationScopes);

            var existingScopes = new JsonArray();

            if (appDoc != null &&
                appDoc.RootElement.TryGetProperty("api", out var apiProp) &&
                apiProp.TryGetProperty("oauth2PermissionScopes", out var scopesEl))
            {
                foreach (var scope in scopesEl.EnumerateArray())
                {
                    if (scope.TryGetProperty("value", out var val) &&
                        string.Equals(val.GetString(), ConfigConstants.BlueprintOboScope, StringComparison.OrdinalIgnoreCase))
                    {
                        logger.LogDebug("Blueprint already has {Scope} scope — skipping", ConfigConstants.BlueprintOboScope);
                        return;
                    }

                    // Preserve existing scope in the PATCH body so we don't overwrite it.
                    existingScopes.Add(JsonNode.Parse(scope.GetRawText()));
                }
            }

            logger.LogInformation("Adding {Scope} scope to blueprint...", ConfigConstants.BlueprintOboScope);

            existingScopes.Add(new JsonObject
            {
                ["adminConsentDescription"] = "Allow the agent to act on behalf of the signed-in user.",
                ["adminConsentDisplayName"] = "Access agent on behalf of user",
                ["id"] = Guid.NewGuid().ToString(),
                ["isEnabled"] = true,
                ["type"] = "User",
                ["value"] = ConfigConstants.BlueprintOboScope
            });

            var patch = new JsonObject
            {
                ["api"] = new JsonObject
                {
                    ["oauth2PermissionScopes"] = existingScopes
                }
            };

            // Retry on transient PATCH failure: write replica may lag the read replica for newly
            // created blueprint apps. See note in BlueprintSubcommand.CreateBlueprintAsync.
            var retryHelper = new RetryHelper(logger);
            var patched = await retryHelper.ExecuteWithRetryAsync(
                async innerCt => await graphApiService.GraphPatchAsync(
                    tenantId, $"/v1.0/applications/{objectId}", patch, innerCt,
                    scopes: AuthenticationConstants.BlueprintOperationScopes),
                result => !result,
                maxRetries: 2,
                baseDelaySeconds: 2,
                ct);

            if (patched)
                logger.LogInformation("{Scope} scope added to blueprint", ConfigConstants.BlueprintOboScope);
            else
                logger.LogWarning(
                    "Could not add {Scope} scope to blueprint. Add it manually: " +
                    "Entra portal > App registrations > Expose an API.",
                    ConfigConstants.BlueprintOboScope);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("OBO scope reconciliation failed (non-fatal): {Message}", ex.Message);
        }
    }

    /// <summary>
    /// Gets application scopes from config with fallback to defaults.
    /// </summary>
    private static List<string> GetApplicationScopes(Models.Agent365Config setupConfig, ILogger logger)
    {
        var applicationScopes = new List<string>();

        var appScopesFromConfig = setupConfig.AgentApplicationScopes;
        if (appScopesFromConfig != null && appScopesFromConfig.Count > 0)
        {
            logger.LogDebug("  Found 'agentApplicationScopes' in typed config");
            applicationScopes.AddRange(appScopesFromConfig);
        }
        else
        {
            logger.LogDebug("  'agentApplicationScopes' not found in config, using hardcoded defaults");
            applicationScopes.AddRange(ConfigConstants.DefaultAgentApplicationScopes);
        }

        // Final fallback (should not happen with proper defaults)
        if (applicationScopes.Count == 0)
        {
            logger.LogWarning("No application scopes available, falling back to User.Read");
            applicationScopes.Add("User.Read");
        }

        return applicationScopes;
    }

    /// <summary>
    /// Ensures admin consent and Graph inheritable permissions for the blueprint by delegating to
    /// <see cref="BatchPermissionsOrchestrator.ConfigureAllPermissionsAsync"/> (the engine <c>setup all</c>
    /// uses) with a Graph-only spec. Inheritable permissions are configured independently of the OAuth2
    /// grant, a failed grant is non-fatal, and a consent URL is returned for non-admins to hand off.
    /// Returns: (consentSuccess, consentUrl, graphInheritablePermissionsConfigured, graphInheritablePermissionsError)
    /// </summary>
    /// <remarks>Internal (not private) so the delegation can be unit tested directly.</remarks>
    internal static async Task<(bool consentSuccess, string consentUrl, bool graphInheritablePermissionsConfigured, string? graphInheritablePermissionsError)> EnsureAdminConsentAsync(
        ILogger logger,
        CommandExecutor executor,
        GraphApiService graphApiService,
        AgentBlueprintService blueprintService,
        string tenantId,
        string appId,
        string? servicePrincipalId,
        Models.Agent365Config setupConfig,
        CancellationToken ct,
        bool deferConsent = false,
        IConfirmationProvider? confirmationProvider = null)
    {
        // When called from AllSubcommand via DeferConsent: true, skip consent and Graph
        // inheritable permissions entirely. The batch orchestrator handles both as Phase 3
        // (and Phase 2 via the Graph spec). Return a neutral result: consent not done yet
        // (false), no URL from this step (empty string), inheritable permissions not failed
        // (true so AllSubcommand does not add a spurious warning in Step 2).
        if (deferConsent)
        {
            logger.LogDebug("Admin consent deferred to batch orchestrator — skipping in blueprint step.");
            return (consentSuccess: false, consentUrl: string.Empty,
                    graphInheritablePermissionsConfigured: true, graphInheritablePermissionsError: null);
        }

        var applicationScopes = GetApplicationScopes(setupConfig, logger);
        setupConfig.AgentBlueprintId = appId;

        // Graph-only spec — MCP/Bot/Power Platform remain the separate 'a365 setup permissions' steps.
        var graphSpec = new ResourcePermissionSpec(
            AuthenticationConstants.MicrosoftGraphResourceAppId,
            "Microsoft Graph",
            applicationScopes.ToArray(),
            SetInheritable: true);

        // Build the reference/handoff URL up front so it is available even if the orchestrator throws.
        var consentUrlGraph = SetupHelpers.BuildAdminConsentUrl(
            tenantId, appId,
            applicationScopes.Select(s => $"{graphApiService.GraphBaseUrl}/{s}"),
            graphApiService.AuthorityHost);

        bool consentSuccess;
        bool inheritedConfigured;
        try
        {
            var (_, configured, consentGranted, consentHandoffUrl) =
                await BatchPermissionsOrchestrator.ConfigureAllPermissionsAsync(
                    graph: graphApiService,
                    blueprintService: blueprintService,
                    config: setupConfig,
                    blueprintAppId: appId,
                    tenantId: tenantId,
                    specs: new[] { graphSpec },
                    logger: logger,
                    setupResults: null,
                    ct: ct,
                    knownBlueprintSpObjectId: servicePrincipalId,
                    confirmationProvider: confirmationProvider,
                    commandExecutor: executor);

            inheritedConfigured = configured;
            // consentHandoffUrl is non-null only when consent could not be verified (e.g. non-admin) —
            // prefer it. consentSuccess maps to the orchestrator's "url == null ⇒ verified" contract.
            if (consentHandoffUrl is not null)
                consentUrlGraph = consentHandoffUrl;
            consentSuccess = consentGranted && consentHandoffUrl is null;
        }
        catch (OperationCanceledException)
        {
            throw; // Ctrl+C must abort, not be swallowed.
        }
        catch (Exception ex)
        {
            // Non-fatal: a consent/permissions failure must not abort blueprint creation. AllSubcommand
            // wraps this same orchestrator call for the same reason; the standalone path must too.
            logger.LogWarning("Failed to configure Microsoft Graph consent / inheritable permissions: {Message}", ex.Message);
            return (consentSuccess: false, consentUrl: consentUrlGraph,
                    graphInheritablePermissionsConfigured: false, graphInheritablePermissionsError: ex.Message);
        }

        // The consent-URL hand-off for non-admins is surfaced in the setup summary's Action Required block.
        var graphInheritablePermissionsError = inheritedConfigured
            ? null
            : "Inheritable permissions for Microsoft Graph were not configured. Ensure you have the Agent ID Administrator (or Global Administrator) role, then re-run 'a365 setup blueprint'.";

        return (consentSuccess, consentUrlGraph, inheritedConfigured, graphInheritablePermissionsError);
    }

    /// <summary>
    /// Acquires a Microsoft Graph access token using MSAL interactive authentication
    /// (WAM on Windows, browser-based flow on other platforms).
    /// Pass a specific scope (e.g. AgentIdentityBlueprint.ReadWrite.All) to avoid bundling
    /// Application.ReadWrite.All and the Directory.AccessAsUser.All scope it carries, which is
    /// rejected by the Agent Blueprint API. Defaults to .default (all consented permissions).
    /// Pass loginHint so WAM targets the az-logged-in user rather than the OS default account.
    /// </summary>
    private static async Task<string?> AcquireMsalGraphTokenAsync(
        string tenantId, string clientAppId, ILogger logger, CancellationToken ct = default,
        string? scope = null, string? loginHint = null, string[]? additionalScopes = null,
        string? graphBaseUrl = null, string? authorityHost = null)
    {
        // Guard: MSAL will fail (and block for ~30s on WAM) with empty credentials.
        if (string.IsNullOrWhiteSpace(clientAppId) || string.IsNullOrWhiteSpace(tenantId))
        {
            logger.LogDebug("Skipping MSAL token acquisition: clientAppId or tenantId is empty");
            return null;
        }

        try
        {
            var resolvedGraphBaseUrl = ConfigConstants.NormalizeGraphBaseUrl(graphBaseUrl);
            var resolvedAuthorityHost = ConfigConstants.NormalizeAuthorityHost(authorityHost);
            var credential = new MsalBrowserCredential(
                clientAppId,
                tenantId,
                redirectUri: null,  // Let MsalBrowserCredential use WAM on Windows
                logger,
                authority: $"{resolvedAuthorityHost}/{tenantId}",
                loginHint: loginHint);

            var primaryScope = string.IsNullOrWhiteSpace(scope)
                ? $"{resolvedGraphBaseUrl}/.default"
                : $"{resolvedGraphBaseUrl}/{scope}";

            var allScopes = additionalScopes?.Length > 0
                ? new[] { primaryScope }.Concat(additionalScopes.Select(s => $"{resolvedGraphBaseUrl}/{s}")).ToArray()
                : new[] { primaryScope };

            var tokenRequestContext = new TokenRequestContext(allScopes);
            var token = await credential.GetTokenAsync(tokenRequestContext, ct);

            logger.LogDebug("Acquired MSAL token (requested: [{Scopes}])", string.Join(", ", allScopes));
            TryLogTokenScp(token.Token, logger);

            return token.Token;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to acquire MSAL Graph access token");
            return null;
        }
    }

    /// <summary>
    /// Decodes the JWT payload and logs the scp claim at Debug level.
    /// Used only to diagnose scope issues during blueprint creation.
    /// </summary>
    private static void TryLogTokenScp(string token, ILogger logger)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length < 2) return;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload));
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var scp = doc.RootElement.TryGetProperty("scp", out var scpEl) ? scpEl.GetString() : "(absent)";
            var upn = doc.RootElement.TryGetProperty("upn", out var upnEl) ? upnEl.GetString()
                : doc.RootElement.TryGetProperty("unique_name", out var unEl) ? unEl.GetString() : "(absent)";
            logger.LogDebug("Token scp: {Scp} | upn: {Upn}", scp, upn);
        }
        catch { /* non-fatal */ }
    }

    /// <summary>
    /// Creates and authenticates a GraphServiceClient using InteractiveGraphAuthService.
    /// This common method consolidates the authentication logic used across multiple methods.
    /// </summary>
    private async static Task<GraphServiceClient> GetAuthenticatedGraphClientAsync(ILogger logger, Models.Agent365Config setupConfig, string tenantId, CancellationToken ct)
    {
        logger.LogInformation("Sign in to Microsoft Graph to continue...");

        // Use InteractiveGraphAuthService to get proper authentication.
        // Pass the caller's logger so messages appear in the correct indent scope.
        var interactiveAuth = new InteractiveGraphAuthService(
            logger,
            setupConfig.ClientAppId,
            graphBaseUrl: ConfigConstants.GetGraphBaseUrl(setupConfig.Environment, setupConfig.GraphBaseUrl),
            authorityHost: ConfigConstants.GetAuthorityHost(setupConfig.Environment, setupConfig.AuthorityHost));

        try
        {
            var graphClient = await interactiveAuth.GetAuthenticatedGraphClientAsync(tenantId, ct);
            return graphClient;
        }
        catch (Exception ex)
        {
            var isCanceled = ex.Message.Contains("cancel", StringComparison.OrdinalIgnoreCase);
            if (!isCanceled)
            {
                logger.LogError("Failed to authenticate to Microsoft Graph: {Message}", ex.Message);
                logger.LogError("");
                logger.LogError("TROUBLESHOOTING:");
                logger.LogError("1. Ensure you are a Global Administrator or have AgentIdentityBlueprint.ReadWrite.All permission");
                logger.LogError("2. The account must have already consented to these permissions");
                logger.LogError("");
            }
            throw new InvalidOperationException($"Microsoft Graph authentication failed: {ex.Message}", ex);
        }
    }


    /// <summary>
    /// Creates a client secret for the Agent Blueprint application.
    /// </summary>
    /// <returns>True if the secret was created successfully; false if it failed and manual action is required.</returns>
    public static async Task<bool> CreateBlueprintClientSecretAsync(
        string blueprintObjectId,
        string blueprintAppId,
        GraphApiService graphService,
        Models.Agent365Config setupConfig,
        IConfigService configService,
        ILogger logger,
        string generatedConfigPath,
        Func<Task<string?>>? loginHintResolver = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(generatedConfigPath);
        logger.LogInformation("");
        logger.LogInformation("Creating blueprint client secret...");
        using var clientSecretScope = logger.Indent();
        try
        {
            // Verify local secret protection before mutating Entra via addPassword so key-store errors never orphan a credential.
            try
            {
                SecretProtectionHelper.EnsureProtectionReady(logger);
            }
            catch (Exception preflightEx)
            {
                logger.LogError(
                    preflightEx,
                    "Local secret protection is unavailable ({Message}). Aborting client secret creation before modifying Entra ID.",
                    preflightEx.Message);
                logger.LogWarning("Verify local credential storage (HOME/XDG_CONFIG_HOME or OS credential store) and re-run 'a365 setup blueprint'.");
                return false;
            }

            // No pre-flight owner check: right after creation the owner edge hasn't replicated, so a
            // one-shot check false-negatives. addPassword below retries that lag; a genuine non-owner
            // surfaces as Authorization_RequestDenied in the catch, with guidance there.

            // Resolve login hint so WAM targets the az-logged-in user, not the OS default account.
            // Without this, WAM may return a cached token for a different user who is not the owner.
            var loginHint = loginHintResolver != null
                ? await loginHintResolver()
                : await InteractiveGraphAuthService.ResolveAzLoginHintAsync();

            // Use a token scoped to AgentIdentityBlueprint.ReadWrite.All (already consented on the
            // client app). Using .default bundles Application.ReadWrite.All → Directory.AccessAsUser.All,
            // which the Agent Blueprint API explicitly rejects for addPassword. ReadWrite.All includes
            // all granular update permissions including AddRemoveCreds (passwordCredentials).
            var graphToken = await AcquireMsalGraphTokenAsync(
                setupConfig.TenantId ?? string.Empty,
                setupConfig.ClientAppId ?? string.Empty,
                logger, ct,
                scope: AuthenticationConstants.AgentIdentityBlueprintReadWriteAllScope,
                loginHint: loginHint,
                graphBaseUrl: graphService.GraphBaseUrl,
                authorityHost: graphService.AuthorityHost);

            if (string.IsNullOrWhiteSpace(graphToken))
            {
                logger.LogError("Failed to acquire MSAL Graph access token for client secret creation");
                throw new InvalidOperationException("Cannot create client secret without Graph API token");
            }

            using var httpClient = HttpClientFactory.CreateAuthenticatedClient(graphToken);

            var secretBody = new JsonObject
            {
                ["passwordCredential"] = new JsonObject
                {
                    ["displayName"] = "Agent 365 CLI Generated Secret",
                    ["endDateTime"] = DateTime.UtcNow.AddYears(2).ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
                }
            };

            var addPasswordUrl = $"{graphService.GraphBaseUrl}/v1.0/applications/{blueprintObjectId}/addPassword";
            var secretBodyJson = secretBody.ToJsonString();

            // Retry on 404 (blueprint not yet visible on all replicas) and transient 403 (owner
            // propagation lag — the blueprint was just created with owners@odata.bind, and Entra
            // may not yet recognize the caller as owner when addPassword is called immediately after
            // creation). Do NOT retry on Authorization_RequestDenied (permanent permission failure).
            var retryHelper = new RetryHelper(logger);
            using var passwordResponse = await retryHelper.ExecuteWithRetryAsync(
                async token =>
                {
                    using var content = new StringContent(secretBodyJson, System.Text.Encoding.UTF8, "application/json");
                    return await httpClient.PostAsync(addPasswordUrl, content, token);
                },
                async (response, token) =>
                {
                    if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                        return true;
                    if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                    {
                        // Buffer so the body can be re-read by the caller after this predicate.
                        await response.Content.LoadIntoBufferAsync();
                        var body = await response.Content.ReadAsStringAsync(token);
                        // Authorization_RequestDenied = permanent privilege failure — no point retrying.
                        if (body.Contains("Authorization_RequestDenied", StringComparison.OrdinalIgnoreCase))
                            return false;
                        return true; // transient 403 (owner propagation lag), retry
                    }
                    return false;
                },
                maxRetries: 5,
                baseDelaySeconds: 5,
                cancellationToken: ct);

            if (!passwordResponse.IsSuccessStatusCode)
            {
                var errorContent = await passwordResponse.Content.ReadAsStringAsync(ct);
                logger.LogError("Failed to create client secret: {Status} - {Error}", passwordResponse.StatusCode, errorContent);
                throw new InvalidOperationException($"Failed to create client secret: {errorContent}");
            }

            var passwordJson = await passwordResponse.Content.ReadAsStringAsync(ct);
            var passwordResult = JsonNode.Parse(passwordJson)!.AsObject();

            var secretTextNode = passwordResult["secretText"];
            if (secretTextNode == null || string.IsNullOrWhiteSpace(secretTextNode.GetValue<string>()))
            {
                logger.LogError("Client secret text is empty in response");
                throw new InvalidOperationException("Client secret creation returned empty secret");
            }

            var secretText = secretTextNode.GetValue<string>(); // lgtm[cs/cleartext-storage-of-sensitive-information] - immediately protected by ProtectSecret below
            var createdKeyId = passwordResult["keyId"]?.GetValue<string>();

            string protectedSecret;
            bool isProtected;
            try
            {
                protectedSecret = SecretProtectionHelper.ProtectSecret(secretText, logger);
                isProtected = !string.Equals(protectedSecret, secretText, StringComparison.Ordinal);
                setupConfig.AgentBlueprintClientSecret = protectedSecret;
                setupConfig.AgentBlueprintClientSecretProtected = isProtected;

                // Save to the explicit path so the write always lands in the same file that the
                // generatedConfig JsonObject write above targeted - prevents a path divergence on
                // macOS where Environment.CurrentDirectory (getcwd, symlink-resolved) can differ
                // from config.DirectoryName (unresolved) when a symlink is in the path.
                await configService.SaveStateAsync(setupConfig, generatedConfigPath);
            }
            catch (Exception persistEx)
            {
                // The credential already exists in Entra ID; display it once and surface recovery steps so it is not orphaned.
                setupConfig.AgentBlueprintClientSecret = null;
                setupConfig.AgentBlueprintClientSecretProtected = false;
                try
                {
                    await configService.SaveStateAsync(setupConfig, generatedConfigPath);
                }
                catch (Exception fallbackSaveEx)
                {
                    logger.LogDebug(fallbackSaveEx, "Could not save non-secret state after secret protection failure.");
                }

                logger.LogError(
                    persistEx,
                    "A client secret was created in Entra ID (Key ID: {KeyId}), but local secret protection or saving failed: {Message}",
                    createdKeyId ?? "(unknown)",
                    persistEx.Message);
                Console.WriteLine($"        Blueprint client secret: {secretText}");
                logger.LogWarning("Copy this secret now or delete credential '{KeyId}' in Entra ID so it is not left orphaned:", createdKeyId ?? "(unknown)");
                logger.LogWarning("  https://entra.microsoft.com/#view/Microsoft_AAD_RegisteredApps/ApplicationMenuBlade/~/Credentials/appId/{AppId}", blueprintAppId);
                logger.LogWarning("After fixing local secret storage, store the secret or re-run 'a365 setup blueprint'.");
                return false;
            }

            logger.LogInformation("Client secret created successfully!");
            // Console.WriteLine bypasses the log formatter's indent scope (the secret is never written
            // to the log file), so prepend the level-2 indent to align it under this section.
            Console.WriteLine($"        Blueprint client secret: {secretText}");
            logger.LogDebug("Blueprint client secret: [displayed to terminal]");
            logger.LogWarning("Copy this value now — it will not be shown again automatically.");
            if (isProtected)
                logger.LogWarning("To retrieve it later, run 'a365 setup blueprint --show-secret' from the same folder, machine, and user account.");
            else
                logger.LogWarning("To retrieve it later, run 'a365 setup blueprint --show-secret' from the same folder.");
            logger.LogInformation("");
            logger.LogWarning("Keep your credentials secure and do not commit them to source control!");

            return true;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to create blueprint client secret (detail)");
            logger.LogWarning("Could not create the blueprint client secret automatically. You must create it manually.");

            // Surface ownership remediation only when the failure actually looks like a permission/owner
            // denial (the addPassword 403) — not for unrelated failures such as token acquisition.
            var looksLikeOwnershipDenial =
                ex.Message.Contains("Authorization_RequestDenied", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("Insufficient privileges", StringComparison.OrdinalIgnoreCase);
            if (looksLikeOwnershipDenial)
            {
                logger.LogWarning("This usually means you are not an owner of the blueprint. Add yourself as an owner (or ask a blueprint owner to run setup):");
                logger.LogWarning("  https://entra.microsoft.com/#view/Microsoft_AAD_RegisteredApps/ApplicationMenuBlade/~/Overview/appId/{AppId}", blueprintAppId);
            }

            logger.LogWarning("Then create the client secret manually, add it to a365.generated.config.json, and re-run: a365 setup all");
            logger.LogWarning("See: https://learn.microsoft.com/en-us/entra/identity-platform/how-to-add-credentials");
            return false;
        }
    }

    /// <summary>
    /// Validates an existing client secret by attempting to authenticate with Microsoft Graph.
    /// Returns true if the secret is valid and can successfully acquire a token.
    /// Performs automatic retry for transient network errors.
    /// </summary>
    private static async Task<bool> ValidateClientSecretAsync(
        string clientId,
        string clientSecret,
        bool isProtected,
        string tenantId,
        GraphApiService graphService,
        ILogger logger,
        CancellationToken ct = default)
    {
        // Decrypt the secret if it's protected (do this once outside the loop)
        var plaintextSecret = SecretProtectionHelper.UnprotectSecret(
            clientSecret,
            isProtected,
            logger);

        // Create HttpClient once outside the retry loop to avoid socket exhaustion
        using var httpClient = new HttpClient();
        httpClient.Timeout = TimeSpan.FromSeconds(ClientSecretValidationTimeoutSeconds);

        var tokenUrl = ConfigConstants.BuildTokenEndpointUrl(graphService.AuthorityHost, tenantId);

        for (int attempt = 1; attempt <= ClientSecretValidationMaxRetries; attempt++)
        {
            try
            {
                using var requestContent = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["client_secret"] = plaintextSecret,
                    ["scope"] = $"{graphService.GraphBaseUrl}/.default",
                    ["grant_type"] = "client_credentials"
                });

                using var response = await httpClient.PostAsync(tokenUrl, requestContent, ct);

                if (response.IsSuccessStatusCode)
                {
                    logger.LogDebug("Client secret validation successful");
                    return true;
                }

                var errorContent = await response.Content.ReadAsStringAsync(ct);

                // Check if this is a transient error that should be retried
                bool isTransient = response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable ||
                                  response.StatusCode == System.Net.HttpStatusCode.GatewayTimeout ||
                                  response.StatusCode == System.Net.HttpStatusCode.TooManyRequests;

                if (isTransient && attempt < ClientSecretValidationMaxRetries)
                {
                    logger.LogDebug("Transient error during validation (attempt {Attempt}/{MaxRetries}), retrying...",
                        attempt, ClientSecretValidationMaxRetries);
                    await Task.Delay(ClientSecretValidationRetryDelayMs, ct);
                    continue;
                }

                // Non-transient error or final retry - log and return false
                logger.LogDebug("Client secret validation failed: {StatusCode} - {Error}",
                    response.StatusCode, errorContent);

                return false;
            }
            catch (HttpRequestException ex) when (attempt < ClientSecretValidationMaxRetries)
            {
                logger.LogDebug(ex, "Network error during validation (attempt {Attempt}/{MaxRetries}), retrying...",
                    attempt, ClientSecretValidationMaxRetries);
                await Task.Delay(ClientSecretValidationRetryDelayMs, ct);
            }
            catch (TaskCanceledException ex) when (attempt < ClientSecretValidationMaxRetries && !ct.IsCancellationRequested)
            {
                // Timeout (not user cancellation)
                logger.LogDebug(ex, "Timeout during validation (attempt {Attempt}/{MaxRetries}), retrying...",
                    attempt, ClientSecretValidationMaxRetries);
                await Task.Delay(ClientSecretValidationRetryDelayMs, ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unexpected exception during client secret validation: {Message}", ex.Message);
                return false;
            }
        }

        // All retries exhausted
        logger.LogWarning("Client secret validation failed after {MaxRetries} attempts", ClientSecretValidationMaxRetries);
        return false;
    }

    /// <summary>
    /// Registers blueprint messaging endpoint and syncs project settings.
    /// Public method that can be called by AllSubcommand.
    /// Returns the raw <see cref="Models.EndpointRegistrationResult"/> so callers can distinguish
    /// Created / AlreadyExists / SkippedContractMismatch / Failed for summary output.
    /// </summary>
    public static async Task<Models.EndpointRegistrationResult> RegisterEndpointAndSyncAsync(
        string configPath,
        ILogger logger,
        IConfigService configService,
        ITeamsGraphBackendConfigurator backendConfigurator,
        PlatformDetector platformDetector,
        string? overrideEndpointUrl = null,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        var setupConfig = await configService.LoadAsync(configPath);

        if (string.IsNullOrWhiteSpace(setupConfig.AgentBlueprintId))
        {
            logger.LogError("Blueprint ID not found. Please confirm agent blueprint id is in config file.");
            throw new Exceptions.SetupValidationException("Agent Blueprint ID is required for endpoint registration.");
        }


        logger.LogInformation("Registering blueprint messaging endpoint...");
        logger.LogInformation("");

        // Only the Status value is relevant here — inline CLI output for --endpoint-only doesn't
        // show a summary/Action-Required block, so the failure reason isn't displayed in this path.
        // overrideEndpointUrl (from --messaging-endpoint) wins over the config value when supplied.
        var (result, _) = await SetupHelpers.RegisterBlueprintMessagingEndpointAsync(
            setupConfig, logger, backendConfigurator, overrideEndpointUrl, correlationId: correlationId, ct: cancellationToken);

        setupConfig.Completed = true;
        setupConfig.CompletedAt = DateTime.UtcNow;

        await configService.SaveStateAsync(setupConfig);

        logger.LogInformation("");
        switch (result)
        {
            case Models.EndpointRegistrationResult.Created:
                logger.LogInformation("Blueprint messaging endpoint registered successfully");
                break;
            case Models.EndpointRegistrationResult.AlreadyExists:
                logger.LogInformation("Blueprint messaging endpoint already registered");
                break;
            case Models.EndpointRegistrationResult.SkippedContractMismatch:
                logger.LogInformation("Action required: register the messaging endpoint in the Teams Developer Portal:");
                logger.LogInformation("  {Url}", Constants.ConfigConstants.TeamsDeveloperPortalConfigureEndpointUrl);
                break;
            default:
                logger.LogInformation("Blueprint messaging endpoint registration did not complete");
                break;
        }

        logger.LogInformation("");
        logger.LogInformation("Syncing configuration to project settings...");

        var configFileInfo = new FileInfo(configPath);
        var generatedConfigPath = Path.Combine(
            configFileInfo.DirectoryName ?? Environment.CurrentDirectory,
            "a365.generated.config.json");

        try
        {
            var syncResult = await ProjectSettingsSyncHelper.ExecuteAsync(
                a365ConfigPath: configPath,
                a365GeneratedPath: generatedConfigPath,
                configService: configService,
                platformDetector: platformDetector,
                logger: logger);

            if (syncResult == ProjectSettingsSyncResult.Written)
                logger.LogInformation("Configuration synced to project settings successfully");
        }
        catch (Exception syncEx)
        {
            logger.LogWarning(syncEx, "Project settings sync failed (non-blocking). Please sync settings manually if needed.");
        }

        return result;
    }

    /// <summary>
    /// Updates the messaging endpoint by deleting the existing one and registering a new one.
    /// </summary>
    /// <param name="configPath">Path to the configuration file</param>
    /// <param name="newEndpointUrl">The new messaging endpoint URL</param>
    /// <param name="logger">Logger instance</param>
    /// <param name="configService">Configuration service</param>
    /// <param name="backendConfigurator">Blueprint backend configurator service</param>
    /// <param name="platformDetector">Platform detector service</param>
    /// <param name="correlationId">Optional correlation ID for tracing</param>
    /// <param name="ct">Cancellation token so Ctrl+C aborts the remove/register calls promptly.</param>
    public static async Task UpdateEndpointAsync(
        string configPath,
        string newEndpointUrl,
        ILogger logger,
        IConfigService configService,
        ITeamsGraphBackendConfigurator backendConfigurator,
        PlatformDetector platformDetector,
        string? correlationId = null,
        CancellationToken ct = default)
    {
        var setupConfig = await configService.LoadAsync(configPath);

        // Validate blueprint ID exists
        if (string.IsNullOrWhiteSpace(setupConfig.AgentBlueprintId))
        {
            logger.LogError("Blueprint ID not found. Please confirm agent blueprint id is in config file.");
            throw new Exceptions.SetupValidationException("Agent Blueprint ID is required for endpoint update.");
        }

        // Validate new endpoint URL
        if (!Uri.TryCreate(newEndpointUrl, UriKind.Absolute, out var newUri) ||
            newUri.Scheme != Uri.UriSchemeHttps)
        {
            logger.LogError("New endpoint must be a valid HTTPS URL. Current value: {Endpoint}", newEndpointUrl);
            throw new Exceptions.SetupValidationException("New endpoint must be a valid HTTPS URL.");
        }

        logger.LogInformation("Updating messaging endpoint...");
        logger.LogInformation("");

        // Step 1: Remove any existing messaging endpoint (idempotent no-op if none is registered).
        logger.LogInformation("Removing existing messaging endpoint...");
        var cleared = await backendConfigurator.ClearBackendConfigurationAsync(
            setupConfig.AgentBlueprintId, correlationId: correlationId, ct: ct);

        if (!cleared)
        {
            logger.LogWarning("Could not confirm removal of the existing messaging endpoint — proceeding with registration anyway.");
        }

        // Step 2: Register the new endpoint.
        logger.LogInformation("");
        logger.LogInformation("Registering new messaging endpoint...");

        // Only the Status value is relevant here — inline CLI output for --update-endpoint doesn't
        // show a summary/Action-Required block, so the failure reason isn't displayed in this path.
        var (registerResult, _) = await SetupHelpers.RegisterBlueprintMessagingEndpointAsync(
            setupConfig, logger, backendConfigurator, newEndpointUrl, correlationId: correlationId, ct: ct);

        if (registerResult == Models.EndpointRegistrationResult.Failed)
        {
            throw new Exceptions.SetupValidationException("Failed to register new messaging endpoint.");
        }

        if (registerResult == Models.EndpointRegistrationResult.SkippedContractMismatch)
        {
            logger.LogInformation("Action required: register the messaging endpoint in the Teams Developer Portal:");
            logger.LogInformation("  {Url}", Constants.ConfigConstants.TeamsDeveloperPortalConfigureEndpointUrl);
        }

        // Step 3: Save updated configuration
        setupConfig.Completed = true;
        setupConfig.CompletedAt = DateTime.UtcNow;

        await configService.SaveStateAsync(setupConfig);

        // Step 4: Sync to project settings
        logger.LogInformation("");
        logger.LogInformation("Syncing configuration to project settings...");

        var configFileInfo = new FileInfo(configPath);
        var generatedConfigPath = Path.Combine(
            configFileInfo.DirectoryName ?? Environment.CurrentDirectory,
            "a365.generated.config.json");

        try
        {
            var syncResult = await ProjectSettingsSyncHelper.ExecuteAsync(
                a365ConfigPath: configPath,
                a365GeneratedPath: generatedConfigPath,
                configService: configService,
                platformDetector: platformDetector,
                logger: logger);

            if (syncResult == ProjectSettingsSyncResult.Written)
                logger.LogInformation("Configuration synced to project settings successfully");
        }
        catch (Exception syncEx)
        {
            logger.LogWarning(syncEx, "Project settings sync failed (non-blocking). Please sync settings manually if needed.");
        }

        logger.LogInformation("");
        logger.LogInformation("Endpoint update completed successfully!");
        logger.LogInformation("New endpoint: {Endpoint}", newEndpointUrl);
    }

    #region Private Helper Methods

    private static async Task<bool> CreateFederatedIdentityCredentialAsync(
        string tenantId,
        string blueprintObjectId,
        string credentialName,
        string msiPrincipalId,
        string graphToken,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            var federatedCredential = new JsonObject
            {
                ["name"] = credentialName,
                ["issuer"] = $"https://login.microsoftonline.com/{tenantId}/v2.0",
                ["subject"] = msiPrincipalId,
                ["audiences"] = new JsonArray { "api://AzureADTokenExchange" }
            };

            using var httpClient = HttpClientFactory.CreateAuthenticatedClient(graphToken);
            httpClient.DefaultRequestHeaders.Add("ConsistencyLevel", "eventual");

            var urls = new []
            {
                $"{Constants.GraphApiConstants.BaseUrl}/beta/applications/{blueprintObjectId}/federatedIdentityCredentials",
                $"{Constants.GraphApiConstants.BaseUrl}/beta/applications/microsoft.graph.agentIdentityBlueprint/{blueprintObjectId}/federatedIdentityCredentials"
            };

            // Use RetryHelper for federated credential creation with exponential backoff
            var retryHelper = new RetryHelper(logger);
            
            foreach (var url in urls)
            {
                logger.LogDebug("Attempting federated credential creation with endpoint: {Url}", url);
                
                var result = await retryHelper.ExecuteWithRetryAsync(
                    async ct =>
                    {
                        var response = await httpClient.PostAsync(
                            url,
                            new StringContent(federatedCredential.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
                            ct);

                        if (response.IsSuccessStatusCode)
                        {
                            return (success: true, error: string.Empty, shouldRetry: false);
                        }

                        var error = await response.Content.ReadAsStringAsync(ct);

                        // Check if it's a transient error that should be retried
                        if (error.Contains("Request_ResourceNotFound") || error.Contains("does not exist"))
                        {
                            return (success: false, error, shouldRetry: true);
                        }

                        // Check if credential already exists
                        if (error.Contains("already exists", StringComparison.OrdinalIgnoreCase))
                        {
                            logger.LogInformation("Federated Identity Credential already exists (name: {Name})", credentialName);
                            return (success: true, error: string.Empty, shouldRetry: false);
                        }

                        // Check if we should try the alternative endpoint
                        if (error.Contains("Agent Blueprints are not supported on the API version"))
                        {
                            logger.LogDebug("Standard endpoint not supported, will try Agent Blueprint-specific path...");
                            return (success: false, error, shouldRetry: false);
                        }

                        // Non-retryable error
                        return (success: false, error, shouldRetry: false);
                    },
                    r => r.shouldRetry,
                    maxRetries: 10,
                    baseDelaySeconds: 3,
                    ct);

                if (result.success)
                {
                    using (logger.Indent())
                    {
                        logger.LogInformation("Credential Name: {Name}", credentialName);
                        logger.LogInformation("Issuer: https://login.microsoftonline.com/{TenantId}/v2.0", tenantId);
                        logger.LogInformation("Subject (MSI Principal ID): {MsiId}", msiPrincipalId);
                    }
                    return true;
                }

                // If we got a non-retryable error and it's not the endpoint issue, fail
                if (!string.IsNullOrEmpty(result.error) && 
                    !result.error.Contains("Agent Blueprints are not supported on the API version"))
                {
                    logger.LogDebug("FIC creation failed with error: {Error}", result.error);
                    return false;
                }
            }

            logger.LogDebug("Failed to create federated identity credential after trying all endpoints");
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Exception creating federated identity credential: {Message}", ex.Message);
            return false;
        }
    }

    #endregion
}
