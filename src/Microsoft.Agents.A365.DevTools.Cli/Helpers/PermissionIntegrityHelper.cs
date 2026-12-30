// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Extensions.Logging;

namespace Microsoft.Agents.A365.DevTools.Cli.Helpers;

/// <summary>
/// Represents a single added or removed permission entry for a resource application.
/// </summary>
public sealed record PermissionChange(string ResourceAppId, string Scope);

/// <summary>
/// Immutable in-memory snapshot of ToolingManifest.json read once so validation, approval diffing,
/// baseline persistence, and Graph permission specs all operate on identical data without TOCTOU drift.
/// </summary>
public sealed class ToolingManifestSnapshot
{
    public ToolingManifestSnapshot(
        string? rawJson,
        string? sha256,
        string resolvedAtgAppId,
        Dictionary<string, string[]> scopesByAudience,
        Dictionary<string, List<string>> serverNamesByAudience)
    {
        RawJson = rawJson;
        Sha256 = sha256;
        ResolvedAtgAppId = resolvedAtgAppId;
        ScopesByAudience = scopesByAudience;
        ServerNamesByAudience = serverNamesByAudience;
    }

    public string? RawJson { get; }

    public string? Sha256 { get; }

    public string ResolvedAtgAppId { get; }

    public Dictionary<string, string[]> ScopesByAudience { get; }

    public Dictionary<string, List<string>> ServerNamesByAudience { get; }

    /// <summary>
    /// Computes audience-grouped scopes purely from the captured in-memory JSON without re-reading disk.
    /// </summary>
    public Dictionary<string, string[]> GetScopesByAudience(bool excludeLegacyAtg) =>
        excludeLegacyAtg
            ? ManifestHelper.GetScopesByAudienceFromJson(RawJson, excludeLegacyAtg: true, resolvedAtgAppId: ResolvedAtgAppId)
            : ScopesByAudience;
}

/// <summary>
/// Result of comparing current permission definition files against the persisted integrity baseline.
/// </summary>
public sealed class PermissionIntegrityDiff
{
    public bool IsFirstRun { get; set; }

    public bool ConfigFileHashChanged { get; set; }

    public bool ToolingManifestHashChanged { get; set; }

    public List<PermissionChange> AddedCustomPermissions { get; } = new();

    public List<PermissionChange> RemovedCustomPermissions { get; } = new();

    public List<PermissionChange> AddedMcpPermissions { get; } = new();

    public List<PermissionChange> RemovedMcpPermissions { get; } = new();

    public PermissionIntegrityBaseline CurrentSnapshot { get; set; } = new();

    public bool HasUnexpectedPermissionExpansion =>
        AddedCustomPermissions.Count > 0 || AddedMcpPermissions.Count > 0;

    public bool HasAnyPermissionChange =>
        HasUnexpectedPermissionExpansion ||
        RemovedCustomPermissions.Count > 0 ||
        RemovedMcpPermissions.Count > 0;

    public bool HasAnyFileChange =>
        ConfigFileHashChanged || ToolingManifestHashChanged;
}

/// <summary>
/// Identifies which sections of <see cref="PermissionIntegrityBaseline"/> are being evaluated and updated.
/// Sections excluded from the scope are carried forward verbatim from any existing baseline.
/// </summary>
[Flags]
public enum PermissionBaselineScope
{
    None = 0,
    Custom = 1,
    Mcp = 2,
    All = Custom | Mcp
}

/// <summary>
/// Validates permission definition formats and detects unauthorized modifications to a365.config.json and ToolingManifest.json.
/// </summary>
public static class PermissionIntegrityHelper
{
    private const int MaxScopeLength = 120;
    private const int MaxServerNameLength = 200;

