// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Agents.A365.DevTools.Cli.Constants;

/// <summary>
/// External platforms accepted by <c>--source-platform</c> and the <c>sourcePlatform</c> config field.
/// Mirrors the originating stores Connected Platform sync uses, so the values must match them exactly.
/// </summary>
public static class SourcePlatforms
{
    public static readonly IReadOnlyList<string> All =
    [
        "AmazonBedrock",
        "AnthropicClaude",
        "BedrockAgentCore",
        "Databricks",
        "DatabricksUnityCatalog",
        "DatabricksUnityCatalogAws",
        "DatabricksUnityCatalogGcp",
        "GoogleGemini",
        "GoogleVertexAI",
        "OCIGenAI",
        "OpenAI",
        "Salesforce",
        "SAP",
        "ServiceNow",
        "SnowflakeAI",
        "UiPath",
    ];

    /// <summary>
    /// Returns the canonical platform name for a case-insensitive match, or null when the value is blank or unknown.
    /// </summary>
    public static string? Normalize(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;
        return All.FirstOrDefault(p => string.Equals(p, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Error text for an unknown platform; <paramref name="source"/> names the option or config field.</summary>
    public static string InvalidPlatformMessage(string source, string value) =>
        $"Invalid {source} value '{value}'. Allowed values: {string.Join(", ", All)}.";
}
