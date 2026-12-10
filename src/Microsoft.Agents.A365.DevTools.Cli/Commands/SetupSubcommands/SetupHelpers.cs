// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Extensions.Logging;
using System.Text;
using System.Text.Json;

namespace Microsoft.Agents.A365.DevTools.Cli.Commands.SetupSubcommands;

/// <summary>
/// Shared helper methods for setup subcommands
/// </summary>
internal static class SetupHelpers
{
    /// <summary>Creates the shared --blueprint-audience option used by 'setup all' and 'setup blueprint'.</summary>
    internal static System.CommandLine.Option<string?> CreateBlueprintAudienceOption() => new(
        "--blueprint-audience",
        description: "Sign-in audience for a newly created agent blueprint.\n" +
                     $"  {ConfigConstants.BlueprintSignInAudienceMultiTenant} - multi-tenant (default).\n" +
                     $"  {ConfigConstants.BlueprintSignInAudienceSingleTenant}        - single-tenant; use when tenant policy blocks multi-tenant apps.\n" +
                     "Overrides agentBlueprintSignInAudience in a365.config.json. Has no effect on an existing blueprint.");

    /// <summary>
    /// Reads and validates --blueprint-audience. Returns false (and sets exit code 1) when the value is
    /// specified but invalid; <paramref name="audience"/> is the canonical value or null when omitted.
    /// </summary>
    internal static bool TryGetBlueprintAudienceOption(
        System.CommandLine.Invocation.InvocationContext context,
        System.CommandLine.Option<string?> option,
        ILogger logger,
        out string? audience)
    {
        audience = null;
        if (context.ParseResult.CommandResult.FindResultFor(option) is null)
            return true;

        var raw = context.ParseResult.GetValueForOption(option);
        audience = ConfigConstants.NormalizeBlueprintSignInAudience(raw);
        if (audience is not null)
            return true;

        logger.LogError(
            "Invalid --blueprint-audience value '{Value}'. Allowed values: {MultiTenant}, {SingleTenant}.",
            raw,
            ConfigConstants.BlueprintSignInAudienceMultiTenant,
            ConfigConstants.BlueprintSignInAudienceSingleTenant);
        context.ExitCode = 1;
        return false;
    }

    private const string BlueprintAudienceConfigKey = "agentBlueprintSignInAudience";

    private static readonly System.Text.Json.Nodes.JsonNodeOptions ConfigFileNodeOptions = new() { PropertyNameCaseInsensitive = true };


    /// <summary>
    /// Resolves the blueprint audience for an --agent-name (bootstrap) run, which never loads a365.config.json:
    /// the flag wins, otherwise the saved agentBlueprintSignInAudience of the same tenant's file is used.
    /// Returns false (after logging) when the saved value is unsupported.
    /// </summary>
    internal static bool TryResolveBootstrapBlueprintAudience(
        string? audienceFlag,
        string configPath,
        string? tenantId,
        ILogger logger,
        out string? audience)
    {
        audience = audienceFlag;
        if (audienceFlag is not null)
            return true;

        var root = TryReadConfigForTenant(configPath, tenantId, logger);
        var node = root?[BlueprintAudienceConfigKey];
        if (node is null)
            return true;

        string saved;
        try
        {
            saved = node.GetValue<string>();
        }
        catch (InvalidOperationException)
        {
            saved = node.ToJsonString();
        }

        // Blank means unset, matching Agent365Config validation.
        if (string.IsNullOrWhiteSpace(saved))
            return true;

        audience = ConfigConstants.NormalizeBlueprintSignInAudience(saved);
        if (audience is not null)
            return true;

        logger.LogError(
            "Invalid {Key} value '{Value}' in {Path}. Allowed values: {MultiTenant}, {SingleTenant}.",
            BlueprintAudienceConfigKey, saved, configPath,
            ConfigConstants.BlueprintSignInAudienceMultiTenant,
            ConfigConstants.BlueprintSignInAudienceSingleTenant);
        return false;
    }

    /// <summary>
    /// Dry-run counterpart of <see cref="TryResolveBootstrapBlueprintAudience"/>: resolves the tenant the real run would use
    /// (flag, then Azure CLI) so the preview reads the same config file the real run does.
    /// </summary>
    internal static async Task<(bool Success, string? Audience)> TryResolveDryRunBootstrapBlueprintAudienceAsync(
        string? audienceFlag,
        string configPath,
        string? tenantIdFlag,
        CommandExecutor executor,
        ILogger logger)
    {
        if (audienceFlag is not null || !File.Exists(configPath))
            return (true, audienceFlag);

        var tenantId = await ResolveBootstrapTenantIdAsync(tenantIdFlag, executor, logger);
        var success = TryResolveBootstrapBlueprintAudience(null, configPath, tenantId, logger, out var audience);
        return (success, audience);
    }

    /// <summary>
    /// Saves an explicit --blueprint-audience to an existing same-tenant a365.config.json so later --agent-name runs keep it.
    /// Only the audience value is changed; the rest of the file is preserved.
    /// </summary>
    internal static async Task PersistBlueprintAudienceOverrideAsync(string? audienceFlag, string configPath, string? tenantId, ILogger logger)
    {
        if (audienceFlag is null)
            return;

        var root = TryReadConfigForTenant(configPath, tenantId, logger);
        if (root is null)
            return;
        if (root[BlueprintAudienceConfigKey] is System.Text.Json.Nodes.JsonValue existing
            && existing.TryGetValue<string>(out var current)
            && string.Equals(current, audienceFlag, StringComparison.Ordinal))
            return;

        try
        {
            var bytes = await File.ReadAllBytesAsync(configPath);
            var hasBom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
            var json = new UTF8Encoding(false).GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
            var patched = SetTopLevelJsonStringProperty(json, BlueprintAudienceConfigKey, audienceFlag);
            await File.WriteAllTextAsync(configPath, patched, new UTF8Encoding(hasBom));
            logger.LogDebug("Saved {Key} = {Value} to {Path}", BlueprintAudienceConfigKey, audienceFlag, configPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning("Could not save {Key} to {Path}: {Message}. Pass --blueprint-audience again on the next run.",
                BlueprintAudienceConfigKey, configPath, ex.Message);
        }
    }

    /// <summary>
    /// Sets a top-level string property in JSON text, editing only that value (or inserting it first) so the
    /// rest of the user's file, including formatting, is unchanged. Property match is case-insensitive.
    /// </summary>
    internal static string SetTopLevelJsonStringProperty(string json, string key, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var encodedValue = JsonSerializer.Serialize(value);

        var reader = new Utf8JsonReader(bytes);


        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("The configuration root is not a JSON object.");
        var bodyStart = (int)reader.BytesConsumed;

        int? firstPropertyStart = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            firstPropertyStart ??= (int)reader.TokenStartIndex;
            var isMatch = string.Equals(reader.GetString(), key, StringComparison.OrdinalIgnoreCase);
            reader.Read();
            var valueStart = (int)reader.TokenStartIndex;
            reader.Skip();
            var valueEnd = (int)reader.BytesConsumed;
            if (isMatch)
                return Splice(bytes, valueStart, valueEnd, encodedValue);
        }

        var newline = json.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var indent = "  ";
        if (firstPropertyStart is int propertyStart)
        {
            var lineStart = Array.LastIndexOf(bytes, (byte)'\n', propertyStart - 1) + 1;
            var leading = Encoding.UTF8.GetString(bytes, lineStart, propertyStart - lineStart);
            if (leading.Length > 0 && string.IsNullOrWhiteSpace(leading))
                indent = leading;
        }

        var property = $"{newline}{indent}{JsonSerializer.Serialize(key)}: {encodedValue}";
        return Splice(bytes, bodyStart, bodyStart, firstPropertyStart is null ? property + newline : property + ",");

        static string Splice(byte[] source, int start, int end, string replacement) =>
            Encoding.UTF8.GetString(source, 0, start) + replacement + Encoding.UTF8.GetString(source, end, source.Length - end);
    }

    /// <summary>
    /// Reads a365.config.json as strict JSON with case-insensitive keys, like ConfigService; null when absent, unreadable,
    /// the tenant is unknown, or the file was saved for a different tenant.
    /// </summary>
    private static System.Text.Json.Nodes.JsonObject? TryReadConfigForTenant(string configPath, string? tenantId, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || !File.Exists(configPath))
            return null;