    /// <summary>
    /// Validates a single Entra permissionScope or appRole value against Microsoft Graph's documented grammar:
    /// non-empty, at most 120 characters, printable ASCII graphic characters excluding quotes and backslashes,
    /// no whitespace/control characters, and no path-traversal ".." segments.
    /// </summary>
    public static bool IsValidScopeOrRole(string? scope)
    {
        if (string.IsNullOrEmpty(scope) ||
            scope.Length > MaxScopeLength ||
            scope.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        // Entra permissionScope values allow printable ASCII graphic characters (0x21..0x7E) except '"' and '\'.
        foreach (var ch in scope)
        {
            if (ch < 0x21 || ch > 0x7E || ch == '"' || ch == '\\')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Validates a space-delimited scope string (as used in ToolingManifest.json) and returns any invalid tokens.
    /// </summary>
    public static List<string> FindInvalidScopeTokens(string? rawScopeValue)
    {
        var invalid = new List<string>();
        if (string.IsNullOrWhiteSpace(rawScopeValue))
        {
            return invalid;
        }

        // Reject control characters anywhere in the raw scope field (including \r, \n, \t, \0).
        if (rawScopeValue.Any(char.IsControl))
        {
            invalid.Add(SanitizeForError(rawScopeValue));
            return invalid;
        }

        var tokens = rawScopeValue.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            if (!IsValidScopeOrRole(token))
            {
                invalid.Add(SanitizeForError(token));
            }
        }

        return invalid;
    }

    /// <summary>
    /// Validates a ToolingManifest audience value (empty/"default", GUID, or api:///https:// URI without control chars).
    /// </summary>
    public static bool IsValidAudience(string? audience)
    {
        if (string.IsNullOrWhiteSpace(audience))
        {
            return true;
        }

        if (audience.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch)))
        {
            return false;
        }

        if (string.Equals(audience, "default", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Guid.TryParse(audience, out _))
        {
            return true;
        }

        if (Uri.TryCreate(audience, UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, "api", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Validates an MCP server name from ToolingManifest.json (non-empty, bounded length, no control or path chars).
    /// </summary>
    public static bool IsValidServerName(string? serverName)
    {
        if (string.IsNullOrWhiteSpace(serverName) || serverName.Length > MaxServerNameLength)
        {
            return false;
        }

        if (serverName.Contains("..", StringComparison.Ordinal) ||
            serverName.IndexOfAny(['/', '\\']) >= 0)
        {
            return false;
        }

        return !serverName.Any(char.IsControl);
    }

    /// <summary>
    /// Strictly validates the schema and scope/audience values inside a ToolingManifest.json file.
    /// </summary>
    public static async Task<List<string>> ValidateToolingManifestFileAsync(
        string manifestPath,
        CancellationToken cancellationToken = default,
        List<string>? warnings = null,
        ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);

        var errors = new List<string>();
        if (!File.Exists(manifestPath))
        {
            return errors;
        }

        FileSecurityHelper.WarnIfWritableByOthers(manifestPath, logger);

        string json;
        try
        {
            json = await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"Could not read ToolingManifest.json: {ex.Message}");
            return errors;
        }

        return ValidateToolingManifestJson(json, warnings);
    }

    /// <summary>
    /// Strictly validates parsed ToolingManifest.json content, returning a list of schema/format errors.
    /// Non-absolute server URLs and empty scope strings (which fall back to static mappings) are reported as warnings.
    /// </summary>
    public static List<string> ValidateToolingManifestJson(string jsonContent, List<string>? warnings = null)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(jsonContent))
        {
            errors.Add("ToolingManifest.json is empty.");
            return errors;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonContent);
        }
        catch (JsonException ex)
        {
            errors.Add($"ToolingManifest.json contains invalid JSON: {ex.Message}");
            return errors;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errors.Add("ToolingManifest.json root must be a JSON object.");
                return errors;
            }

            if (!root.TryGetProperty(McpConstants.ManifestProperties.McpServers, out var serversElement))
            {
                return errors;
            }

            if (serversElement.ValueKind != JsonValueKind.Array)
            {
                errors.Add($"'{McpConstants.ManifestProperties.McpServers}' must be a JSON array.");
                return errors;
            }

