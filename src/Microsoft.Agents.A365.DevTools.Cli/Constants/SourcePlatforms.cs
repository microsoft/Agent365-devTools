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

    private static readonly string[] KnownSourceAgentIdPrefixes =
    [
        "ocid1.genaiagent.",
        "arn:aws:bedrock:",
        "arn:aws:bedrock-agentcore:",
        "snowflake:cortex:",
        "uipath:orchestrator::",
        "genie-",
        "databricks:unity-catalog:",
        "servicenow:ai-agent-studio::",
        "salesforce:agentforce::",
        "anthropic:managed-agents::",
        "openai:agents-api::",
        "sap:agent-gateway::",
        "workday:asor::",
    ];

    /// <summary>
    /// Returns true when <paramref name="value"/> (trimmed, case-insensitive) looks like a source agent ID
    /// written by one of the backend's connected-platform syncs. Used only to warn, never to block.
    /// Mirrors the backend's <c>SdkSourceAgentIdRules</c> and must be kept in sync with it.
    /// </summary>
    public static bool LooksLikeKnownSourceAgentId(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;

        if (KnownSourceAgentIdPrefixes.Any(p => trimmed.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            return true;

        // Google IDs are stored URL-encoded (e.g. projects%2f...%2freasoningEngines%2f...).
        if (!trimmed.StartsWith("projects%2f", StringComparison.OrdinalIgnoreCase))
            return false;

        return trimmed.Contains("%2freasoningengines%2f", StringComparison.OrdinalIgnoreCase)
            || (trimmed.Contains("%2fengines%2f", StringComparison.OrdinalIgnoreCase)
                && trimmed.Contains("%2fagents%2f", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Error text for an unknown platform; <paramref name="source"/> names the option or config field.</summary>
    public static string InvalidPlatformMessage(string source, string value) =>
        $"Invalid {source} value '{value}'. Allowed values: {string.Join(", ", All)}.";
}
