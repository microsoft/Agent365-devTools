// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Microsoft.Agents.A365.DevTools.Cli.Models;

/// <summary>
/// Persisted integrity hashes and permission snapshots for a365.config.json and ToolingManifest.json.
/// Stored in the owner-protected generated state file to detect unexpected permission changes.
/// </summary>
public sealed class PermissionIntegrityBaseline
{
    /// <summary>
    /// SHA-256 hex digest of a365.config.json at the last recorded baseline.
    /// </summary>
    [JsonPropertyName("configFileSha256")]
    public string? ConfigFileSha256 { get; set; }

    /// <summary>
    /// SHA-256 hex digest of ToolingManifest.json at the last recorded baseline.
    /// </summary>
    [JsonPropertyName("toolingManifestSha256")]
    public string? ToolingManifestSha256 { get; set; }

    /// <summary>
    /// Snapshot of custom blueprint permissions (resourceAppId to sorted scopes) from a365.config.json.
    /// </summary>
    [JsonPropertyName("knownCustomPermissions")]
    public Dictionary<string, List<string>> KnownCustomPermissions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Snapshot of MCP server permissions (audience resourceAppId to sorted scopes) from ToolingManifest.json.
    /// </summary>
    [JsonPropertyName("knownMcpPermissions")]
    public Dictionary<string, List<string>> KnownMcpPermissions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// UTC timestamp when this baseline was recorded.
    /// </summary>
    [JsonPropertyName("updatedAtUtc")]
    public DateTime? UpdatedAtUtc { get; set; }
}