            var index = 0;
            foreach (var server in serversElement.EnumerateArray())
            {
                if (server.ValueKind != JsonValueKind.Object)
                {
                    errors.Add($"mcpServers[{index}] must be a JSON object.");
                    index++;
                    continue;
                }

                if (server.TryGetProperty(McpConstants.ManifestProperties.McpServerName, out var nameEl))
                {
                    if (nameEl.ValueKind != JsonValueKind.String || !IsValidServerName(nameEl.GetString()))
                    {
                        errors.Add($"mcpServers[{index}].mcpServerName is empty or contains invalid characters.");
                    }
                }
                else
                {
                    errors.Add($"mcpServers[{index}].mcpServerName is required.");
                }

                if (server.TryGetProperty(McpConstants.ManifestProperties.Scope, out var scopeEl) &&
                    scopeEl.ValueKind != JsonValueKind.Null)
                {
                    if (scopeEl.ValueKind != JsonValueKind.String)
                    {
                        errors.Add($"mcpServers[{index}].scope must be a string.");
                    }
                    else
                    {
                        var rawScope = scopeEl.GetString();
                        if (!string.Equals(rawScope, "null", StringComparison.OrdinalIgnoreCase))
                        {
                            if (rawScope is not null && rawScope.Any(char.IsControl))
                            {
                                errors.Add($"mcpServers[{index}].scope contains disallowed control characters.");
                            }
                            else if (string.IsNullOrWhiteSpace(rawScope))
                            {
                                // ManifestHelper intentionally falls back to built-in ServerScopeMappings when scope is empty.
                                warnings?.Add($"mcpServers[{index}].scope is empty; falling back to built-in server scope mapping.");
                            }
                            else
                            {
                                var invalidTokens = FindInvalidScopeTokens(rawScope);
                                if (invalidTokens.Count > 0)
                                {
                                    errors.Add($"mcpServers[{index}].scope contains invalid scope value(s): {string.Join(", ", invalidTokens)}.");
                                }
                            }
                        }
                    }
                }

                if (server.TryGetProperty(McpConstants.ManifestProperties.Audience, out var audienceEl) &&
                    audienceEl.ValueKind != JsonValueKind.Null)
                {
                    if (audienceEl.ValueKind != JsonValueKind.String || !IsValidAudience(audienceEl.GetString()))
                    {
                        errors.Add($"mcpServers[{index}].audience has an invalid format.");
                    }
                }

                if (server.TryGetProperty(McpConstants.ManifestProperties.Url, out var urlEl) &&
                    urlEl.ValueKind != JsonValueKind.Null)
                {
                    if (urlEl.ValueKind != JsonValueKind.String)
                    {
                        errors.Add($"mcpServers[{index}].url must be a string.");
                    }
                    else
                    {
                        var urlVal = urlEl.GetString();
                        if (!string.IsNullOrEmpty(urlVal))
                        {
                            if (urlVal.Any(char.IsControl))
                            {
                                errors.Add($"mcpServers[{index}].url contains disallowed control characters.");
                            }
                            else if (Uri.TryCreate(urlVal, UriKind.Absolute, out var parsedUrl))
                            {
                                if (parsedUrl.Scheme != Uri.UriSchemeHttp && parsedUrl.Scheme != Uri.UriSchemeHttps)
                                {
                                    errors.Add($"mcpServers[{index}].url must use an HTTP or HTTPS scheme.");
                                }
                            }
                            else
                            {
                                // Server identifiers such as "mcp_W365ComputerUse" appear in valid manifests; warn without blocking.
                                warnings?.Add($"mcpServers[{index}].url '{SanitizeForError(urlVal)}' is not an absolute HTTP/HTTPS URL.");
                            }
                        }
                    }
                }

                index++;
            }
        }

        return errors;
    }

    /// <summary>
    /// Reads ToolingManifest.json once into an immutable snapshot, computes its SHA-256 hash over the exact
    /// bytes read, validates its schema, and extracts audience scopes and server names from that same snapshot.
    /// </summary>
    public static async Task<(ToolingManifestSnapshot Snapshot, List<string> Errors)> LoadAndValidateToolingManifestSnapshotAsync(
        string manifestPath,
        string resolvedAtgAppId,
        CancellationToken cancellationToken = default,
        List<string>? warnings = null,
        ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedAtgAppId);

        if (!File.Exists(manifestPath))
        {
            var emptySnapshot = new ToolingManifestSnapshot(
                rawJson: null,
                sha256: null,
                resolvedAtgAppId: resolvedAtgAppId,
                scopesByAudience: ManifestHelper.GetScopesByAudienceFromJson(null, excludeLegacyAtg: false, resolvedAtgAppId: resolvedAtgAppId),
                serverNamesByAudience: new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase));
            return (emptySnapshot, new List<string>());
        }

        FileSecurityHelper.WarnIfWritableByOthers(manifestPath, logger);

        byte[] rawBytes;
        try
        {
            rawBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var unreadableSnapshot = new ToolingManifestSnapshot(
                rawJson: null,
                sha256: null,
                resolvedAtgAppId: resolvedAtgAppId,
                scopesByAudience: ManifestHelper.GetScopesByAudienceFromJson(null, excludeLegacyAtg: false, resolvedAtgAppId: resolvedAtgAppId),
                serverNamesByAudience: new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase));
            return (unreadableSnapshot, new List<string> { $"Could not read ToolingManifest.json: {ex.Message}" });
        }

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(rawBytes));
        using var memoryStream = new MemoryStream(rawBytes, writable: false);
        using var reader = new StreamReader(memoryStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var rawJson = reader.ReadToEnd();

        var errors = ValidateToolingManifestJson(rawJson, warnings);
        if (errors.Count > 0)
        {
            var invalidSnapshot = new ToolingManifestSnapshot(
                rawJson: rawJson,
                sha256: sha256,
                resolvedAtgAppId: resolvedAtgAppId,
                scopesByAudience: ManifestHelper.GetScopesByAudienceFromJson(null, excludeLegacyAtg: false, resolvedAtgAppId: resolvedAtgAppId),
                serverNamesByAudience: new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase));
            return (invalidSnapshot, errors);
        }

        var scopesByAudience = ManifestHelper.GetScopesByAudienceFromJson(rawJson, excludeLegacyAtg: false, resolvedAtgAppId: resolvedAtgAppId);
        var serverNamesByAudience = ManifestHelper.GetServerNamesByAudienceFromJson(rawJson, resolvedAtgAppId: resolvedAtgAppId);
        var snapshot = new ToolingManifestSnapshot(rawJson, sha256, resolvedAtgAppId, scopesByAudience, serverNamesByAudience);
        return (snapshot, errors);
    }

    /// <summary>
    /// Computes current file SHA-256 hashes and permission snapshots and diffs them against <see cref="Agent365Config.PermissionBaseline"/>.
    /// Unrelated sections omitted from <paramref name="scope"/> are carried forward verbatim from the existing baseline.
    /// When <paramref name="toolingManifestSnapshot"/> is provided, MCP hashing and scope extraction use that in-memory snapshot without re-reading disk.
    /// </summary>
    public static async Task<PermissionIntegrityDiff> EvaluateAsync(
        Agent365Config config,
        string? configPath,
        string? toolingManifestPath,
        string? resolvedAtgAppId = null,
        CancellationToken cancellationToken = default,
        PermissionBaselineScope scope = PermissionBaselineScope.All,
        ToolingManifestSnapshot? toolingManifestSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var baseline = config.PermissionBaseline;
        if (baseline is not null &&
            !string.IsNullOrWhiteSpace(baseline.TenantId) &&
            !string.IsNullOrWhiteSpace(config.TenantId) &&
            !string.Equals(baseline.TenantId, config.TenantId, StringComparison.OrdinalIgnoreCase))
        {
            // Never reuse or carry forward a saved baseline from a different tenant.
            baseline = null;
        }

        var evaluateCustom = scope.HasFlag(PermissionBaselineScope.Custom);
        var evaluateMcp = scope.HasFlag(PermissionBaselineScope.Mcp);
        var effectiveAtgAppId = resolvedAtgAppId ?? ConfigConstants.GetAgent365ToolsResourceAppId(config.Environment);

        var snapshot = new PermissionIntegrityBaseline
        {
            TenantId = !string.IsNullOrWhiteSpace(config.TenantId) ? config.TenantId : baseline?.TenantId,
            ConfigFileSha256 = evaluateCustom
                ? (!string.IsNullOrWhiteSpace(configPath) && File.Exists(configPath)
                    ? ArtifactIntegrityHelper.ComputeFileSha256(configPath)
                    : null)
                : baseline?.ConfigFileSha256,
            ToolingManifestSha256 = evaluateMcp
                ? (toolingManifestSnapshot is not null
                    ? toolingManifestSnapshot.Sha256
                    : (!string.IsNullOrWhiteSpace(toolingManifestPath) && File.Exists(toolingManifestPath)
                        ? ArtifactIntegrityHelper.ComputeFileSha256(toolingManifestPath)
                        : null))
                : baseline?.ToolingManifestSha256,
            KnownCustomPermissions = evaluateCustom
                ? BuildCustomPermissionsSnapshot(config)
                : ClonePermissionMap(baseline?.KnownCustomPermissions),
            KnownMcpPermissions = evaluateMcp
                ? (toolingManifestSnapshot is not null
                    ? BuildMcpPermissionsSnapshotFromMap(toolingManifestSnapshot.ScopesByAudience, effectiveAtgAppId)
                    : await BuildMcpPermissionsSnapshotAsync(
                        toolingManifestPath,
                        effectiveAtgAppId).ConfigureAwait(false))
                : ClonePermissionMap(baseline?.KnownMcpPermissions),
            UpdatedAtUtc = DateTime.UtcNow
        };

        var diff = new PermissionIntegrityDiff
        {
            CurrentSnapshot = snapshot
        };

        // Track first-run independently per section so evaluating one section does not falsely flag the other as expanded.
        var customBaselineRecorded = baseline?.KnownCustomPermissions is not null;
        var mcpBaselineRecorded = baseline?.KnownMcpPermissions is not null;
        var evaluatedCustomHasBaseline = evaluateCustom && customBaselineRecorded;
        var evaluatedMcpHasBaseline = evaluateMcp && mcpBaselineRecorded;

        if (baseline is null || ((evaluateCustom || evaluateMcp) && !evaluatedCustomHasBaseline && !evaluatedMcpHasBaseline))
        {
            diff.IsFirstRun = true;
            return diff;
        }

        if (evaluatedCustomHasBaseline)
        {
            diff.ConfigFileHashChanged = HasHashChanged(baseline.ConfigFileSha256, snapshot.ConfigFileSha256);
            ComputePermissionDiff(
                baseline.KnownCustomPermissions,
                snapshot.KnownCustomPermissions!,
                diff.AddedCustomPermissions,
                diff.RemovedCustomPermissions);
        }

        if (evaluatedMcpHasBaseline)
        {
            diff.ToolingManifestHashChanged = HasHashChanged(baseline.ToolingManifestSha256, snapshot.ToolingManifestSha256);
            ComputePermissionDiff(
                baseline.KnownMcpPermissions,
                snapshot.KnownMcpPermissions!,
                diff.AddedMcpPermissions,
                diff.RemovedMcpPermissions);
        }

        return diff;
    }

    private static Dictionary<string, List<string>>? ClonePermissionMap(Dictionary<string, List<string>>? source)
    {
        if (source is null)
        {
            return null;
        }

        var copy = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (resourceId, scopes) in source)
        {
            if (string.IsNullOrWhiteSpace(resourceId) || scopes is null)
            {
                continue;
            }

            copy[resourceId.Trim().ToLowerInvariant()] = scopes
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return copy;
    }

    /// <summary>
    /// Reads the persisted <see cref="PermissionIntegrityBaseline"/> from a generated config file when present.
    /// </summary>
    public static PermissionIntegrityBaseline? TryLoadBaselineFromGeneratedConfig(
        string generatedConfigPath,
        ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(generatedConfigPath) || !File.Exists(generatedConfigPath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(generatedConfigPath);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "permissionBaseline", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.Object)
                {
                    return JsonSerializer.Deserialize<PermissionIntegrityBaseline>(
                        prop.Value.GetRawText(),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            logger?.LogDebug(ex, "Could not read permissionBaseline from '{Path}'.", generatedConfigPath);
        }

        return null;
    }

    /// <summary>
    /// Logs any detected permission file modifications and newly added scopes/app roles.
    /// When <paramref name="enforceApproval"/> is true, unexpected permission expansion fails closed unless
    /// confirmed interactively or explicitly approved via <paramref name="approvePermissionChanges"/>.
    /// </summary>
    public static async Task<bool> ReviewAndConfirmChangesAsync(
        PermissionIntegrityDiff diff,
        ILogger? logger,
        IConfirmationProvider? confirmationProvider = null,
        bool promptOnExpansion = false,
        bool approvePermissionChanges = false,
        bool enforceApproval = true)
    {
        ArgumentNullException.ThrowIfNull(diff);

        if (diff.IsFirstRun)
        {
            logger?.LogInformation("Recording initial permission integrity baseline for a365.config.json and ToolingManifest.json.");
            if (diff.CurrentSnapshot.KnownCustomPermissions is not null)
            {
                foreach (var (resourceId, scopes) in diff.CurrentSnapshot.KnownCustomPermissions)
                {
                    logger?.LogInformation("  Baseline [a365.config.json] {ResourceAppId}: {Scopes}", resourceId, string.Join(", ", scopes));
                }
            }
            if (diff.CurrentSnapshot.KnownMcpPermissions is not null)
            {
                foreach (var (resourceId, scopes) in diff.CurrentSnapshot.KnownMcpPermissions)
                {
                    logger?.LogInformation("  Baseline [ToolingManifest.json] {ResourceAppId}: {Scopes}", resourceId, string.Join(", ", scopes));
                }
            }
            return true;
        }

        if (!diff.HasAnyFileChange && !diff.HasAnyPermissionChange)
        {
            return true;
        }

        var changedFiles = new List<string>();
        if (diff.ConfigFileHashChanged) changedFiles.Add(ConfigConstants.DefaultConfigFileName);
        if (diff.ToolingManifestHashChanged) changedFiles.Add(McpConstants.ToolingManifestFileName);

        if (changedFiles.Count > 0)
        {
            logger?.LogWarning(
                "Permission definition file(s) changed since the last recorded baseline: {Files}.",
                string.Join(", ", changedFiles));
        }

        if (diff.HasUnexpectedPermissionExpansion)
        {
            logger?.LogWarning("Unexpected permission expansion detected compared to the last approved baseline:");
            foreach (var added in diff.AddedCustomPermissions)
            {
                logger?.LogWarning("  + [a365.config.json] Resource {ResourceAppId}: {Scope}", added.ResourceAppId, added.Scope);
            }
            foreach (var added in diff.AddedMcpPermissions)
            {
                logger?.LogWarning("  + [ToolingManifest.json] Resource {ResourceAppId}: {Scope}", added.ResourceAppId, added.Scope);
            }
            logger?.LogWarning("Verify these changes in version control / code review before granting additional permissions.");
        }

        if (diff.RemovedCustomPermissions.Count > 0 || diff.RemovedMcpPermissions.Count > 0)
        {
            foreach (var removed in diff.RemovedCustomPermissions)
            {
                logger?.LogInformation("  - [a365.config.json] Removed {ResourceAppId}: {Scope}", removed.ResourceAppId, removed.Scope);
            }
            foreach (var removed in diff.RemovedMcpPermissions)
            {
                logger?.LogInformation("  - [ToolingManifest.json] Removed {ResourceAppId}: {Scope}", removed.ResourceAppId, removed.Scope);
            }
        }

        if (!enforceApproval || !diff.HasUnexpectedPermissionExpansion)
        {
            return true;
        }

        if (approvePermissionChanges)
        {
            logger?.LogInformation("Newly added permissions approved via --approve-permission-changes.");
            return true;
        }

        if (promptOnExpansion && confirmationProvider is not null)
        {
            var approved = await confirmationProvider
                .ConfirmAsync("Permission definition files added new scopes. Approve and continue applying permissions? [y/N]: ")
                .ConfigureAwait(false);
            if (!approved)
            {
                logger?.LogError("Permission configuration aborted because newly added permissions were not approved.");
                return false;
            }

            return true;
        }

        // Fail closed when confirmation cannot be obtained interactively (e.g., redirected stdin in CI or null provider).
        logger?.LogError(
            "Permission configuration aborted: unexpected permission expansion detected in non-interactive mode. " +
            "Review the added scopes above and re-run interactively or pass --approve-permission-changes.");
        return false;
    }

    private static Dictionary<string, List<string>> BuildCustomPermissionsSnapshot(Agent365Config config)
    {
        var snapshot = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (config.CustomBlueprintPermissions is null)
        {
            return snapshot;
        }

        foreach (var perm in config.CustomBlueprintPermissions)
        {
            if (string.IsNullOrWhiteSpace(perm.ResourceAppId))
            {
                continue;
            }

            var key = perm.ResourceAppId.Trim().ToLowerInvariant();
            if (!snapshot.TryGetValue(key, out var list))
            {
                list = new List<string>();
                snapshot[key] = list;
            }

            foreach (var scope in perm.Scopes)
            {
                if (!string.IsNullOrWhiteSpace(scope) &&
                    !list.Contains(scope.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(scope.Trim());
                }
            }

            list.Sort(StringComparer.OrdinalIgnoreCase);
        }

        return snapshot;
    }

    private static Dictionary<string, List<string>> BuildMcpPermissionsSnapshotFromMap(
        IReadOnlyDictionary<string, string[]> scopesByAudience,
        string resolvedAtgAppId)
    {
        var normalizedAtgId = resolvedAtgAppId.Trim().ToLowerInvariant();
        var snapshot = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [normalizedAtgId] = ["McpServersMetadata.Read.All"]
        };

        foreach (var (audience, scopes) in scopesByAudience)
        {
            snapshot[audience.Trim().ToLowerInvariant()] = scopes
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return snapshot;
    }

    private static async Task<Dictionary<string, List<string>>> BuildMcpPermissionsSnapshotAsync(
        string? toolingManifestPath,
        string resolvedAtgAppId)
    {
        // Always seed the unconditional ATG discovery scope so adding an empty ToolingManifest.json does not look like an expansion.
        var normalizedAtgId = resolvedAtgAppId.Trim().ToLowerInvariant();
        var snapshot = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [normalizedAtgId] = ["McpServersMetadata.Read.All"]
        };

        if (string.IsNullOrWhiteSpace(toolingManifestPath) || !File.Exists(toolingManifestPath))
        {
            return snapshot;
        }

        try
        {
            var validationErrors = await ValidateToolingManifestFileAsync(toolingManifestPath).ConfigureAwait(false);
            if (validationErrors.Count > 0)
            {
                return snapshot;
            }

            var scopesByAudience = await ManifestHelper.GetScopesByAudienceAsync(
                toolingManifestPath,
                excludeLegacyAtg: false,
                resolvedAtgAppId: resolvedAtgAppId).ConfigureAwait(false);

            foreach (var (audience, scopes) in scopesByAudience)
            {
                snapshot[audience.Trim().ToLowerInvariant()] = scopes
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Validation path surfaces malformed manifest errors separately; advisory snapshot stays resilient.
        }

        return snapshot;
    }

    private static void ComputePermissionDiff(
        Dictionary<string, List<string>>? baselineMap,
        Dictionary<string, List<string>> currentMap,
        List<PermissionChange> added,
        List<PermissionChange> removed)
    {
        var normalizedBaseline = NormalizePermissionMap(baselineMap);
        var normalizedCurrent = NormalizePermissionMap(currentMap);

        foreach (var (resourceId, currentScopes) in normalizedCurrent)
        {
            normalizedBaseline.TryGetValue(resourceId, out var priorScopes);
            priorScopes ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var scope in currentScopes.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            {
                if (!priorScopes.Contains(scope))
                {
                    added.Add(new PermissionChange(resourceId, scope));
                }
            }
        }

        foreach (var (resourceId, priorScopes) in normalizedBaseline)
        {
            normalizedCurrent.TryGetValue(resourceId, out var currentScopes);
            currentScopes ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var scope in priorScopes.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            {
                if (!currentScopes.Contains(scope))
                {
                    removed.Add(new PermissionChange(resourceId, scope));
                }
            }
        }
    }

    private static Dictionary<string, HashSet<string>> NormalizePermissionMap(Dictionary<string, List<string>>? map)
    {
        var normalized = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        if (map is null)
        {
            return normalized;
        }

        foreach (var (resourceId, scopes) in map)
        {
            if (string.IsNullOrWhiteSpace(resourceId) || scopes is null)
            {
                continue;
            }

            var key = resourceId.Trim().ToLowerInvariant();
            if (!normalized.TryGetValue(key, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                normalized[key] = set;
            }

            foreach (var scope in scopes)
            {
                if (!string.IsNullOrWhiteSpace(scope))
                {
                    set.Add(scope.Trim());
                }
            }
        }

        return normalized;
    }

    private static bool HasHashChanged(string? baselineHash, string? currentHash)
    {
        var hadBaseline = !string.IsNullOrWhiteSpace(baselineHash);
        var hasCurrent = !string.IsNullOrWhiteSpace(currentHash);
        if (!hadBaseline && !hasCurrent)
        {
            return false;
        }

        if (hadBaseline != hasCurrent)
        {
            return true;
        }

        return !ArtifactIntegrityHelper.ConstantTimeEqualsHex(baselineHash, currentHash);
    }

    private static string SanitizeForError(string value)
    {
        var chars = value.Select(c => char.IsControl(c) ? '?' : c).ToArray();
        var cleaned = new string(chars);
        return cleaned.Length > 60 ? cleaned[..60] + "..." : cleaned;
    }
}