        System.Text.Json.Nodes.JsonObject? root;
        try
        {
            root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(configPath), ConfigFileNodeOptions)
                as System.Text.Json.Nodes.JsonObject;
            _ = root?.Count; // Materializes properties so duplicate case-insensitive keys fail here.
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogDebug(ex, "Could not read {Path} for the blueprint audience.", configPath);
            return null;
        }

        if (root is null)
            return null;

        string? fileTenant = null;
        if (root["tenantId"] is System.Text.Json.Nodes.JsonValue tenantValue)
            tenantValue.TryGetValue(out fileTenant);
        return string.IsNullOrWhiteSpace(fileTenant) || string.Equals(fileTenant, tenantId, StringComparison.OrdinalIgnoreCase)
            ? root
            : null;
    }

    // ── Dry-run layout helpers ─────────────────────────────────────────────────
    // Shared by PrintDwSetupAllDryRunPlan (DW path) and NonDwBlueprintSetupOrchestrator.PrintDryRunPlan
    // (non-DW path) so the column width and blueprint-reuse wording stay in sync.

    // Column width sized so the longest label ("  4. Blueprint Permission Grants" = 32 chars)
    // leaves a 2-space gap before the value column. Whenever a new label is added or renamed,
    // verify it fits within this width minus 2; otherwise the value will run into the label
    // (e.g. "GrantsPENDING") because PadRight is a no-op when the input is already at/over width.
    internal const int DryRunValCol = 34;
    internal static string DryRunRow(string label) => ("  " + label).PadRight(DryRunValCol);
    internal static string DryRunRow(int step, string label) => $"  {step}. {label}".PadRight(DryRunValCol);

    /// <summary>
    /// Prints the six blueprint-reuse rows common to both DW and non-DW dry-run plans.
    /// Called when <c>AgentBlueprintId</c> is already present in config.
    /// </summary>
    internal static void PrintDryRunBlueprintReuseRows(ILogger logger, string blueprintId, int step = 3)
    {
        var sub = new string(' ', DryRunValCol);
        logger.LogInformation(DryRunRow(step, "Blueprint") + "reuse (ID: {BlueprintId})", blueprintId);
        logger.LogInformation(sub + "verify or create service principal");
        logger.LogInformation(sub + "create client secret");
        logger.LogInformation(sub + "verify or create federated identity credential (FIC)");
        logger.LogInformation(sub + "verify or create managed identity");
    }

    // ──────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Returns the fixed-scope ResourcePermissionSpecs for the platform APIs that every
    /// agent blueprint requires.
    /// <para>
    /// Defender API and Power Platform API are always included. Observability API, using the app ID for
    /// <paramref name="environment"/>'s cloud, is included unless <paramref name="includeObservability"/>
    /// is false. Messaging Bot API is included only when <paramref name="isM365"/> is true —
    /// non-M365 (blueprint-only) agents have no messaging surface so Bot scopes serve no purpose.
    /// </para>
    /// </summary>
    internal static ResourcePermissionSpec[] GetFixedApiPermissionSpecs(
        bool setInheritable,
        bool isM365,
        string? environment = null,
        bool includeObservability = true,
        DefenderPermissionMode defenderPermissionMode = DefenderPermissionMode.Both)
    {
        var specs = new List<ResourcePermissionSpec>();
        if (isM365)
        {
            // The Messaging Bot API resource SP exposes a single delegated scope:
            // ConfigConstants.MessagingBotApiAdminConsentScope ("AgentData.ReadWrite"). Requesting
            // any other scope name here (the previous "Authorization.ReadWrite" + "user_impersonation"
            // pair did not exist on the resource) causes the unified /v2.0/adminconsent URL to be
            // rejected with AADSTS650053. Pre-PR #424 the orchestrator went through a programmatic
            // oauth2PermissionGrants POST that did not strictly validate scope existence; the unified
            // URL endpoint does, so the spec must agree with the URL builders that already use this
            // constant (BuildAdminConsentUrls, BuildCombinedConsentUrl). See issue #429.
            specs.Add(new ResourcePermissionSpec(
                ConfigConstants.MessagingBotApiAppId,
                "Messaging Bot API",
                new[] { ConfigConstants.MessagingBotApiAdminConsentScope },
                setInheritable));
        }
        if (includeObservability)
        {
            specs.Add(new ResourcePermissionSpec(
                ConfigConstants.GetObservabilityApiAppId(environment),
                "Observability API",
                new[] { ConfigConstants.ObservabilityApiOtelWriteScope },
                setInheritable,
                AppRoleScopes: new[] { ConfigConstants.ObservabilityApiOtelWriteScope }));
        }
        var defenderDelegatedScopes = defenderPermissionMode is DefenderPermissionMode.Delegated or DefenderPermissionMode.Both
            ? new[] { ConfigConstants.DefenderApiRealtimeProtectionScope }
            : Array.Empty<string>();
        var defenderAppRoleScopes = defenderPermissionMode is DefenderPermissionMode.Application or DefenderPermissionMode.Both
            ? new[] { ConfigConstants.DefenderApiRealtimeProtectionScope }
            : null;
        specs.Add(new ResourcePermissionSpec(
            ConfigConstants.DefenderApiAppId,
            "Defender API",
            defenderDelegatedScopes,
            setInheritable,
            AppRoleScopes: defenderAppRoleScopes));
        specs.Add(new ResourcePermissionSpec(
            PowerPlatformConstants.PowerPlatformApiResourceAppId,
            "Power Platform API",
            new[] { PowerPlatformConstants.PermissionNames.ConnectivityConnectionsRead },
            setInheritable));
        return specs.ToArray();
    }

    /// <summary>
    /// Mirrors custom-permission inclusion to detect explicit OtelWrite opt-back-in for the configured cloud.
    /// Scope names are matched case-insensitively, consistent with custom-permission validation.
    /// </summary>
    internal static bool CustomPermissionsRequestObservability(Agent365Config config)
        => CustomPermissionsRequestObservability(config.CustomBlueprintPermissions, config.Environment);

    internal static bool CustomPermissionsRequestObservability(
        IEnumerable<CustomResourcePermission>? customPermissions,
        string? environment)
    {
        string? expectedAppId = null;
        foreach (var customPerm in customPermissions ?? Enumerable.Empty<CustomResourcePermission>())
        {
            var (isValid, _) = customPerm.Validate();
            if (!isValid || !ConfigConstants.IsObservabilityApiAppId(customPerm.ResourceAppId))
                continue;

            expectedAppId ??= ConfigConstants.GetObservabilityApiAppId(environment);
            if (string.Equals(customPerm.ResourceAppId, expectedAppId, StringComparison.OrdinalIgnoreCase)
                && customPerm.Scopes.Contains(ConfigConstants.ObservabilityApiOtelWriteScope, StringComparer.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Builds the full resource permission spec list from config. Used by both the DW (AI Teammate)
    /// and non-DW (blueprint-only) setup flows.
    /// <para>
    /// Always includes Microsoft Graph (with <c>config.AgentApplicationScopes</c>),
    /// manifest-derived Agent 365 Tools scopes (when <c>ToolingManifest.json</c> is present),
    /// Power Platform API, and any valid custom blueprint permissions. Observability API is
    /// included unless <paramref name="includeObservability"/> is false.
    /// Messaging Bot API is included only when <paramref name="isM365"/> is true.
    /// </para>
    /// <para>
    /// Pass a pre-computed <paramref name="scopesByAudience"/> to avoid reading the MCP manifest
    /// a second time when the caller already has it (e.g. <c>AllSubcommand.BuildPermissionSpecsAsync</c>).
    /// When <c>null</c>, the manifest is read from <c>config.DeploymentProjectPath</c>.
    /// </para>
    /// </summary>
    internal static async Task<List<ResourcePermissionSpec>> BuildConfiguredPermissionSpecsAsync(
        Agent365Config config,
        bool setInheritable,
        bool isM365 = true,
        Dictionary<string, string[]>? scopesByAudience = null,
        Dictionary<string, List<string>>? serverNamesByAudience = null,
        bool includeObservability = true,
        DefenderPermissionMode defenderPermissionMode = DefenderPermissionMode.Both)
    {
        // Manifest read at most once, and only when scopesByAudience is not pre-supplied.
        // Callers that already have the manifest loaded (e.g. AllSubcommand.BuildPermissionSpecsAsync)
        // pass both maps to avoid a second disk read; the BootstrapTests path supplies only
        // scopesByAudience and accepts the generic "Agent 365 Tools" display fallback. This
        // preserves the no-manifest-read contract documented in
        // BuildConfiguredPermissionSpecsAsync_WithPreComputedScopes_DoesNotReadManifest.
        if (scopesByAudience is null)
        {
            var mcpManifestPath = Path.Combine(
                config.DeploymentProjectPath ?? string.Empty,
                McpConstants.ToolingManifestFileName);
            var atgAppId = ConfigConstants.GetAgent365ToolsResourceAppId(config.Environment);
            scopesByAudience = await ManifestHelper.GetScopesByAudienceAsync(mcpManifestPath, excludeLegacyAtg: false, resolvedAtgAppId: atgAppId);
            serverNamesByAudience ??= await ManifestHelper.GetServerNamesByAudienceAsync(mcpManifestPath, atgAppId);
        }
        serverNamesByAudience ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        var specs = new List<ResourcePermissionSpec>
        {
            new(
                AuthenticationConstants.MicrosoftGraphResourceAppId,
                "Microsoft Graph",
                config.AgentApplicationScopes.ToArray(),
                SetInheritable: setInheritable),
        };

        // Per-server V2 audiences read their manifest McpServerName (e.g. "mcp_MailTools")
        // instead of the generic shared name. The legacy shared ATG audience is excluded by
        // GetServerNamesByAudienceAsync and falls through to "Agent 365 Tools" here.
        specs.AddRange(scopesByAudience.Select(kvp =>
            new ResourcePermissionSpec(
                kvp.Key,
                serverNamesByAudience.TryGetValue(kvp.Key, out var names) && names.Count > 0
                    ? names[0]
                    : "Agent 365 Tools",
                kvp.Value,
                SetInheritable: setInheritable)));
        specs.AddRange(GetFixedApiPermissionSpecs(
            setInheritable, isM365, config.Environment, includeObservability, defenderPermissionMode));

        foreach (var customPerm in config.CustomBlueprintPermissions ?? new List<CustomResourcePermission>())
        {
            var (isValid, _) = customPerm.Validate();
            if (isValid && !string.IsNullOrWhiteSpace(customPerm.ResourceAppId))
            {
                var resourceName = string.IsNullOrWhiteSpace(customPerm.ResourceName)
                    ? customPerm.ResourceAppId
                    : customPerm.ResourceName;
                specs.Add(new ResourcePermissionSpec(
                    customPerm.ResourceAppId,
                    resourceName,
                    customPerm.Scopes.ToArray(),
                    SetInheritable: setInheritable));
            }
        }

        return specs;
    }

    /// <summary>
    /// Resolves the tenant ID for config-free bootstrap flows.
    /// Uses the explicit flag first, then falls back to the current Azure CLI context.
    /// </summary>
    internal static Task<string?> ResolveBootstrapTenantIdAsync(
        string? tenantIdFlag,
        CommandExecutor executor,
        ILogger logger) =>
        string.IsNullOrWhiteSpace(tenantIdFlag)
            ? TenantDetectionHelper.DetectTenantIdAsync(null, logger, executor)
            : Task.FromResult<string?>(tenantIdFlag);

    /// <summary>
    /// Resolves the cloud environment for config-free bootstrap flows.
    /// Uses A365_ENVIRONMENT first, then the active Azure CLI cloud.
    /// </summary>
    internal static async Task<string> ResolveBootstrapEnvironmentAsync(
        CommandExecutor executor,
        ILogger logger,
        CancellationToken ct)
    {
        var configuredEnvironment = Environment.GetEnvironmentVariable("A365_ENVIRONMENT");
        if (!string.IsNullOrWhiteSpace(configuredEnvironment))
            return configuredEnvironment.Trim();

        try
        {
            var result = await executor.ExecuteAsync(
                "az", "cloud show --query name -o tsv",
                captureOutput: true, suppressErrorLogging: true, cancellationToken: ct);
            var cloudName = result.StandardOutput?.Trim();
            if (string.Equals(cloudName, "AzureUSGovernment", StringComparison.OrdinalIgnoreCase))
            {
                throw new SetupValidationException(
                    "The Azure CLI cloud does not distinguish GCC Moderate, GCC High, and DoD.",
                    mitigationSteps:
                    [
                        "Set A365_ENVIRONMENT to gcc, gcc-high, or dod for the target tenant, then retry setup."
                    ]);
            }

            return string.IsNullOrWhiteSpace(cloudName) ? "prod" : cloudName;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SetupValidationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to resolve current Azure CLI cloud; using the default environment.");
            return "prod";
        }
    }

    /// <summary>
    /// Resolves the client app ID for config-free bootstrap flows.
    /// Optionally prefers a matching local <c>a365.config.json</c> value, then the well-known
    /// first-party Agent 365 CLI application (<see cref="AuthenticationConstants.WellKnownClientAppId"/>),
    /// before falling back to a tenant-owned custom app discovered by well-known display name.
    /// </summary>
    internal static async Task<string?> ResolveBootstrapClientAppIdAsync(
        string tenantId,
        GraphApiService? graphApiService,
        ILogger logger,
        CancellationToken ct,
        bool preferLocalConfig = false)
    {
        string? clientAppId = null;

        if (preferLocalConfig)
        {
            clientAppId = await TryGetLocalClientAppIdAsync(tenantId, logger, ct);
            if (!string.IsNullOrWhiteSpace(clientAppId))
                logger.LogDebug("Using client app ID from local a365.config.json (tenant matches).");
        }

        // Prefer the well-known first-party Agent 365 CLI application. A customer tenant may
        // contain only the manager-created service principal for this app (no local application
        // object), so resolve/validate its presence via /servicePrincipals — never
        // /applications — to avoid incorrectly falling through to the custom-app creation prompt.
        if (string.IsNullOrWhiteSpace(clientAppId) && graphApiService != null)
        {
            logger.LogDebug("Checking for the first-party Agent 365 CLI application ({AppId})...",
                AuthenticationConstants.WellKnownClientAppId);
            var firstPartyLookup = await graphApiService.LookupServicePrincipalByAppIdWithResponseAsync(
                tenantId, AuthenticationConstants.WellKnownClientAppId, ct);
            if (firstPartyLookup is null || !firstPartyLookup.IsSuccess)
            {
                throw ClientAppValidationException.FirstPartyServicePrincipalLookupFailed(
                    AuthenticationConstants.WellKnownClientAppId,
                    tenantId,
                    firstPartyLookup?.FailureReason ?? "Service-principal lookup returned no result.");
            }

            if (!string.IsNullOrWhiteSpace(firstPartyLookup.ServicePrincipalId))
            {
                logger.LogInformation("Using the first-party Agent 365 CLI application ({AppId}).",
                    AuthenticationConstants.WellKnownClientAppId);
                return AuthenticationConstants.WellKnownClientAppId;
            }
        }

        if (string.IsNullOrWhiteSpace(clientAppId) && graphApiService != null)
        {
            logger.LogInformation("Resolving client app by display name \"{Name}\"...",
                AuthenticationConstants.WellKnownClientAppDisplayName);
            clientAppId = await graphApiService.FindApplicationByDisplayNameAsync(
                tenantId,
                AuthenticationConstants.WellKnownClientAppDisplayName,
                ct);
        }

        if (string.IsNullOrWhiteSpace(clientAppId))
        {
            if (graphApiService == null)
                return null;

            logger.LogInformation("App \"{AppName}\" was not found in tenant {TenantId}.",
                AuthenticationConstants.WellKnownClientAppDisplayName, tenantId);

            logger.LogInformation("Checking tenant permissions...");
            var adminCheck = await graphApiService.IsCurrentUserAdminAsync(tenantId, ct);
            var isAdmin = adminCheck == Models.RoleCheckResult.HasRole;

            // Bail out before any blocking prompt if the user has already requested cancellation.
            ct.ThrowIfCancellationRequested();

            string? entered;
            if (isAdmin)
            {
                Console.Write("Enter a client app ID, or [C] to create one: ");
                entered = ConsoleHelper.ReadLineCancellable(ct)?.Trim();

                if (string.Equals(entered, "C", StringComparison.OrdinalIgnoreCase))
                    return await CreateAndConsentClientAppAsync(tenantId, graphApiService, logger, ct);
            }
            else
            {
                Console.Write("Enter the client app ID: ");
                entered = ConsoleHelper.ReadLineCancellable(ct)?.Trim();
            }

            if (string.IsNullOrWhiteSpace(entered))
            {
                logger.LogInformation("Client app ID entry cancelled.");
                return null;
            }

            logger.LogInformation("Verifying client app ID...");
            if (!await graphApiService.ApplicationExistsByAppIdAsync(tenantId, entered, ct))
            {
                logger.LogError("App ID '{AppId}' was not found in tenant '{TenantId}'. Check the ID and try again.",
                    entered, tenantId);
                return null;
            }

            clientAppId = entered;
        }

        return clientAppId;
    }

    private static async Task<string?> CreateAndConsentClientAppAsync(
        string tenantId,
        GraphApiService graphApiService,
        ILogger logger,
        CancellationToken ct)
    {
        logger.LogInformation("Creating app registration '{Name}'...",
            AuthenticationConstants.WellKnownClientAppDisplayName);

        var (appId, spId) = await graphApiService.CreateCliClientAppAsync(
            tenantId, AuthenticationConstants.WellKnownClientAppDisplayName, ct);

        if (string.IsNullOrWhiteSpace(appId))
        {
            logger.LogError("App creation failed. Check errors above.");
            return null;
        }

        logger.LogInformation("App created: {AppId}", appId);

        // Show all required permissions and ask for consent confirmation.
        var consentScopes = AuthenticationConstants.RequiredClientAppPermissions;

        logger.LogInformation("The following permissions will be granted on behalf of all users:");
        logger.LogInformation("  Microsoft Graph / Agent 365 API:");
        foreach (var scope in consentScopes)
            logger.LogInformation("    - {Scope}", scope);

        Console.Write("Grant admin consent for these permissions? [y/N]: ");
        var consentChoice = ConsoleHelper.ReadLineCancellable(ct)?.Trim().ToUpperInvariant();

        if (consentChoice != "Y")
        {
            logger.LogInformation("Admin consent skipped. Grant consent manually in the Entra portal and run 'a365 setup requirements' again.");
            return appId;
        }

        if (string.IsNullOrWhiteSpace(spId))
        {
            logger.LogWarning("Service principal not found for the new app — cannot grant admin consent automatically.");
            logger.LogWarning("Grant consent manually in the Entra portal after the SP propagates.");
            return appId;
        }

        logger.LogInformation("Granting admin consent...");
        var graphSpId = await graphApiService.LookupServicePrincipalByAppIdAsync(
            tenantId, AuthenticationConstants.MicrosoftGraphResourceAppId, ct,
            AuthenticationConstants.RequiredPermissionGrantScopes);

        if (string.IsNullOrWhiteSpace(graphSpId))
        {
            logger.LogWarning("Microsoft Graph service principal not found in tenant {TenantId} — admin consent could not be granted.", tenantId);
            return appId;
        }

        var granted = await graphApiService.CreateOrUpdateOauth2PermissionGrantAsync(
            tenantId, spId, graphSpId, consentScopes, ct,
            AuthenticationConstants.RequiredPermissionGrantScopes);

        if (granted)
            logger.LogInformation("Admin consent granted. Run 'a365 setup requirements' again to verify.");
        else
            logger.LogWarning("Admin consent could not be granted. Grant consent manually in the Entra portal and run 'a365 setup requirements' again.");

        return appId;
    }

    private static async Task<string?> TryGetLocalClientAppIdAsync(
        string tenantId,
        ILogger logger,
        CancellationToken ct)
    {
        var localStaticConfigPath = Path.Combine(Environment.CurrentDirectory, ConfigConstants.DefaultConfigFileName);
        if (!File.Exists(localStaticConfigPath))
            return null;

        try
        {
            var staticJson = await File.ReadAllTextAsync(localStaticConfigPath, ct);
            using var staticDoc = JsonDocument.Parse(staticJson);
            var staticRoot = staticDoc.RootElement;
            var configTenantId = GetJsonString(staticRoot, "tenantId");
            var configClientAppId = GetJsonString(staticRoot, "clientAppId");
            return string.Equals(configTenantId, tenantId, StringComparison.OrdinalIgnoreCase) &&
                   !string.IsNullOrWhiteSpace(configClientAppId)
                ? configClientAppId
                : null;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not parse {Path} for clientAppId.", localStaticConfigPath);
            return null;
        }
    }

    internal static string? GetJsonString(JsonElement element, string key) =>
        element.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;

    /// <summary>
    /// Fixed permission specs for the non-DW admin consent flow.
    /// Observability API includes both permission types when requested. Defender follows the
    /// selected auth mode. Power Platform API requires Delegated only.
    /// Extend this list or pass an override to <see cref="LogNonDwAdminConsentInstructions"/>
    /// when additional APIs are required (e.g. dynamic MCP scopes, custom permissions).
    /// </summary>
    internal static readonly IReadOnlyList<(string ResourceName, string ResourceAppId, string Scope, string PermissionType)> NonDwAdminConsentSpecs =
        GetNonDwAdminConsentSpecs("prod");

    internal static IReadOnlyList<(string ResourceName, string ResourceAppId, string Scope, string PermissionType)> GetNonDwAdminConsentSpecs(
        string? environment,
        DefenderPermissionMode defenderPermissionMode = DefenderPermissionMode.Both)
        => BuildNonDwAdminConsentSpecs(
            ConfigConstants.GetObservabilityApiAppId(environment),
            defenderPermissionMode);

    private static IReadOnlyList<(string ResourceName, string ResourceAppId, string Scope, string PermissionType)> BuildNonDwAdminConsentSpecs(
        string observabilityAppId,
        DefenderPermissionMode defenderPermissionMode = DefenderPermissionMode.Both)
    {
        var specs = new List<(string ResourceName, string ResourceAppId, string Scope, string PermissionType)>
        {
            ("Observability API",  observabilityAppId, ConfigConstants.ObservabilityApiOtelWriteScope,                    "Application"),
            ("Observability API",  observabilityAppId, ConfigConstants.ObservabilityApiOtelWriteScope,                    "Delegated"),
            ("Power Platform API", PowerPlatformConstants.PowerPlatformApiResourceAppId, PowerPlatformConstants.PermissionNames.ConnectivityConnectionsRead, "Delegated"),
        };

        if (defenderPermissionMode is DefenderPermissionMode.Application or DefenderPermissionMode.Both)
            specs.Insert(2, ("Defender API", ConfigConstants.DefenderApiAppId, ConfigConstants.DefenderApiRealtimeProtectionScope, "Application"));
        if (defenderPermissionMode is DefenderPermissionMode.Delegated or DefenderPermissionMode.Both)
            specs.Insert(defenderPermissionMode == DefenderPermissionMode.Both ? 3 : 2,
                ("Defender API", ConfigConstants.DefenderApiAppId, ConfigConstants.DefenderApiRealtimeProtectionScope, "Delegated"));

        return specs;
    }

    /// <summary>
    /// Logs step-by-step instructions for a Global Administrator to grant admin consent
    /// for the blueprint app, with two options: Entra portal and PowerShell.
    /// <para>
    /// Defaults to <see cref="NonDwAdminConsentSpecs"/> (Observability, Defender, and Power Platform APIs).
    /// Pass an explicit <paramref name="specs"/> list to support dynamic or extended permission sets.
    /// </para>
    /// </summary>
    internal static void LogNonDwAdminConsentInstructions(
        ILogger logger,
        string blueprintId,
        IReadOnlyList<(string ResourceName, string ResourceAppId, string Scope, string PermissionType)>? specs = null,
        string? tenantId = null,
        string? environment = null)
    {
        specs ??= GetNonDwAdminConsentSpecs(
            environment ?? Environment.GetEnvironmentVariable("A365_ENVIRONMENT") ?? "prod");
        var delegatedSpecs = specs.Where(s => s.PermissionType == "Delegated").ToList();

        var directLink = $"https://entra.microsoft.com/#view/Microsoft_AAD_RegisteredApps/ApplicationMenuBlade/~/CallAnAPI/appId/{blueprintId}/isMSAApp~/false";

        logger.LogInformation("     Option A — Entra portal:");
        logger.LogInformation("       1. Sign in as {Roles} and open:", AuthenticationConstants.DelegatedGrantRequiredRoles);
        logger.LogInformation("            {Link}", directLink);
        logger.LogInformation("       2. Add the following permissions (click 'Add a permission' for each):");
        foreach (var group in delegatedSpecs.GroupBy(s => (s.ResourceName, s.ResourceAppId, s.Scope)))
            logger.LogInformation(
                "            - {ResourceName,-20}: {Scope} (Delegated, app ID: {ResourceAppId})",
                group.Key.ResourceName,
                group.Key.Scope,
                group.Key.ResourceAppId);
        logger.LogInformation("       3. Click 'Grant admin consent for your organization' and confirm");

        logger.LogInformation("");
        logger.LogInformation("     To share with your {Roles}:", AuthenticationConstants.DelegatedGrantRequiredRoles);
        logger.LogInformation("       Blueprint : {BlueprintId}", blueprintId);
        if (!string.IsNullOrWhiteSpace(tenantId))
            logger.LogInformation("       Tenant    : {TenantId}", tenantId);
        logger.LogInformation("       Grant admin consent: {Link}", directLink);
    }

    /// <summary>
    /// Display verification URLs after successful setup
    /// </summary>
    public static async Task DisplayVerificationInfoAsync(FileInfo setupConfigFile, ILogger logger)
    {
        try
        {
            var baseDir = setupConfigFile.DirectoryName ?? Environment.CurrentDirectory;
            var generatedConfigPath = Path.Combine(baseDir, "a365.generated.config.json");
            
            if (!File.Exists(generatedConfigPath))
            {
                logger.LogWarning("Generated config not found - skipping verification info");
                return;
            }

            using var stream = File.OpenRead(generatedConfigPath);
            using var doc = await JsonDocument.ParseAsync(stream);
            var root = doc.RootElement;

            var urls = new List<(string Label, string Url)>();

            // Entra ID Application
            if (root.TryGetProperty("agentBlueprintId", out var blueprintProp) && !string.IsNullOrWhiteSpace(blueprintProp.GetString()))
            {
                urls.Add(("Entra ID Application", $"https://portal.azure.com/#view/Microsoft_AAD_RegisteredApps/ApplicationMenuBlade/~/Overview/appId/{blueprintProp.GetString()}"));
            }

            if (urls.Count == 0)
                return;

            logger.LogInformation("");
            logger.LogInformation("Verification URLs:");

            foreach (var (label, url) in urls)
            {
                logger.LogInformation("{Label}: {Url}", label, url);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not display verification info: {Message}", ex.Message);
        }
    }

    /// <summary>
    /// Display comprehensive setup summary showing what succeeded and what failed.
    /// The DW vs non-DW branch is determined solely by <see cref="SetupResults.IsNonDwBlueprintFlow"/>,
    /// which both orchestrators set explicitly — there is no separate caller-supplied flag.
    /// </summary>
    public static void DisplaySetupSummary(SetupResults results, ILogger logger, string? graphBaseUrl = null)
    {
        var resolvedGraphBaseUrl = ConfigConstants.NormalizeGraphBaseUrl(graphBaseUrl);
        var observabilityResourceAppId =
            results.ObservabilityResourceAppId ?? ConfigConstants.ObservabilityApiAppId;
        var isNonDw = results.IsNonDwBlueprintFlow;
        var isBlueprintOnly = results.IsBlueprintOnlyFlow;
        // Which row groups this run actually performs. Blueprint-only ('setup blueprint') stops after
        // Graph consent + inheritable permissions, so it shows neither the agent rows nor endpoint/settings.
        var showAgentIdentityAndRegistration = isNonDw && !isBlueprintOnly;
        var showEndpointAndProjectSettings = !isBlueprintOnly;
        var notRun = "not run (previous step failed)";

        logger.LogInformation("");
        logger.LogInformation("Setup Summary");
        logger.LogInformation("");

        // Intent: derived from the user's --authmode choice (non-DW only). DW does not use --authmode
        // — EffectiveAuthMode is null for DW and the DW-vs-non-DW branch is taken from IsNonDwBlueprintFlow.
        var isBothMode = results.EffectiveAuthMode == Models.AuthMode.Both;
        var isS2sOnlyMode = results.EffectiveAuthMode == Models.AuthMode.S2s;

        // Per-grant outcomes — single-purpose enums, one writer per field.
        var tenantConsentGranted    = results.TenantWideConsentOutcome      == Models.GrantOutcome.Granted;
        var tenantConsentUnverified    = results.TenantWideConsentOutcome      == Models.GrantOutcome.Unverified;
        var blueprintS2sGranted     = results.BlueprintS2SOutcome           == Models.GrantOutcome.Granted;
        var blueprintS2sFailed      = results.BlueprintS2SOutcome           == Models.GrantOutcome.Failed;
        var agentIdS2sGranted       = results.AgentIdentityS2SOutcome       == Models.GrantOutcome.Granted;
        var agentIdS2sFailed        = results.AgentIdentityS2SOutcome       == Models.GrantOutcome.Failed;
        var agentIdDelegatedGranted = results.AgentIdentityDelegatedOutcome == Models.GrantOutcome.Granted;
        var agentIdDelegatedFailed  = results.AgentIdentityDelegatedOutcome == Models.GrantOutcome.Failed;

        // "Was S2S attempted in this run?"
        //   - DW: PerformS2SGrantsAsync (admin-only) writes BlueprintS2SOutcome; non-attempted = NotApplicable.
        //   - Non-DW: GrantOrInstructAgentIdentityAppPermissionsAsync runs only for S2s or Both mode and writes AgentIdentityS2SOutcome.
        // Either non-NotApplicable outcome means "the S2S path actually executed".
        var isS2SFlow = blueprintS2sGranted || blueprintS2sFailed || agentIdS2sGranted || agentIdS2sFailed;

        // For row-label and "completed" gates, the "S2S" outcome of interest depends on flow:
        //   - Non-DW reports the agent-identity S2S outcome (the user-facing intent).
        //   - DW reports the blueprint S2S outcome.
        var s2sOk     = isNonDw ? (agentIdS2sGranted && !blueprintS2sFailed) : blueprintS2sGranted;
        // Non-DW now also stamps the blueprint with permissions, so the blueprint S2S grant
        // may run even in the non-DW flow. Surface its failure as a pending action so the
        // Action Required block emits a PowerShell snippet to retry — otherwise the warning
        // text alone leaves the operator without an actionable remediation.
        var s2sFailed = blueprintS2sFailed || (isNonDw && agentIdS2sFailed);

        // Delegated success: either tenant-wide consent (DW or non-DW blueprint inheritable scopes)
        // or principal-scoped grants on the agent identity (non-DW path).
        var delegatedOk = tenantConsentGranted || tenantConsentUnverified || agentIdDelegatedGranted;
        var reportTenantWideDelegatedConsent = !isNonDw || (isBothMode && !agentIdDelegatedGranted);

        var permissionGrantsCompleted = isS2SFlow
            ? s2sOk && (!isBothMode || delegatedOk)
            : delegatedOk;
        var permissionGrantsPending = isS2SFlow
            ? s2sFailed
            : !permissionGrantsCompleted && results.BatchPermissionsPhase2Completed;
        // Tenant-wide consent is applicable:
        //   - DW: always (the DW path is built on tenant-wide AllPrincipals consent).
        //   - Non-DW: only when the auth mode is Obo or Both (S2s-only relies on app role assignments, no delegated consent).
        var delegatedConsentApplicable = isNonDw ? !isS2sOnlyMode : true;
        // A non-admin run leaves TenantWideConsentOutcome=Failed and produces a consent URL via
        // ApplyConsentUrlsIfNeeded that the user must hand off to a privileged admin. Independent of
        // whether S2S also ran — the URL covers the delegated scopes regardless.
        var pendingAdminAction = delegatedConsentApplicable && !tenantConsentGranted && !tenantConsentUnverified && results.BatchPermissionsPhase2Completed;
        // Per-principal OAuth2 grants on the agent identity SP and the tenant-wide consent URL both
        // ultimately deliver the same Obs+PP delegated scopes to the agent's runtime token. When the
        // admin consent URL hand-off is already pending, the per-principal PowerShell block is
        // redundant — once the admin completes the URL, the agent identity inherits the consent.
        // Only surface the per-principal instructions when the admin URL is not also pending
        // (e.g. admin already granted tenant consent but the per-principal call still failed).
        var pendingDelegatedAction = agentIdDelegatedFailed && !pendingAdminAction;
        var pendingS2SAction = permissionGrantsPending && isS2SFlow;
        // Some configurations can have no application-role specs. Say so explicitly; otherwise
        // an s2s-only row can fall through to delegated wording with no matching action item.
        var noS2SAppRolesToGrant = isNonDw && (isS2sOnlyMode || isBothMode) && results.NoS2SAppRolesToGrant && !isS2SFlow;

        if (results.PermissionGrantsSkipped && isNonDw)
        {
            // --agent-registration-only: single focused block showing only the registration outcome.
            if (results.AgentIdentityFailed)
            {
                logger.LogError(DryRunRow("  Agent Registration") + "not attempted — agent identity not found (run 'a365 setup all' to create it first)");
            }
            else if (results.AgentInstanceRegistered)
            {
                var verb = (results.AgentRegistrationAlreadyExisted ? "reused" : "registered").PadRight(12);
                logger.LogInformation(DryRunRow("  Agent Registration") + verb + "'{Name}'",
                    results.AgentRegistrationDisplayName ?? "unknown");
                var sub = new string(' ', DryRunValCol);
                logger.LogInformation(sub + "Registration ID:  {Id}", results.AgentInstanceId ?? "unknown");
                logger.LogInformation(sub + "Agent identity:   {Id}", results.AgentIdentityId ?? "unknown");
                if (!string.IsNullOrWhiteSpace(results.BlueprintId))
                    logger.LogInformation(sub + "Blueprint:        {Id}", results.BlueprintId);
            }
            else if (results.AgentRegistrationFailed)
                logger.LogError(DryRunRow("  Agent Registration") + "failed — see errors");
        }
        else
        {
        // ── Numbered step rows — mirrors the dry-run step list ─────────────────
        // Non-DW omits the Azure hosting step, so all steps after 1 are shifted down by 1.
        var s = isNonDw ? 0 : 1; // step offset: non-DW steps start at 2 (blueprint), DW at 3

        // 1. Prerequisites
        logger.LogInformation(DryRunRow(1, "Prerequisites") + (results.PrerequisitesSkipped ? "skipped" : "validated"));

        // 2. Azure hosting (DW only — not applicable for non-DW blueprint flow)
        if (!isNonDw)
        {
            if (results.InfrastructureSkipped)
                logger.LogInformation(DryRunRow(2, "Azure hosting") + "skipped");
            else if (results.InfrastructureCreated)
                logger.LogInformation(DryRunRow(2, "Azure hosting") + (results.InfrastructureAlreadyExisted ? "reused" : "provisioned"));
            else
                logger.LogError(DryRunRow(2, "Azure hosting") + "failed");
        }

        // Blueprint: step 2 (non-DW) or step 3 (DW)
        if (results.BlueprintCreated)
        {
            var bpStatus = results.BlueprintAlreadyExisted ? "reused" : "created";
            if (!results.BlueprintServicePrincipalCreated)
                logger.LogWarning(DryRunRow(2 + s, "Blueprint") + "{Status} (service principal failed — see warnings)   '{Name}' (ID: {Id})",
                    bpStatus, results.BlueprintDisplayName ?? "unknown", results.BlueprintId ?? "unknown");
            else
                logger.LogInformation(DryRunRow(2 + s, "Blueprint") + "{Status}   '{Name}' (ID: {Id})",
                    bpStatus, results.BlueprintDisplayName ?? "unknown", results.BlueprintId ?? "unknown");
        }
        else if (results.BlueprintFailed)
            logger.LogError(DryRunRow(2 + s, "Blueprint") + "failed");

        // Inheritable Permissions: step 3 (non-DW) or step 4 (DW). Same concept, same Blueprint API
        // call (SetInheritablePermissionsAsync) for both flows, so the label is unified.
        // Gate the "configured" status on Phase 2 (actual inheritance write) rather than Phase 1
        // (just SP resolution + token warm-up). Phase 1 configures nothing on the blueprint; reporting
        // "configured" when only Phase 1 completed misleads non-admin users whose Phase 2 silently
        // 403'd into thinking inheritance is set.
        var permsLabel = "Inheritable Permissions";
        if (results.BlueprintFailed)
            logger.LogInformation(DryRunRow(3 + s, permsLabel) + notRun);
        else if (results.BatchPermissionsPhase2Completed)
        {
            // Mirror the "already granted" idempotency wording used by the Blueprint Permission
            // Grants row: distinguish a re-run where every inheritable-permissions entry was
            // already in place ("already configured") from a first-time write ("configured").
            // Without this distinction the summary makes idempotent re-runs look identical to
            // first-time setup even when the per-resource log lines above show "already configured".
            var verb = results.InheritablePermissionsAlreadyExisted ? "already configured" : "configured";
            logger.LogInformation(DryRunRow(3 + s, permsLabel) + verb);
        }
        else if (results.BatchPermissionsPhase1Completed)
            logger.LogWarning(DryRunRow(3 + s, permsLabel) + "PENDING — see Action Required");

        // Non-DW only: Blueprint Permission Grants comes BEFORE Agent identity so all
        // blueprint-side rows (2 Blueprint, 3 Inheritable Permissions, 4 Blueprint Permission
        // Grants) are grouped together. The consent URL printed for non-admin runs targets the
        // blueprint app, so this row belongs in the blueprint section, not the agent-identity
        // section. For DW the step number is 4+s=5 (no Agent identity step in DW).
        var permGrantStep = isNonDw ? 4 : 4 + s;
        if (results.BlueprintFailed)
            logger.LogInformation(DryRunRow(permGrantStep, "Blueprint Permission Grants") + notRun);
        else if (results.PermissionGrantsSkipped)
            logger.LogInformation(DryRunRow(permGrantStep, "Blueprint Permission Grants") + "skipped (--agent-registration-only)");
        else if (noS2SAppRolesToGrant && isS2sOnlyMode)
            logger.LogInformation(DryRunRow(permGrantStep, "Blueprint Permission Grants") + "not required  (no S2S app roles to grant)");
        else if (isS2SFlow && s2sOk && (!reportTenantWideDelegatedConsent || tenantConsentGranted))
        {
            var s2sVerb = results.BlueprintS2SAlreadyAssigned
                          && (reportTenantWideDelegatedConsent
                              ? results.TenantWideConsentAlreadyExisted
                              : !isBothMode || !agentIdDelegatedGranted || results.AgentIdentityDelegatedAlreadyExisted)
                ? "already granted"
                : "granted";
            var oboAlso = isBothMode && agentIdDelegatedGranted;
            var label = reportTenantWideDelegatedConsent
                ? $"{s2sVerb}  S2S app roles + tenant-wide delegated"
                : oboAlso
                    ? $"{s2sVerb}  S2S app roles + developer-scoped delegated on agent identity"
                    : $"{s2sVerb}  S2S app roles";
            logger.LogInformation(DryRunRow(permGrantStep, "Blueprint Permission Grants") + label);
        }
        else if (agentIdDelegatedGranted)
            logger.LogInformation(DryRunRow(permGrantStep, "Blueprint Permission Grants") + "granted  developer-scoped delegated on agent identity");
        else if (pendingDelegatedAction)
            logger.LogWarning(DryRunRow(permGrantStep, "Blueprint Permission Grants") + "PENDING — see Action Required");
        else if (results.BatchPermissionsPhase2Completed)
        {
            // Distinguish "already granted" (consent pre-existed in the tenant) from "granted"
            // (the browser opened and consent was newly captured in this run). Drives the
            // idempotency hint in the summary so re-runs visibly indicate no work was needed.
            var delegatedLabel = tenantConsentGranted
                ? (results.TenantWideConsentAlreadyExisted
                    ? "already granted  tenant-wide delegated"
                    : "granted  tenant-wide delegated")
                : tenantConsentUnverified ? "unverified — run 'a365 query-entra inheritance' to confirm"
                : "PENDING";
            // Both mode with no app roles: this row reports only the delegated half, so name the S2S half too.
            if (noS2SAppRolesToGrant)
                delegatedLabel += "; no S2S app roles to grant";
            logger.LogInformation(DryRunRow(permGrantStep, "Blueprint Permission Grants") + delegatedLabel);
        }

        // Non-DW only: Agent identity — step 5 (after blueprint rows are grouped together)
        if (showAgentIdentityAndRegistration)
        {
            if (results.BlueprintFailed)
                logger.LogInformation(DryRunRow(5, "Agent identity") + notRun);
            else if (results.AgentIdentityCreated)
            {
                var identityVerb = (results.AgentIdentityAlreadyExisted ? "reused" : "created").PadRight(9);
                logger.LogInformation(DryRunRow(5, "Agent identity") + identityVerb + " '{Name}' (ID: {Id})",
                    results.AgentIdentityDisplayName ?? "unknown", results.AgentIdentityId ?? "unknown");
            }
            else if (results.AgentIdentityFailed)
            {
                var identityMessage = DryRunRow(5, "Agent identity") +
                    (results.AgentIdentityFailureIsError ? "failed — see errors" : "failed — see warnings");
                if (results.AgentIdentityFailureIsError)
                    logger.LogError(identityMessage);
                else
                    logger.LogWarning(identityMessage);
            }
        }

        // Non-DW only: Agent Registration — step 6
        if (showAgentIdentityAndRegistration)
        {
            if (results.BlueprintFailed)
                logger.LogInformation(DryRunRow(6, "Agent Registration") + notRun);
            else
            {
                if (results.AgentInstanceRegistered)
                {
                    var registrationVerb = (results.AgentRegistrationAlreadyExisted ? "reused" : "registered").PadRight(12);
                    logger.LogInformation(DryRunRow(6, "Agent Registration") + registrationVerb + " '{Name}' (ID: {Id})",
                        results.AgentRegistrationDisplayName ?? "unknown", results.AgentInstanceId ?? "unknown");
                }
                else if (results.AgentRegistrationFailed && results.AgentRegistrationFailureIsError)
                    logger.LogError(DryRunRow(6, "Agent Registration") + "failed — see errors");
                else if (results.AgentRegistrationFailed)
                    logger.LogWarning(DryRunRow(6, "Agent Registration") + "failed — see warnings");
            }
        }

        // Endpoint + project-settings rows are not part of standalone 'setup blueprint'.
        if (showEndpointAndProjectSettings)
        {
            // Messaging endpoint: step 6 for DW (after Permission Grants at 5),
            // step 7 for non-DW (after Agent Registration at 6).
            var endpointStep = isNonDw ? 7 : 6;
            if (results.BlueprintFailed)
            {
                logger.LogInformation(DryRunRow(endpointStep, "Messaging endpoint") + notRun);
            }
            else
            {
                switch (results.MessagingEndpointResult)
                {
                    case null:
                        logger.LogInformation(DryRunRow(endpointStep, "Messaging endpoint") + "skipped (non-M365 agent)");
                        break;
                    case Models.EndpointRegistrationResult.Created:
                        logger.LogInformation(
                            DryRunRow(endpointStep, "Messaging endpoint") + "registered   '{Endpoint}'",
                            results.MessagingEndpoint ?? "unknown");
                        break;
                    case Models.EndpointRegistrationResult.AlreadyExists:
                        logger.LogInformation(
                            DryRunRow(endpointStep, "Messaging endpoint") + "reused       '{Endpoint}'",
                            results.MessagingEndpoint ?? "unknown");
                        break;
                    case Models.EndpointRegistrationResult.SkippedContractMismatch:
                        logger.LogWarning(
                            DryRunRow(endpointStep, "Messaging endpoint") + "manual config required — see Action Required");
                        break;
                    case Models.EndpointRegistrationResult.Failed:
                    default:
                        if (string.Equals(results.MessagingEndpointFailureReason, MessagingEndpointFailureReasons.NotOwner, StringComparison.Ordinal))
                        {
                            logger.LogWarning(DryRunRow(endpointStep, "Messaging endpoint") + "failed (not blueprint owner) — see Action Required");
                        }
                        else if (string.Equals(results.MessagingEndpointFailureReason, MessagingEndpointFailureReasons.BlueprintMissing, StringComparison.Ordinal))
                        {
                            logger.LogWarning(DryRunRow(endpointStep, "Messaging endpoint") + "not attempted (blueprint creation failed) — see Action Required");
                        }
                        else if (string.Equals(results.MessagingEndpointFailureReason, MessagingEndpointFailureReasons.NotConfigured, StringComparison.Ordinal))
                        {
                            // Deferred, not failed: the endpoint is a post-deploy artifact. Render it as an
                            // expected pending step (informational, not a warning) with a single pointer below.
                            logger.LogInformation(DryRunRow(endpointStep, "Messaging endpoint") + "deferred — configure after you deploy (see Next steps)");
                        }
                        else
                        {
                            logger.LogWarning(DryRunRow(endpointStep, "Messaging endpoint") + "failed — see Action Required");
                        }
                        break;
                }
            }

            // Project settings: step 8 for non-DW, step 7 for DW (pushed down by the messaging endpoint row).
            var settingsStep = isNonDw ? 8 : 7;
            if (results.BlueprintFailed)
                logger.LogInformation(DryRunRow(settingsStep, "Project settings") + notRun);
            else if (results.ProjectSettingsWritten)
                logger.LogInformation(DryRunRow(settingsStep, "Project settings") + "written");
            else if (results.ProjectSettingsBlocked)
                logger.LogWarning(DryRunRow(settingsStep, "Project settings") + "skipped — see warnings");
        }

        } // end full step table

        // ── Action Required ────────────────────────────────────────────────────
        var messagingEndpointManualRequired =
            results.MessagingEndpointResult == Models.EndpointRegistrationResult.SkippedContractMismatch;
        // A missing endpoint (NotConfigured) is deferred, not an action: the endpoint is a post-deploy
        // artifact. It is surfaced once in the Next steps block below, never as an Action Required item,
        // and does not downgrade the overall status line.
        var messagingEndpointDeferred =
            results.MessagingEndpointResult == Models.EndpointRegistrationResult.Failed
            && string.Equals(results.MessagingEndpointFailureReason, MessagingEndpointFailureReasons.NotConfigured, StringComparison.Ordinal);
        var messagingEndpointFailureRequired =
            results.MessagingEndpointResult == Models.EndpointRegistrationResult.Failed
            && !messagingEndpointDeferred;
        var hasMissingSpActions = results.MissingSpActions.Count > 0;
        var hasActionRequired = pendingAdminAction || tenantConsentUnverified || results.ClientSecretManualActionRequired || pendingS2SAction || pendingDelegatedAction || messagingEndpointManualRequired || messagingEndpointFailureRequired || hasMissingSpActions;
        if (hasActionRequired)
        {
            var blueprintAppId = results.BlueprintId ?? "<blueprint-app-id>";
            var consentUrl = results.AdminConsentUrl ?? results.CombinedConsentUrl;

            logger.LogInformation("");
            logger.LogInformation("Action Required:");
            int actionCount = 0;
            if (results.ClientSecretManualActionRequired)
            {
                actionCount++;
                logger.LogInformation("  {N}. Client secret — create manually in the Entra portal for app {AppId}.", actionCount, results.BlueprintId ?? "<blueprint-app-id>");
                logger.LogInformation("     Add it to a365.generated.config.json as 'agentBlueprintClientSecret', then re-run setup.");
                logger.LogInformation("     See: https://learn.microsoft.com/en-us/entra/identity-platform/how-to-add-credentials");
            }
            LogMissingSpActions(logger, results.MissingSpActions, ref actionCount);
            if (pendingAdminAction)
            {
                actionCount++;
                var adminCmdBlueprintId = results.BlueprintId ?? "<blueprint-id>";

                // Defensive fallback: a non-DW run with no consent URL means ApplyConsentUrlsIfNeeded
                // either short-circuited or was never called. Print the portal walkthrough so the user
                // can still complete the hand-off manually.
                if (isNonDw && string.IsNullOrWhiteSpace(consentUrl))
                {
                    logger.LogInformation("  {N}. Permission Grants — must be granted by {Roles} in the Entra portal:", actionCount, AuthenticationConstants.DelegatedGrantRequiredRoles);
                    var defenderPermissionMode = results.EffectiveAuthMode switch
                    {
                        Models.AuthMode.S2s => DefenderPermissionMode.Application,
                        Models.AuthMode.Both => DefenderPermissionMode.Both,
                        _ => DefenderPermissionMode.Delegated,
                    };
                    var consentSpecs = BuildNonDwAdminConsentSpecs(
                        observabilityResourceAppId,
                        defenderPermissionMode);
                    if (results.ObservabilityPermissionsSkipped)
                        consentSpecs = consentSpecs.Where(s => !ConfigConstants.IsObservabilityApiAppId(s.ResourceAppId)).ToList();
                    LogNonDwAdminConsentInstructions(
                        logger,
                        adminCmdBlueprintId,
                        specs: consentSpecs,
                        tenantId: results.TenantId);
                }
                else
                {
                    // Standard hand-off block — used for DW (always) and for non-DW when Slice 5a produced a URL.
                    logger.LogInformation("  {N}. Permission Grants — forward the following to {Roles}:", actionCount, AuthenticationConstants.DelegatedGrantRequiredRoles);
                    logger.LogInformation("");
                    logger.LogInformation("     Blueprint : {BlueprintId}", adminCmdBlueprintId);
                    if (!string.IsNullOrWhiteSpace(results.TenantId))
                        logger.LogInformation("     Tenant    : {TenantId}", results.TenantId);
                    if (!string.IsNullOrWhiteSpace(consentUrl))
                        logger.LogInformation("     Consent URL: {ConsentUrl}", consentUrl);
                }
            }
            if (tenantConsentUnverified)
            {
                actionCount++;
                var consentUrlForVerify = results.AdminConsentUrl;
                logger.LogInformation("  {N}. Verify delegated permissions — the browser consent completed, but the CLI could not confirm the grants.", actionCount);
                logger.LogInformation("     Run 'a365 query-entra inheritance' to verify permissions are in place.");
                if (!string.IsNullOrWhiteSpace(consentUrlForVerify))
                    logger.LogInformation("     If missing, re-grant at: {ConsentUrl}", consentUrlForVerify);
            }
            if (pendingS2SAction)
            {
                // One hand-off per failed target. Non-DW can fail on both in one run (blueprint stamping,
                // then the agent identity grant), and each hand-off lists only the app roles that target
                // did not receive; never assume a particular role.
                var s2sTargets = new List<(bool IsAgentIdentity, List<ResourcePermissionSpec> Specs)>();
                if (isNonDw && agentIdS2sFailed)
                    s2sTargets.Add((true, results.PendingAgentIdentityAppRoleSpecs.Where(spec => spec.AppRoleScopes is { Length: > 0 }).Distinct().ToList()));
                if (blueprintS2sFailed)
                    s2sTargets.Add((false, results.PendingBlueprintAppRoleSpecs.Where(spec => spec.AppRoleScopes is { Length: > 0 }).Distinct().ToList()));
                foreach (var (isAgentIdentityTarget, pendingAppRoleSpecs) in s2sTargets)
                {
                    actionCount++;
                    var pendingResourceNames = pendingAppRoleSpecs
                        .Select(spec => spec.ResourceName)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    var s2sHeading = pendingResourceNames.Count == 1 ? $"{pendingResourceNames[0]} S2S app role" : "S2S app roles";
                    var targetSuffix = s2sTargets.Count > 1 ? (isAgentIdentityTarget ? " on the agent identity" : " on the blueprint") : "";
                    logger.LogInformation("");
                    logger.LogInformation("  {N}. {Heading}{Target} (PowerShell):", actionCount, s2sHeading, targetSuffix);
                    logger.LogInformation("     Required role: {Roles}", AuthenticationConstants.S2SGrantRequiredRoles);
                    if (pendingAppRoleSpecs.Count == 0)
                    {
                        // Defensive: every writer of a failed S2S outcome records the specs it could not assign.
                        logger.LogInformation("     Re-run 'a365 setup all' as {Roles} to assign the app roles reported in the setup output above.", AuthenticationConstants.S2SGrantRequiredRoles);
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(results.TenantId))
                        logger.LogInformation("       Connect-MgGraph -TenantId '{TenantId}' -Scopes 'AppRoleAssignment.ReadWrite.All','Application.Read.All'", results.TenantId);
                    else
                        logger.LogInformation("       Connect-MgGraph -Scopes 'AppRoleAssignment.ReadWrite.All','Application.Read.All'");

                    // The agent identity grant targets its SP object ID directly; the blueprint grant
                    // looks the blueprint SP up by app ID.
                    var agentSpId = results.AgentIdentityId ?? "<agent-identity-sp-object-id>";
                    if (isAgentIdentityTarget)
                        logger.LogInformation("       $agentSpId = '{AgentSpId}'", agentSpId);
                    else
                        logger.LogInformation("       $bp  = Get-MgServicePrincipal -Filter \"appId eq '{BlueprintAppId}'\"", blueprintAppId);

                    foreach (var spec in pendingAppRoleSpecs)
                    {
                        if (pendingResourceNames.Count > 1)
                            logger.LogInformation("       # {ResourceName}", spec.ResourceName);
                        logger.LogInformation("       $res = Get-MgServicePrincipal -Filter \"appId eq '{ResourceAppId}'\"", spec.ResourceAppId);
                        foreach (var role in spec.AppRoleScopes!)
                        {
                            logger.LogInformation("       $rid = ($res.AppRoles | Where-Object {{ $_.Value -eq '{Role}' }}).Id", role);
                            if (isAgentIdentityTarget)
                                logger.LogInformation("       New-MgServicePrincipalAppRoleAssignment -ServicePrincipalId $agentSpId -PrincipalId $agentSpId -ResourceId $res.Id -AppRoleId $rid");
                            else
                                logger.LogInformation("       New-MgServicePrincipalAppRoleAssignment -ServicePrincipalId $bp.Id -PrincipalId $bp.Id -ResourceId $res.Id -AppRoleId $rid");
                        }
                    }
                    logger.LogInformation("");

                    if (isAgentIdentityTarget)
                    {
                        if (!string.IsNullOrWhiteSpace(results.TenantId))
                            logger.LogInformation("     Tenant        : {TenantId}", results.TenantId);
                        logger.LogInformation("     Agent Identity: {AgentSpId}", agentSpId);
                    }
                    else
                    {
                        logger.LogInformation("     To share with your {Roles}:", AuthenticationConstants.S2SGrantRequiredRoles);
                        logger.LogInformation("       Blueprint : {BlueprintAppId}", blueprintAppId);
                        if (!string.IsNullOrWhiteSpace(results.TenantId))
                            logger.LogInformation("       Tenant    : {TenantId}", results.TenantId);
                        logger.LogInformation("       Run the PowerShell commands listed above.");
                    }
                }
            }
            if (pendingDelegatedAction)
            {
                actionCount++;
                logger.LogInformation("  {N}. Agent identity delegated permissions (PowerShell):", actionCount);
                logger.LogInformation("     Required role: {Roles}", AuthenticationConstants.DelegatedGrantRequiredRoles);
                logger.LogInformation("");
                logger.LogInformation("     # Note: these scopes are for your PowerShell session only — they are NOT required on your CLI client app registration.");
                logger.LogInformation("     Connect-MgGraph -TenantId '{TenantId}' -Scopes 'DelegatedPermissionGrant.ReadWrite.All', 'Application.Read.All'", results.TenantId ?? "<tenant-id>");
                logger.LogInformation("");
                logger.LogInformation("     $agentSpId = '{AgentSpId}'", results.AgentIdentityId ?? "<agent-identity-sp-id>");
                logger.LogInformation("");
                if (!results.ObservabilityPermissionsSkipped)
                {
                    logger.LogInformation("     # Observability API");
                    logger.LogInformation("     $obsSp = Get-MgServicePrincipal -Filter \"appId eq '{ObsAppId}'\"", observabilityResourceAppId);
                    logger.LogInformation("     $body  = @{{ clientId = $agentSpId; consentType = 'AllPrincipals'; resourceId = $obsSp.Id; scope = '{ObsScope}' }} | ConvertTo-Json", ConfigConstants.ObservabilityApiOtelWriteScope);
                    logger.LogInformation("     Invoke-MgGraphRequest -Method POST -Uri '{GraphBaseUrl}/v1.0/oauth2PermissionGrants' -Body $body -ContentType 'application/json'", resolvedGraphBaseUrl);
                    logger.LogInformation("");
                }
                logger.LogInformation("     # Defender API");
                logger.LogInformation("     $defenderSp = Get-MgServicePrincipal -Filter \"appId eq '{DefenderAppId}'\"", ConfigConstants.DefenderApiAppId);
                logger.LogInformation("     $body  = @{{ clientId = $agentSpId; consentType = 'AllPrincipals'; resourceId = $defenderSp.Id; scope = '{DefenderScope}' }} | ConvertTo-Json", ConfigConstants.DefenderApiRealtimeProtectionScope);
                logger.LogInformation("     Invoke-MgGraphRequest -Method POST -Uri '{GraphBaseUrl}/v1.0/oauth2PermissionGrants' -Body $body -ContentType 'application/json'", resolvedGraphBaseUrl);
                logger.LogInformation("");
                logger.LogInformation("     # Power Platform API");
                logger.LogInformation("     $ppSp  = Get-MgServicePrincipal -Filter \"appId eq '{PpAppId}'\"", PowerPlatformConstants.PowerPlatformApiResourceAppId);
                logger.LogInformation("     $body  = @{{ clientId = $agentSpId; consentType = 'AllPrincipals'; resourceId = $ppSp.Id; scope = '{PpScope}' }} | ConvertTo-Json", PowerPlatformConstants.PermissionNames.ConnectivityConnectionsRead);
                logger.LogInformation("     Invoke-MgGraphRequest -Method POST -Uri '{GraphBaseUrl}/v1.0/oauth2PermissionGrants' -Body $body -ContentType 'application/json'", resolvedGraphBaseUrl);
            }
            if (messagingEndpointManualRequired)
            {
                actionCount++;
                logger.LogInformation("  {N}. Messaging endpoint — automated registration is not available for this tenant yet.", actionCount);
                logger.LogInformation("     Register it manually in the Teams Developer Portal:");
                logger.LogInformation("       {Url}", ConfigConstants.TeamsDeveloperPortalConfigureEndpointUrl);
            }
            if (messagingEndpointFailureRequired)
            {
                actionCount++;
                if (string.Equals(results.MessagingEndpointFailureReason, MessagingEndpointFailureReasons.NotOwner, StringComparison.Ordinal))
                {
                    logger.LogInformation("  {N}. Messaging endpoint — you are not an owner of the blueprint, so automated", actionCount);
                    logger.LogInformation("     registration was refused by the server. To complete this step, either:");
                    logger.LogInformation("");
                    logger.LogInformation("     A. Ask the blueprint owner to register the endpoint manually in the Teams");
                    logger.LogInformation("        Developer Portal:");
                    logger.LogInformation("          {Url}", ConfigConstants.TeamsDeveloperPortalConfigureEndpointUrl);
                    logger.LogInformation("");
                    logger.LogInformation("     B. Ask the blueprint owner to add you as a co-owner, then re-run just");
                    logger.LogInformation("        the endpoint step (no need to re-run the full setup):");
                    logger.LogInformation("          a365 setup blueprint --endpoint-only");
                }
                else if (string.Equals(results.MessagingEndpointFailureReason, MessagingEndpointFailureReasons.BlueprintMissing, StringComparison.Ordinal))
                {
                    logger.LogInformation("  {N}. Messaging endpoint — not attempted because agent blueprint creation did not", actionCount);
                    logger.LogInformation("     complete. Resolve the blueprint step (see errors above), then re-run just");
                    logger.LogInformation("     the endpoint step:");
                    logger.LogInformation("       a365 setup blueprint --endpoint-only");
                }
                else
                {
                    logger.LogInformation("  {N}. Messaging endpoint — registration failed; see the error above for details.", actionCount);
                    logger.LogInformation("     To retry after addressing the issue, re-run just the endpoint step:");
                    logger.LogInformation("       a365 setup blueprint --endpoint-only");
                    logger.LogInformation("");
                    logger.LogInformation("     Or configure the endpoint manually in the Teams Developer Portal:");
                    logger.LogInformation("       {Url}", ConfigConstants.TeamsDeveloperPortalConfigureEndpointUrl);
                }
            }
        }

        if (results.Errors.Count > 0)
        {
            logger.LogError("");
            logger.LogError("Errors:");
            foreach (var error in results.Errors)
                logger.LogError("  {Error}", error);
        }

        // ── Warnings ───────────────────────────────────────────────────────────
        if (results.Warnings.Count > 0)
        {
            logger.LogInformation("");
            logger.LogInformation("Warnings:");
            foreach (var warning in results.Warnings)
                logger.LogWarning("  {Warning}", warning);
        }

        logger.LogInformation("");

        // Overall status line
        if (results.HasErrors)
            logger.LogWarning("Setup completed with errors");
        else if (hasActionRequired)
            logger.LogWarning("Setup completed — action required before proceeding");
        else if (results.HasWarnings)
            logger.LogInformation("Setup completed successfully with warnings");
        else
            logger.LogInformation("Setup completed successfully");

        // Next steps
        var hasNextSteps = results.HasErrors
            || !string.IsNullOrEmpty(results.GraphInheritablePermissionsError)
            || !string.IsNullOrEmpty(results.FederatedCredentialError)
            || results.AgentRegistrationFailed
            || messagingEndpointDeferred
            || isBlueprintOnly;

        if (hasNextSteps)
        {
            var nextStepLines = new List<Action>();

            // Deferred messaging endpoint (NotConfigured): single, de-duplicated pointer — the endpoint
            // row above says "see Next steps" and the only detail lives here.
            if (messagingEndpointDeferred)
            {
                nextStepLines.Add(() =>
                {
                    logger.LogInformation("  Messaging endpoint — set it once your agent is deployed:");
                    logger.LogInformation("    a365 setup blueprint --endpoint-only --messaging-endpoint <https-url>");
                    logger.LogInformation("  Or register it manually in the Teams Developer Portal:");
                    logger.LogInformation("    {Url}", ConfigConstants.TeamsDeveloperPortalConfigureEndpointUrl);
                });
            }

            if (results.BatchPermissionsPhase1Completed && (!results.BatchPermissionsPhase2Completed || (!tenantConsentGranted && !pendingAdminAction)) && results.HasErrors)
                nextStepLines.Add(() => logger.LogInformation("  To retry permissions: a365 setup all"));

            if (!string.IsNullOrEmpty(results.GraphInheritablePermissionsError))
                nextStepLines.Add(() => logger.LogInformation("  To retry Graph inheritable permissions: a365 setup blueprint"));

            if (!string.IsNullOrEmpty(results.FederatedCredentialError))
            {
                nextStepLines.Add(() =>
                {
                    logger.LogInformation("  Ensure 'AgentIdentityBlueprint.ReadWrite.All' is consented, then:");
                    logger.LogInformation("    a365 setup blueprint");
                });
            }

            if (results.AgentRegistrationFailed)
                nextStepLines.Add(() => logger.LogInformation("  To retry agent registration: a365 setup all --agent-registration-only"));

            // Standalone blueprint: point to the remaining permission steps.
            if (isBlueprintOnly)
            {
                nextStepLines.Add(() => logger.LogInformation("  1. Run 'a365 setup permissions mcp' to configure MCP permissions"));
                nextStepLines.Add(() => logger.LogInformation(results.IsM365
                    ? "  2. Run 'a365 setup permissions bot' to configure Bot API, Defender, and Power Platform permissions"
                    : "  2. Run 'a365 setup permissions bot' to configure Defender and Power Platform permissions"));
            }

            if (nextStepLines.Count > 0)
            {
                logger.LogInformation("");
                logger.LogInformation("Next steps:");
                foreach (var line in nextStepLines)
                    line();
            }
        }
    }

    /// <summary>
    /// Populates <c>resourceConsents[*].consentUrl</c> in the generated config for the required
    /// resources. Called when the current user lacks the Global Administrator role so that the URLs
    /// can be saved to <c>a365.generated.config.json</c> and shared with a tenant administrator.
    /// <para>
    /// Graph, Agent 365 Tools (MCP), and Power Platform API URLs are always generated. Observability
    /// and delegated Defender URLs are generated only when their corresponding include flags are true.
    /// Messaging Bot API is included only when <paramref name="isM365"/> is true.
    /// </para>
    /// </summary>
    /// <returns>Display names of the resources for which URLs were saved.</returns>
    internal static List<string> PopulateAdminConsentUrls(
        Agent365Config config,
        string mcpResourceAppId,
        IEnumerable<string> mcpScopes,
        bool isM365 = true,
        IReadOnlyDictionary<string, string[]>? mcpScopesByAudience = null,
        IReadOnlyDictionary<string, List<string>>? mcpAudienceDisplayNames = null,
        bool includeObservability = true,
        bool includeDefenderDelegated = true)
    {
        var graphBaseUrl = ConfigConstants.GetGraphBaseUrl(config.Environment, config.GraphBaseUrl);
        var graphResourceUri = graphBaseUrl;
        var authorityHost = ConfigConstants.GetAuthorityHost(config.Environment, config.AuthorityHost);
        var observabilityResourceAppId = ConfigConstants.GetObservabilityApiAppId(config.Environment);

        var urls = BuildAdminConsentUrls(
            config.TenantId, config.AgentBlueprintId!, config.AgentApplicationScopes, mcpScopes,
            isM365, mcpScopesByAudience, mcpAudienceDisplayNames, graphResourceUri, authorityHost,
            mcpResourceAppId, observabilityResourceAppId, includeObservability, includeDefenderDelegated);

        // Clear an Observability consent URL saved by an earlier run so the admin is not asked for permissions this run skipped.
        if (!includeObservability)
            ClearSkippedObservabilityConsentUrl(config);
        if (!includeDefenderDelegated)
            ClearSkippedDefenderConsentUrl(config);

        // Map resource names to App IDs for upsert into ResourceConsents. The fixed-name
        // entries cover Graph + Bot + Obs + PP + the WorkIQ shared MCP audience. V2
        // per-server audiences (issue #429) are emitted by BuildAdminConsentUrls with
        // display names like "Agent 365 Tools (16b1878d-...)"; for those we extract the
        // appId from the display name and create one ResourceConsent per audience so
        // query-entra and the setup summary surface the right SP.
        var appIdByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Microsoft Graph"]   = AuthenticationConstants.MicrosoftGraphResourceAppId,
            ["Agent 365 Tools"]   = mcpResourceAppId,
            ["Messaging Bot API"] = ConfigConstants.MessagingBotApiAppId,
            ["Observability API"] = observabilityResourceAppId,
            ["Defender API"] = ConfigConstants.DefenderApiAppId,
            ["Power Platform API"] = PowerPlatformConstants.PowerPlatformApiResourceAppId,
        };

        var populated = new List<string>();
        foreach (var (resourceName, consentUrl) in urls)
        {
            string appId;
            if (appIdByName.TryGetValue(resourceName, out var fixedAppId))
            {
                appId = fixedAppId;
            }
            else if (TryExtractAudienceAppIdFromResourceName(resourceName, out var audienceAppId))
            {
                // V2 per-server audience — appId is embedded in the display name we generated.
                appId = audienceAppId;
            }
            else
            {
                continue;
            }

            var existing = config.ResourceConsents.FirstOrDefault(
                rc => rc.ResourceAppId.Equals(appId, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.ConsentUrl = consentUrl;
            }
            else
            {
                config.ResourceConsents.Add(new Models.ResourceConsent
                {
                    ResourceName = resourceName,
                    ResourceAppId = appId,
                    ConsentUrl = consentUrl,
                    ConsentGranted = false,
                });
            }
            populated.Add(resourceName);
        }
        return populated;
    }

    /// <summary>
    /// Parses display names produced by <see cref="BuildAdminConsentUrls"/> for V2
    /// per-server audiences, e.g. <c>"Agent 365 Tools (16b1878d-62c7-4009-aa25-68989d63bbad)"</c>
    /// or the per-server form <c>"mcp_MailTools (16b1878d-...)"</c>. Prefix-agnostic so the
    /// extractor keeps working after BuildAdminConsentUrls started threading manifest-derived
    /// server names into the display label. Returns the embedded audience appId when the name
    /// ends with a parenthesized GUID; false otherwise.
    /// </summary>
    private static bool TryExtractAudienceAppIdFromResourceName(string resourceName, out string audienceAppId)
    {
        audienceAppId = string.Empty;
        if (string.IsNullOrWhiteSpace(resourceName)) return false;
        if (!resourceName.EndsWith(')')) return false;
        var openIdx = resourceName.LastIndexOf('(');
        if (openIdx < 0 || openIdx >= resourceName.Length - 2) return false;
        var inner = resourceName.Substring(openIdx + 1, resourceName.Length - openIdx - 2);
        if (!Guid.TryParse(inner, out _)) return false;
        audienceAppId = inner;
        return true;
    }

    /// <summary>
    /// Builds a single /v2.0/adminconsent URL from fully-qualified scope URIs.
    /// All callers must pass fully-qualified scopes (e.g. "https://graph.microsoft.com/User.Read").
    /// Each scope is individually Uri.EscapeDataString-encoded and joined with %20.
    /// A random GUID state parameter is generated for CSRF protection.
    /// </summary>
    internal static string BuildAdminConsentUrl(
        string tenantId, string clientId, IEnumerable<string> fullyQualifiedScopes, string? authorityHost = null)
    {
        var scopeParam = string.Join("%20", fullyQualifiedScopes.Select(Uri.EscapeDataString));
        var redirectEncoded = Uri.EscapeDataString(AuthenticationConstants.BlueprintConsentRedirectUri);
        var normalizedAuthorityHost = ConfigConstants.NormalizeAuthorityHost(authorityHost);
        return $"{normalizedAuthorityHost}/{tenantId}/v2.0/adminconsent?client_id={clientId}&scope={scopeParam}&redirect_uri={redirectEncoded}&state={Guid.NewGuid():N}";
    }

    /// <summary>
    /// Returns the resource identifier the /v2.0/adminconsent endpoint expects as the
    /// scope prefix for <paramref name="resourceAppId"/>.
    /// <list type="bullet">
    /// <item>Known platform resources (Graph, WorkIQ Tools, Messaging Bot, Observability,
    /// Power Platform) → their canonical identifier URI.</item>
    /// <item><paramref name="isMcpAudience"/>=true (V2 MCP per-server audience) → bare
    /// appId GUID. Those SPs have <c>identifierUris=null</c>; api://{appId} triggers
    /// AADSTS500011.</item>
    /// <item>Everything else → the standard <c>api://{appId}</c> Application ID URI form.</item>
    /// </list>
    /// </summary>
    /// <param name="resourceAppId">The application id of the resource.</param>
    /// <param name="isMcpAudience">True when the caller knows <paramref name="resourceAppId"/>
    /// is a V2 MCP per-server audience (e.g. it sits in the ToolingManifest audience set
    /// or the call site is iterating <c>mcpScopesByAudience</c>). Default false preserves
    /// the safe api://{appId} fallback for any caller that has not been updated.</param>
    internal static string GetResourceIdentifierUri(
        string resourceAppId,
        bool isMcpAudience = false,
        string graphResourceUri = AuthenticationConstants.MicrosoftGraphResourceUri,
        string? sharedMcpResourceAppId = null)
    {
        if (string.Equals(resourceAppId, AuthenticationConstants.MicrosoftGraphResourceAppId, StringComparison.OrdinalIgnoreCase))
            return graphResourceUri;
        if (string.Equals(resourceAppId, ConfigConstants.MessagingBotApiAppId, StringComparison.OrdinalIgnoreCase))
            return ConfigConstants.MessagingBotApiIdentifierUri;
        if (ConfigConstants.IsObservabilityApiAppId(resourceAppId))
            return ConfigConstants.BuildObservabilityApiIdentifierUri(resourceAppId);
        if (string.Equals(resourceAppId, ConfigConstants.DefenderApiAppId, StringComparison.OrdinalIgnoreCase))
            return ConfigConstants.DefenderApiIdentifierUri;
        if (string.Equals(resourceAppId, PowerPlatformConstants.PowerPlatformApiResourceAppId, StringComparison.OrdinalIgnoreCase))
            return PowerPlatformConstants.PowerPlatformApiIdentifierUri;
        // WorkIQ Tools shared (issue #429): match by appId, not display name. V2 per-server
        // audiences are also named "Agent 365 Tools" so the old name-based check collapsed
        // them onto WorkIQ's URI and produced AADSTS650053.
        if (IsAgent365ToolsResourceAppId(resourceAppId, sharedMcpResourceAppId))
            return McpConstants.Agent365ToolsIdentifierUri;

        // V2 MCP per-server audiences (identifierUris=null, only bare appId in
        // servicePrincipalNames). Caller signals this via isMcpAudience=true — either
        // because it is iterating mcpScopesByAudience, or because it checked the loaded
        // ToolingManifest audience set for this appId.
        if (isMcpAudience)
            return resourceAppId;

        return $"api://{resourceAppId}";
    }

    /// <summary>
    /// Returns true when the supplied resource appId is the WorkIQ Tools (Agent 365 Tools)
    /// shared resource — either the hard-coded production appId or the explicitly resolved
    /// cloud-specific appId. Used by
    /// <see cref="GetResourceIdentifierUri"/> to distinguish the WorkIQ shared audience
    /// (returns canonical https URI) from V2 MCP per-server audiences (returns bare appId
    /// GUID because per-server SPs have <c>identifierUris = null</c> and Entra rejects
    /// api://{appId} for them with AADSTS500011).
    /// </summary>
    private static bool IsAgent365ToolsResourceAppId(string resourceAppId, string? sharedMcpResourceAppId = null)
    {
        if (string.IsNullOrWhiteSpace(resourceAppId)) return false;
        if (string.Equals(resourceAppId, McpConstants.WorkIQToolsProdAppId, StringComparison.OrdinalIgnoreCase))
            return true;

        return !string.IsNullOrWhiteSpace(sharedMcpResourceAppId)
            && string.Equals(resourceAppId, sharedMcpResourceAppId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds a fully-qualified OAuth2 scope URI for use in the /v2.0/adminconsent URL.
    /// Resolves the resource URI via <see cref="GetResourceIdentifierUri"/> so the resulting
    /// scope identifier matches what the per-resource URL builder emits.
    /// </summary>
    /// <param name="isMcpAudience">Forwarded to <see cref="GetResourceIdentifierUri"/>; pass
    /// true when the caller knows <paramref name="resourceAppId"/> is a V2 MCP per-server
    /// audience (e.g. found in the loaded ToolingManifest audience set). Default false.</param>
    internal static string BuildFullyQualifiedScope(
        string resourceAppId,
        string scope,
        bool isMcpAudience = false,
        string graphResourceUri = AuthenticationConstants.MicrosoftGraphResourceUri,
        string? sharedMcpResourceAppId = null)
        => $"{GetResourceIdentifierUri(resourceAppId, isMcpAudience, graphResourceUri, sharedMcpResourceAppId)}/{scope}";

    /// <summary>
    /// Builds per-resource admin consent URLs covering every resource stamped on the blueprint
    /// (mirrors <see cref="BuildConfiguredPermissionSpecsAsync"/>): Microsoft Graph (when
    /// <paramref name="graphScopes"/> non-empty), Agent 365 Tools (when <paramref name="mcpScopes"/>
    /// non-empty), Messaging Bot API (when <paramref name="isM365"/> is true), Observability API
    /// (unless <paramref name="includeObservability"/> is false), Defender API (when delegated
    /// Defender consent is enabled), and Power Platform API.
    /// <para>
    /// Messaging Bot is gated on <paramref name="isM365"/> because non-M365 tenants typically
    /// lack the Messaging Bot resource SP, in which case the /v2.0/adminconsent endpoint returns
    /// AADSTS650053. The other resources have SPs created during blueprint permission stamping,
    /// so their URLs are always emitted whenever their scopes are present.
    /// </para>
    /// </summary>
    internal static List<(string ResourceName, string ConsentUrl)> BuildAdminConsentUrls(
        string tenantId,
        string blueprintClientId,
        IEnumerable<string> graphScopes,
        IEnumerable<string> mcpScopes,
        bool isM365 = true,
        IReadOnlyDictionary<string, string[]>? mcpScopesByAudience = null,
        IReadOnlyDictionary<string, List<string>>? mcpAudienceDisplayNames = null,
        string graphResourceUri = AuthenticationConstants.MicrosoftGraphResourceUri,
        string? authorityHost = null,
        string? sharedMcpResourceAppId = null,
        string? observabilityResourceAppId = null,
        bool includeObservability = true,
        bool includeDefenderDelegated = true)
    {
        var urls = new List<(string, string)>();

        string Build(string tenant, string client, string resourceUri, IEnumerable<string> scopes)
            => BuildAdminConsentUrl(tenant, client, scopes.Select(s => $"{resourceUri}/{s}"), authorityHost);

        var graphScopeList = graphScopes.ToList();
        if (graphScopeList.Count > 0)
            urls.Add(("Microsoft Graph", Build(tenantId, blueprintClientId, graphResourceUri, graphScopeList)));

        // V2 per-server audiences (issue #429): when the caller passes a by-audience map,
        // emit one URL fragment per audience whose resource identifier is resolved by
        // GetResourceIdentifierUri (the WorkIQ shared audience keeps its canonical https
        // URI; per-server audiences use the bare appId GUID — see GetResourceIdentifierUri
        // for why api://{appId} fails with AADSTS500011 against per-server SPs). The legacy
        // flat-list <paramref name="mcpScopes"/> path is preserved unchanged below for V1
        // callers and existing tests that have no by-audience info to thread through.
        if (mcpScopesByAudience is { Count: > 0 })
        {
            foreach (var (audienceAppId, scopes) in mcpScopesByAudience)
            {
                if (scopes is null || scopes.Length == 0) continue;
                // The loop iterates over manifest-derived MCP audiences; every key here is
                // by definition an MCP per-server audience appId.
                var resourceUri = GetResourceIdentifierUri(
                    audienceAppId, isMcpAudience: true, sharedMcpResourceAppId: sharedMcpResourceAppId);
                // Display name: WorkIQ shared audience keeps the legacy "Agent 365 Tools"
                // label. Per-server audiences use the manifest McpServerName when supplied
                // (e.g. "mcp_MailTools (16b1878d-...)") so the consent URL block matches the
                // names shown in the spec list and grant log lines. Fall back to the generic
                // "Agent 365 Tools ({appId})" form when no display-name map is passed in
                // (legacy callers, tests). The parenthetical appId is required by
                // TryExtractAudienceAppIdFromResourceName for the PopulateAdminConsentUrls
                // upsert path.
                string resourceName;
                if (IsAgent365ToolsResourceAppId(audienceAppId, sharedMcpResourceAppId))
                {
                    resourceName = "Agent 365 Tools";
                }
                else if (mcpAudienceDisplayNames is not null
                         && mcpAudienceDisplayNames.TryGetValue(audienceAppId, out var names)
                         && names.Count > 0)
                {
                    resourceName = $"{names[0]} ({audienceAppId})";
                }
                else
                {
                    resourceName = $"Agent 365 Tools ({audienceAppId})";
                }
                urls.Add((resourceName, Build(tenantId, blueprintClientId, resourceUri, scopes)));
            }
        }
        else
        {
            var mcpScopeList = mcpScopes.ToList();
            if (mcpScopeList.Count > 0)
                urls.Add(("Agent 365 Tools", Build(tenantId, blueprintClientId, McpConstants.Agent365ToolsIdentifierUri, mcpScopeList)));
        }

        if (isM365)
            urls.Add(("Messaging Bot API", Build(tenantId, blueprintClientId, ConfigConstants.MessagingBotApiIdentifierUri, new[] { ConfigConstants.MessagingBotApiAdminConsentScope })));

        if (includeObservability)
        {
            var observabilityIdentifierUri = ConfigConstants.BuildObservabilityApiIdentifierUri(
                observabilityResourceAppId ?? ConfigConstants.ObservabilityApiAppId);
            urls.Add(("Observability API", Build(tenantId, blueprintClientId, observabilityIdentifierUri, new[] { ConfigConstants.ObservabilityApiOtelWriteScope })));
        }
        if (includeDefenderDelegated)
            urls.Add(("Defender API", Build(tenantId, blueprintClientId, ConfigConstants.DefenderApiIdentifierUri, new[] { ConfigConstants.DefenderApiRealtimeProtectionScope })));
        urls.Add(("Power Platform API", Build(tenantId, blueprintClientId, PowerPlatformConstants.PowerPlatformApiIdentifierUri, new[] { PowerPlatformConstants.PermissionNames.ConnectivityConnectionsRead })));

        return urls;
    }

    /// <summary>
    /// Builds a single combined /v2.0/adminconsent URL covering every resource stamped on the
    /// blueprint: Graph, Agent 365 Tools (MCP), Observability API (unless
    /// <paramref name="includeObservability"/> is false), Defender API when delegated Defender
    /// consent is enabled, Power Platform API, and Messaging Bot API (only when
    /// <paramref name="isM365"/> is true).
    /// <para>
    /// Messaging Bot is gated on <paramref name="isM365"/> because non-M365 tenants typically
    /// lack the Messaging Bot resource SP, which would cause the entire combined consent grant
    /// to fail with AADSTS650053. All other resources have SPs provisioned during blueprint
    /// permission stamping, so they are safe to include unconditionally.
    /// </para>
    /// </summary>
    internal static string BuildCombinedConsentUrl(
        string tenantId,
        string blueprintClientId,
        IEnumerable<string> graphScopes,
        IEnumerable<string> mcpScopes,
        bool isM365 = true,
        IReadOnlyDictionary<string, string[]>? mcpScopesByAudience = null,
        string graphResourceUri = AuthenticationConstants.MicrosoftGraphResourceUri,
        string? authorityHost = null,
        string? sharedMcpResourceAppId = null,
        string? observabilityResourceAppId = null,
        bool includeObservability = true,
        bool includeDefenderDelegated = true)
    {
        var allScopes = new List<string>();
        foreach (var s in graphScopes)
            allScopes.Add($"{graphResourceUri}/{s}");

        // V2 per-server audiences (issue #429): when the caller passes a by-audience map,
        // emit per-audience scope URIs using GetResourceIdentifierUri so the WorkIQ
        // shared audience keeps its https URI and per-server audiences use the bare appId
        // GUID (api://{appId} fails for per-server SPs with AADSTS500011 — see
        // GetResourceIdentifierUri). Without this, every MCP scope landed on the WorkIQ URI
        // and Entra returned AADSTS650053 for any scope the WorkIQ SP did not publish.
        if (mcpScopesByAudience is { Count: > 0 })
        {
            foreach (var (audienceAppId, scopes) in mcpScopesByAudience)
            {
                if (scopes is null) continue;
                // The loop iterates over manifest-derived MCP audiences; every key here is
                // by definition an MCP per-server audience appId.
                var resourceUri = GetResourceIdentifierUri(
                    audienceAppId, isMcpAudience: true, sharedMcpResourceAppId: sharedMcpResourceAppId);
                foreach (var s in scopes)
                    allScopes.Add($"{resourceUri}/{s}");
            }
        }
        else
        {
            foreach (var s in mcpScopes)
                allScopes.Add($"{McpConstants.Agent365ToolsIdentifierUri}/{s}");
        }

        if (isM365)
            allScopes.Add($"{ConfigConstants.MessagingBotApiIdentifierUri}/{ConfigConstants.MessagingBotApiAdminConsentScope}");
        if (includeObservability)
            allScopes.Add(
                $"{ConfigConstants.BuildObservabilityApiIdentifierUri(observabilityResourceAppId ?? ConfigConstants.ObservabilityApiAppId)}/{ConfigConstants.ObservabilityApiOtelWriteScope}");
        if (includeDefenderDelegated)
            allScopes.Add($"{ConfigConstants.DefenderApiIdentifierUri}/{ConfigConstants.DefenderApiRealtimeProtectionScope}");
        allScopes.Add($"{PowerPlatformConstants.PowerPlatformApiIdentifierUri}/{PowerPlatformConstants.PermissionNames.ConnectivityConnectionsRead}");
        return BuildAdminConsentUrl(tenantId, blueprintClientId, allScopes, authorityHost);
    }

    /// <summary>
    /// Populates per-resource consent URLs in config and sets <see cref="SetupResults.CombinedConsentUrl"/>
    /// when the running account is not a Global Administrator. Called by both DW and non-DW setup paths
    /// after the batch permissions step.
    /// <para>
    /// Messaging Bot API URLs are included only when <paramref name="isM365"/> is true.
    /// Observability and delegated Defender URLs follow the current setup request; stale URLs from
    /// earlier runs are cleared when either permission is no longer requested.
    /// Otherwise this is a no-op if admin consent was already granted or the blueprint ID is absent.
    /// </para>
    /// </summary>
    internal static void ApplyConsentUrlsIfNeeded(
        SetupContext ctx,
        string mcpResourceAppId,
        IEnumerable<string> graphScopes,
        IEnumerable<string> mcpScopes,
        bool isM365 = true,
        IReadOnlyDictionary<string, string[]>? mcpScopesByAudience = null,
        IReadOnlyDictionary<string, List<string>>? mcpAudienceDisplayNames = null)
    {
        var includeDefenderDelegated = !ctx.Results.IsNonDwBlueprintFlow || !ctx.IsS2sMode;

        // Before the early return, so an admin run also clears URLs saved by an earlier non-admin run.
        if (ctx.ObservabilityPermissionsEffectivelySkipped)
            ClearSkippedObservabilityConsentUrl(ctx.Config);
        if (!includeDefenderDelegated)
            ClearSkippedDefenderConsentUrl(ctx.Config);

        if (ctx.Results.TenantWideConsentOutcome == Models.GrantOutcome.Granted || string.IsNullOrWhiteSpace(ctx.Config.AgentBlueprintId))
            return;

        // A custom-permission opt-back-in still needs Observability in the non-admin consent URL.
        var includeObservability = !ctx.ObservabilityPermissionsEffectivelySkipped;
        var consentResourceNames = PopulateAdminConsentUrls(
            ctx.Config, mcpResourceAppId, mcpScopes, isM365, mcpScopesByAudience,
            mcpAudienceDisplayNames, includeObservability, includeDefenderDelegated);
        ctx.Results.ConsentUrlsSavedToPath = ctx.GeneratedConfigPath;
        ctx.Results.ConsentResourceNames.AddRange(consentResourceNames);
        var graphBaseUrl = ConfigConstants.GetGraphBaseUrl(ctx.Config.Environment, ctx.Config.GraphBaseUrl);
        var graphResourceUri = graphBaseUrl;
        var authorityHost = ConfigConstants.GetAuthorityHost(ctx.Config.Environment, ctx.Config.AuthorityHost);
        var observabilityResourceAppId = ConfigConstants.GetObservabilityApiAppId(ctx.Config.Environment);
        ctx.Results.CombinedConsentUrl = ctx.Results.AdminConsentUrl ?? BuildCombinedConsentUrl(
            ctx.Config.TenantId!, ctx.Config.AgentBlueprintId!,
            graphScopes, mcpScopes, isM365, mcpScopesByAudience, graphResourceUri, authorityHost,
            mcpResourceAppId, observabilityResourceAppId, includeObservability, includeDefenderDelegated);
    }

    /// <summary>
    /// Clears the saved Observability API consent URL, for any cloud, so an admin is not asked for permissions
    /// that setup no longer requests. The entry itself stays, including <see cref="ResourceConsent.ConsentGranted"/>
    /// and the inheritable-permission state: re-running setup does not revoke what an earlier run granted.
    /// </summary>
    internal static void ClearSkippedObservabilityConsentUrl(Agent365Config config)
    {
        foreach (var consent in config.ResourceConsents.Where(rc => ConfigConstants.IsObservabilityApiAppId(rc.ResourceAppId)))
            consent.ConsentUrl = null;
    }

    internal static void ClearSkippedDefenderConsentUrl(Agent365Config config)
    {
        foreach (var consent in config.ResourceConsents.Where(
            rc => string.Equals(rc.ResourceAppId, ConfigConstants.DefenderApiAppId, StringComparison.OrdinalIgnoreCase)))
        {
            consent.ConsentUrl = null;
        }
    }

    /// <summary>
    /// Prints the dry-run plan for the AI Teammate agent (--aiteammate true) path of setup all.
    /// </summary>
    internal static void PrintDwSetupAllDryRunPlan(
        ILogger logger,
        bool skipInfrastructure,
        bool skipRequirements,
        string[] rawArgs,
        Agent365Config? config = null,
        bool isM365 = false,
        string? messagingEndpointOverride = null,
        string? blueprintSignInAudience = null)
    {
        var sub = new string(' ', DryRunValCol);
        var audienceLabel = ConfigConstants.GetBlueprintAudienceLabel(
            ConfigConstants.ResolveBlueprintSignInAudience(blueprintSignInAudience, config?.AgentBlueprintSignInAudience));

        var cmdArgs = string.Join(' ', rawArgs.Where(a => !a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase)));
        logger.LogInformation("Dry run: a365 {Args} --dry-run", cmdArgs);
        logger.LogInformation("");
        logger.LogInformation("The following steps would be performed.");
        logger.LogInformation("");

        // 1. Prerequisites
        if (skipRequirements)
            logger.LogInformation(DryRunRow(1, "Prerequisites") + "skip (--skip-requirements)");
        else
            logger.LogInformation(DryRunRow(1, "Prerequisites") + "validate (PowerShell modules, Azure CLI)");

        // 2. Azure hosting — always externally managed; infrastructure provisioning has been removed
        logger.LogInformation(DryRunRow(2, "Azure hosting") + "skip — hosting is externally managed (provide messagingEndpoint in config)");

        // 3. Blueprint — context-aware when config is available
        if (!string.IsNullOrWhiteSpace(config?.AgentBlueprintId))
        {
            PrintDryRunBlueprintReuseRows(logger, config.AgentBlueprintId!, step: 3);
        }
        else
        {
            var blueprintDisplayName = config?.AgentBlueprintDisplayName;
            if (!string.IsNullOrWhiteSpace(blueprintDisplayName))
                logger.LogInformation(DryRunRow(3, "Blueprint") + "create ({Audience}): {DisplayName}", audienceLabel, blueprintDisplayName);
            else
                logger.LogInformation(DryRunRow(3, "Blueprint") + "create ({Audience})", audienceLabel);
            logger.LogInformation(sub + "create service principal");
            logger.LogInformation(sub + "create client secret");
            logger.LogInformation(sub + "create federated identity credential (FIC)");
            logger.LogInformation(sub + "create managed identity");
        }

        // 4. Inheritable Permissions
        logger.LogInformation(DryRunRow(4, "Inheritable Permissions") + "configure for Microsoft Graph, Agent 365 Tools, Messaging Bot API, Defender API, Power Platform API");
        if (config is null || !CustomPermissionsRequestObservability(config))
            logger.LogInformation(sub + "Observability API not requested (telemetry is authorized by the blueprint's registration)");
        else
            logger.LogInformation(sub + "Observability API requested by customBlueprintPermissions");

        // 5. Blueprint Permission Grants
        logger.LogInformation(DryRunRow(5, "Blueprint Permission Grants") + "admin approval required — see 'Action Required' in setup output");

        // 6. Messaging endpoint (M365 opt-in)
        if (isM365)
        {
            var endpointForDisplay = !string.IsNullOrWhiteSpace(messagingEndpointOverride)
                ? messagingEndpointOverride
                : config?.MessagingEndpoint;
            var endpointDetail = string.IsNullOrWhiteSpace(endpointForDisplay)
                ? "deferred — pass --messaging-endpoint <url> or configure after deploy"
                : $"register via Teams Graph: {endpointForDisplay}";
            logger.LogInformation(DryRunRow(6, "Messaging endpoint") + endpointDetail);
        }
        else
        {
            logger.LogInformation(DryRunRow(6, "Messaging endpoint") + "skipped (non-M365 agent)");
        }

        // 7. Project settings (DW has no Agent identity or Agent Registration steps)
        logger.LogInformation(DryRunRow(7, "Project settings") + "write to appsettings.json");

        logger.LogInformation("");
        logger.LogInformation("No changes will be made. Run without --dry-run to apply.");
    }

    /// <summary>
    /// Unified method to configure all permissions (OAuth2 grants, required resource access, inheritable permissions) for a resource
    /// </summary>
    /// <param name="graph">Graph API service</param>
    /// <param name="blueprintService">Agent blueprint service for permissions operations</param>
    /// <param name="config">Agent365 configuration</param>
    /// <param name="resourceAppId">The resource application ID to grant permissions for</param>
    /// <param name="resourceName">Display name of the resource for logging</param>
    /// <param name="scopes">Permission scopes to grant</param>
    /// <param name="logger">Logger instance</param>
    /// <param name="addToRequiredResourceAccess">Whether to add permissions to app manifest (visible in portal)</param>
    /// <param name="setInheritablePermissions">Whether to set inheritable permissions for agent blueprints</param>
    /// <param name="setupResults">Optional setup results for tracking warnings</param>
    /// <param name="ct">Cancellation token</param>
    public static async Task EnsureResourcePermissionsAsync(
        GraphApiService graph,
        AgentBlueprintService blueprintService,
        Agent365Config config,
        string resourceAppId,
        string resourceName,
        string[] scopes,
        ILogger logger,
        bool addToRequiredResourceAccess = true,
        bool setInheritablePermissions = true,
        SetupResults? setupResults = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.AgentBlueprintId))
            throw new SetupValidationException("AgentBlueprintId (appId) is required.");

        // Use delegated token provider for *all* permission operations to avoid bouncing between Azure CLI auth and Microsoft Graph PowerShell auth.
        var permissionGrantScopes = AuthenticationConstants.RequiredPermissionGrantScopes;

        // Pre-warm the delegated token once
        var user = await graph.GraphGetAsync(
            config.TenantId,
            "/v1.0/me?$select=id",
            ct,
            scopes: permissionGrantScopes);
        
        if (user == null)
        {
            throw new SetupValidationException(
                "Failed to authenticate to Microsoft Graph with delegated permissions. " +
                "Check the errors above for the specific cause. Common causes: " +
                "missing PowerShell module (run 'a365 setup requirements' to install), " +
                "insufficient permissions, or sign-in was cancelled.");
        }

        // Retry: Azure AD service principal propagation can lag 10-30s after blueprint creation.
        var retryHelperSp = new RetryHelper(logger);
        var blueprintSpObjectId = await retryHelperSp.ExecuteWithRetryAsync(
            operation: (innerCt) => graph.LookupServicePrincipalByAppIdAsync(config.TenantId, config.AgentBlueprintId, innerCt, permissionGrantScopes),
            shouldRetry: result => string.IsNullOrWhiteSpace(result),
            maxRetries: 5,
            baseDelaySeconds: 5,
            cancellationToken: ct);

        if (string.IsNullOrWhiteSpace(blueprintSpObjectId))
        {
            throw new SetupValidationException($"Blueprint Service Principal not found for appId {config.AgentBlueprintId}. " +
                "The service principal may not have propagated yet. Wait a few minutes and retry.");
        }

        // Ensure resource service principal exists
        var resourceSpObjectId = await graph.EnsureServicePrincipalForAppIdAsync(config.TenantId, resourceAppId, ct, permissionGrantScopes);
        if (string.IsNullOrWhiteSpace(resourceSpObjectId))
        {
            throw new SetupValidationException($"{resourceName} Service Principal not found for appId {resourceAppId}. " +
                $"Ensure the {resourceName} application is available in your tenant.");
        }

        // 1. Add to required resource access (makes permissions visible in portal)
        if (addToRequiredResourceAccess)
        {
            logger.LogInformation("   - Adding {ResourceName} to blueprint's required resource access", resourceName);
            var addedResourceAccess = await blueprintService.AddRequiredResourceAccessAsync(
                config.TenantId,
                config.AgentBlueprintId,
                resourceAppId,
                scopes,
                isDelegated: true,
                ct,
                requiredScopes: permissionGrantScopes);

            if (!addedResourceAccess)
            {
                logger.LogWarning("Failed to add {ResourceName} to required resource access. Permissions may not be visible in portal.", resourceName);
            }
        }

        // 2. Grant OAuth2 permissions (admin consent)
        logger.LogDebug("   - OAuth2 grant: client {ClientId} to resource {ResourceId} scopes [{Scopes}]",
            blueprintSpObjectId, resourceSpObjectId, string.Join(' ', scopes));

        var grantResult = await graph.CreateOrUpdateOauth2PermissionGrantWithDetailsAsync(
            config.TenantId, blueprintSpObjectId, resourceSpObjectId, scopes, ct, permissionGrantScopes);

        if (!grantResult.Success)
        {
            // Surface the underlying HTTP status and Graph error code in the exception context
            // so callers can branch on the failure reason (for example, distinguishing 403 /
            // Authorization_RequestDenied from network or other failures) without parsing the
            // exception message text.
            var failureContext = new Dictionary<string, string>();
            if (grantResult.StatusCode > 0)
                failureContext["graphStatusCode"] = grantResult.StatusCode.ToString();
            if (!string.IsNullOrEmpty(grantResult.ErrorCode))
                failureContext["graphErrorCode"] = grantResult.ErrorCode;

            throw new SetupValidationException(
                $"Failed to create/update OAuth2 permission grant from blueprint {config.AgentBlueprintId} to {resourceName} {resourceAppId}. " +
                "This may be due to insufficient permissions. Ensure you have AgentIdentityBlueprint.ReadWrite.All permission consented on your client app.",
                context: failureContext.Count > 0 ? failureContext : null);
        }

        // 3. Set inheritable permissions (for agent blueprints)
        bool inheritanceConfigured = false;
        bool inheritanceAlreadyExisted = false;
        string? inheritanceError = null;

        if (setInheritablePermissions)
        {
            logger.LogInformation("   - Configuring inheritable permissions: blueprint {Blueprint} to resourceAppId {ResourceAppId} scopes [{Scopes}]",
                config.AgentBlueprintId, resourceAppId, string.Join(' ', scopes));

            // Use custom client app auth for inheritable permissions — Azure CLI doesn't support this operation.
            // permissionGrantScopes is intentionally empty in the current permission set (the operation that
            // previously required AgentIdentityBlueprint.UpdateAuthProperties.All is now covered by the
            // AgentIdentityBlueprint.ReadWrite.All umbrella in RequiredClientAppPermissions). When the scope
            // collection is empty, SetInheritablePermissionsAsync falls through to the standard token path
            // which already carries every required scope; passing the array here keeps a single call shape
            // regardless of whether the set is empty or repopulated in a future revision.
            var (ok, alreadyExists, err) = await blueprintService.SetInheritablePermissionsAsync(
                config.TenantId, config.AgentBlueprintId, resourceAppId, scopes, requiredScopes: permissionGrantScopes, ct);

            if (!ok && !alreadyExists)
            {
                throw new SetupValidationException($"Failed to set inheritable permissions: {err}. " +
                    "Ensure you have AgentIdentityBlueprint.ReadWrite.All permission consented on your custom client app.");
            }

            if (alreadyExists)
            {
                logger.LogInformation("   - Inheritable permissions already configured for {ResourceName}", resourceName);
            }
            else
            {
                logger.LogInformation("   - Inheritable permissions created for {ResourceName}", resourceName);
            }

            inheritanceConfigured = true;
            inheritanceAlreadyExisted = alreadyExists;

            // Verify inheritable permissions were actually set (non-blocking verification with retry)
            try
            {
                logger.LogInformation("   - Verifying inheritable permissions for {ResourceName}", resourceName);
                
                var retryHelper = new RetryHelper(logger);
                var verificationResult = await retryHelper.ExecuteWithRetryAsync(
                    operation: async (ct) =>
                    {
                        var (exists, scopesAllAllowed, rolesAllAllowed, verifyError) = await blueprintService.VerifyInheritablePermissionsAsync(
                            config.TenantId, config.AgentBlueprintId, resourceAppId, ct, permissionGrantScopes);
                        return (exists, scopesAllAllowed, rolesAllAllowed, verifyError);
                    },
                    shouldRetry: (result) =>
                    {
                        // Retry if permissions don't exist yet (Graph API propagation delay)
                        // Don't retry on actual errors (verifyError != null) - fail fast
                        return !result.exists && string.IsNullOrEmpty(result.verifyError);
                    },
                    maxRetries: 5,
                    baseDelaySeconds: 2,
                    cancellationToken: ct);

                var (exists, scopesAllAllowed, rolesAllAllowed, verifyError) = verificationResult;

                if (!string.IsNullOrEmpty(verifyError))
                {
                    logger.LogWarning("Could not verify {ResourceName} inheritable permissions: {Error}", resourceName, verifyError);
                    setupResults?.Warnings.Add($"Could not verify {resourceName} inheritable permissions: {verifyError}");
                }
                else if (!exists)
                {
                    var warning = $"{resourceName} inheritable permissions not found after configuration. " +
                        $"Agent instances may not inherit these permissions. " +
                        $"Verify manually: GET /beta/applications/microsoft.graph.agentIdentityBlueprint/{config.AgentBlueprintId}/inheritablePermissions";
                    logger.LogWarning(warning);
                    setupResults?.Warnings.Add(warning);
                }
                else if (!scopesAllAllowed || !rolesAllAllowed)
                {
                    var warning = $"{resourceName} inheritable permissions are not at kind=allAllowed for both scopes and roles " +
                        $"(scopes allAllowed={scopesAllAllowed}, roles allAllowed={rolesAllAllowed}). " +
                        $"Agent identities may not inherit the full set. " +
                        $"Re-run 'a365 setup permissions' to reconcile.";
                    logger.LogWarning(warning);
                    setupResults?.Warnings.Add(warning);
                }
                else
                {
                    logger.LogInformation("   - Verified: {ResourceName} inheritable permissions at kind=allAllowed on scopes and roles", resourceName);
                }
            }
            catch (Exception verifyEx)
            {
                // Verification is non-critical - log warning but don't fail setup
                logger.LogWarning("Failed to verify {ResourceName} inheritable permissions: {Message}. Setup will continue.", resourceName, verifyEx.Message);
                setupResults?.Warnings.Add($"Could not verify {resourceName} inheritable permissions: {verifyEx.Message}");
            }
        }

        // Track if permissions already existed for accurate summary logging
        if (setupResults != null && inheritanceConfigured)
        {
            // Update flags based on resource type
            if (resourceName.Contains("Tools", StringComparison.OrdinalIgnoreCase) || 
                resourceName.Contains("MCP", StringComparison.OrdinalIgnoreCase))
            {
                setupResults.McpPermissionsAlreadyExisted = inheritanceAlreadyExisted;
                setupResults.InheritablePermissionsAlreadyExisted = inheritanceAlreadyExisted;
            }
            else if (resourceName.Contains("Bot", StringComparison.OrdinalIgnoreCase))
            {
                setupResults.BotApiPermissionsAlreadyExisted = inheritanceAlreadyExisted;
                setupResults.BotInheritablePermissionsAlreadyExisted = inheritanceAlreadyExisted;
            }
        }

        // 4. Update resource consents collection
        var existingConsent = config.ResourceConsents.FirstOrDefault(rc => 
            rc.ResourceAppId.Equals(resourceAppId, StringComparison.OrdinalIgnoreCase));

        if (existingConsent != null)
        {
            // Update existing consent record
            existingConsent.ConsentGranted = true;
            existingConsent.ConsentTimestamp = DateTime.UtcNow;
            existingConsent.Scopes = scopes.ToList();
            existingConsent.InheritablePermissionsConfigured = inheritanceConfigured;
            existingConsent.InheritablePermissionsAlreadyExist = inheritanceAlreadyExisted;
            existingConsent.InheritablePermissionsError = inheritanceError;
        }
        else
        {
            // Add new consent record
            config.ResourceConsents.Add(new ResourceConsent
            {
                ResourceName = resourceName,
                ResourceAppId = resourceAppId,
                ConsentGranted = true,
                ConsentTimestamp = DateTime.UtcNow,
                Scopes = scopes.ToList(),
                InheritablePermissionsConfigured = inheritanceConfigured,
                InheritablePermissionsAlreadyExist = inheritanceAlreadyExisted,
                InheritablePermissionsError = inheritanceError
            });
        }
    }

    /// <summary>
    /// Registers the Teams Graph backend configuration (messaging endpoint) for the agent blueprint.
    /// </summary>
    /// <param name="setupConfig">Agent365 configuration.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="backendConfigurator">Blueprint backend configurator service.</param>
    /// <param name="overrideEndpointUrl">Optional endpoint URL override (used by --update-endpoint).</param>
    /// <param name="correlationId">Optional correlation ID for tracing.</param>
    /// <returns>
    /// A tuple of (Result, FailureReason) from the Teams Graph call. Callers are expected to
    /// check for <see cref="Models.EndpointRegistrationResult.SkippedContractMismatch"/> to surface
    /// the rollout-in-progress fallback messaging in their summary. FailureReason is "NotOwner"
    /// or "Other" when Result is Failed, null otherwise.
    /// </returns>
    public static async Task<(Models.EndpointRegistrationResult Result, string? FailureReason)> RegisterBlueprintMessagingEndpointAsync(
        Agent365Config setupConfig,
        ILogger logger,
        ITeamsGraphBackendConfigurator backendConfigurator,
        string? overrideEndpointUrl = null,
        string? correlationId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(setupConfig.AgentBlueprintId))
        {
            logger.LogError("Agent Blueprint ID not found. Blueprint creation may have failed.");
            throw new SetupValidationException(
                issueDescription: "Agent blueprint was not found - messaging endpoint cannot be registered.",
                errorDetails: new List<string>
                {
                    "AgentBlueprintId is missing from configuration. This usually means the blueprint creation step failed or a365.generated.config.json is out of sync."
                },
                mitigationSteps: new List<string>
                {
                    "Verify that 'a365 setup' completed Step 1 (Agent blueprint creation) without errors.",
                    "Check a365.generated.config.json for 'agentBlueprintId'. If it's missing or incorrect, re-run 'a365 setup'."
                },
                context: new Dictionary<string, string>
                {
                    ["AgentBlueprintId"] = setupConfig.AgentBlueprintId ?? "<null>"
                });
        }

        string messagingEndpoint;

        if (!string.IsNullOrWhiteSpace(overrideEndpointUrl))
        {
            if (!Uri.TryCreate(overrideEndpointUrl, UriKind.Absolute, out var overrideUri) ||
                overrideUri.Scheme != Uri.UriSchemeHttps)
            {
                logger.LogError("Custom endpoint must be a valid HTTPS URL. Current value: {Endpoint}", overrideEndpointUrl);
                throw new SetupValidationException("Custom endpoint must be a valid HTTPS URL.");
            }

            messagingEndpoint = overrideEndpointUrl;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(setupConfig.MessagingEndpoint))
            {
                logger.LogWarning("MessagingEndpoint not configured. Skipping endpoint registration.");
                return (Models.EndpointRegistrationResult.Failed, MessagingEndpointFailureReasons.NotConfigured);
            }

            if (!Uri.TryCreate(setupConfig.MessagingEndpoint, UriKind.Absolute, out var messagingEndpointUri) ||
                messagingEndpointUri.Scheme != Uri.UriSchemeHttps)
            {
                logger.LogError("MessagingEndpoint must be a valid HTTPS URL. Current value: {Endpoint}",
                    setupConfig.MessagingEndpoint);
                throw new SetupValidationException("MessagingEndpoint must be a valid HTTPS URL.");
            }

            messagingEndpoint = setupConfig.MessagingEndpoint;
        }

        // Detail lines render under the caller's "Configuring messaging endpoint..." header + scope.
        logger.LogInformation("Messaging Endpoint: {Endpoint}", messagingEndpoint);
        logger.LogInformation("Agent Blueprint ID: {AgentBlueprintId}", setupConfig.AgentBlueprintId);

        var (result, failureReason) = await backendConfigurator.SetBackendConfigurationAsync(
            agentBlueprintId: setupConfig.AgentBlueprintId,
            messagingEndpoint: messagingEndpoint,
            correlationId: correlationId,
            ct: ct);

        if (result == Models.EndpointRegistrationResult.Created ||
            result == Models.EndpointRegistrationResult.AlreadyExists)
        {
            setupConfig.BotId = setupConfig.AgentBlueprintId;
            setupConfig.BotMsaAppId = setupConfig.AgentBlueprintId;
            setupConfig.BotMessagingEndpoint = messagingEndpoint;
        }

        return (result, failureReason);
    }

    private static void LogMissingSpActions(
        ILogger logger,
        IEnumerable<MissingSpAction> actions,
        ref int actionCount)
    {
        foreach (var action in actions)
        {
            actionCount++;
            logger.LogInformation("  {N}. Missing service principal — '{Name}' ({AppId}) (Global Administrator required)", actionCount, action.ResourceName, action.ResourceAppId);
            if (action.Scopes.Length > 0)
                logger.LogInformation("     Delegated scopes pending: {Scopes}", string.Join(", ", action.Scopes));
            if (action.AppRoleScopes.Length > 0)
                logger.LogInformation("     Application roles pending: {Roles}", string.Join(", ", action.AppRoleScopes));
            logger.LogInformation("     Step 1) Provision the SP:");
            logger.LogInformation("       {AzCommand}", action.AzCreateCommand);
            if (!string.IsNullOrWhiteSpace(action.PerSpConsentUrl))
            {
                logger.LogInformation("     Step 2) Grant the blueprint delegated consent for this resource (click Accept):");
                logger.LogInformation("       {Url}", action.PerSpConsentUrl);
            }
        }
    }

    /// <summary>
    /// Emits an "Action Required" block for a non-admin <c>setup permissions *</c> run that mirrors
    /// the corresponding section produced by the <c>setup all</c> summary writer. Surfaces:
    /// <list type="bullet">
    /// <item>The combined admin consent URL when present (covers ALL delegated scopes across every
    /// resource stamped on the blueprint — Graph, Agent 365 Tools, Messaging Bot, Observability,
    /// Power Platform — in a single /v2.0/adminconsent prompt).</item>
    /// <item>A copy-paste PowerShell snippet for S2S app-role assignments when any spec declares
    /// <see cref="ResourcePermissionSpec.AppRoleScopes"/>.</item>
    /// </list>
    /// Intended for the DW (blueprint) path; non-DW (agent identity) callers continue to use the
    /// inline emitter inside <c>LogSetupAllSummary</c>.
    /// <para>
    /// Tenant-wide delegated grants are no longer emitted as PowerShell snippets: the previous
    /// <c>Invoke-MgGraphRequest POST /v1.0/oauth2PermissionGrants</c> path required
    /// <c>DelegatedPermissionGrant.ReadWrite.All</c> in the caller's token, which is not part of
    /// any A365 sign-in scope. The consent URL (which the /v2.0/adminconsent endpoint accepts
    /// for any resource, not just Graph) replaces it for both admins and handoff scenarios.
    /// </para>
    /// </summary>
    internal static void LogPermissionsActionRequired(
        ILogger logger,
        SetupResults results,
        IReadOnlyList<ResourcePermissionSpec> specs,
        string? adminConsentUrl)
    {
        var blueprintAppId = results.BlueprintId ?? "<blueprint-app-id>";
        var tenantId = results.TenantId;

        var appRoleSpecs = specs
            .Where(s => s.AppRoleScopes != null && s.AppRoleScopes.Length > 0)
            .ToList();

        var hasConsentUrl = !string.IsNullOrWhiteSpace(adminConsentUrl);
        var hasS2SPowerShell = appRoleSpecs.Count > 0 && results.BlueprintS2SOutcome != Models.GrantOutcome.Granted;

        if (!hasConsentUrl && !hasS2SPowerShell && results.MissingSpActions.Count == 0)
        {
            logger.LogInformation("Ask a tenant administrator to grant consent for the blueprint app's required permissions.");
            return;
        }

        logger.LogInformation("");
        logger.LogInformation("Action Required:");
        var step = 0;

        LogMissingSpActions(logger, results.MissingSpActions, ref step);

        if (hasConsentUrl)
        {
            step++;
            logger.LogInformation("  {N}. Permission Grants — forward the following to a {Roles}:", step, AuthenticationConstants.DelegatedGrantRequiredRoles);
            logger.LogInformation("");
            logger.LogInformation("     Blueprint : {BlueprintId}", blueprintAppId);
            if (!string.IsNullOrWhiteSpace(tenantId))
                logger.LogInformation("     Tenant    : {TenantId}", tenantId);
            logger.LogInformation("     Consent URL (covers all required delegated scopes):");
            logger.LogInformation("       {ConsentUrl}", adminConsentUrl);
        }

        if (hasS2SPowerShell)
        {
            step++;
            logger.LogInformation("");
            logger.LogInformation("  {N}. S2S app role assignments (PowerShell):", step);
            logger.LogInformation("     Required role: {Roles}", AuthenticationConstants.S2SGrantRequiredRoles);
            if (!string.IsNullOrWhiteSpace(tenantId))
                logger.LogInformation("       Connect-MgGraph -TenantId '{TenantId}' -Scopes 'AppRoleAssignment.ReadWrite.All','Application.Read.All' -UseDeviceCode", tenantId);
            else
                logger.LogInformation("       Connect-MgGraph -Scopes 'AppRoleAssignment.ReadWrite.All','Application.Read.All' -UseDeviceCode");
            logger.LogInformation("       $bp = Get-MgServicePrincipal -Filter \"appId eq '{BlueprintAppId}'\"", blueprintAppId);
            foreach (var spec in appRoleSpecs)
            {
                foreach (var role in spec.AppRoleScopes!)
                {
                    logger.LogInformation("");
                    logger.LogInformation("       # {ResourceName}: {RoleName}", spec.ResourceName, role);
                    logger.LogInformation("       $res = Get-MgServicePrincipal -Filter \"appId eq '{ResAppId}'\"", spec.ResourceAppId);
                    logger.LogInformation("       $rid = ($res.AppRoles | Where-Object {{ $_.Value -eq '{Role}' }}).Id", role);
                    logger.LogInformation("       New-MgServicePrincipalAppRoleAssignment -ServicePrincipalId $bp.Id -PrincipalId $bp.Id -ResourceId $res.Id -AppRoleId $rid");
                }
            }
        }
    }
}
