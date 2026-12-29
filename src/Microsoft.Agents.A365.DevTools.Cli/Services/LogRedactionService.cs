// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Agents.A365.DevTools.Cli.Constants;

namespace Microsoft.Agents.A365.DevTools.Cli.Services;

public sealed record LogRedactionResult(
    string RedactedContent,
    int EmailsRedacted,
    int IdsRedacted,
    int TokensRedacted,
    int UsernamesRedacted);

public interface ILogRedactionService
{
    LogRedactionResult Redact(string logContent, string sourceFilePath);
}

public sealed class LogRedactionService : ILogRedactionService
{
    public const string RedactionTimeoutPlaceholder = "<redaction-timeout>";

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    // JWT: three base64url segments separated by dots, starting with eyJ (header always begins {"
    private static readonly Regex JwtPattern = new(
        @"eyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]*",
        RegexOptions.Compiled,
        RegexTimeout);

    // Opaque Bearer tokens (defense-in-depth alongside JWT redaction)
    private static readonly Regex BearerTokenPattern = new(
        @"\bBearer\s+(?!<JWT-TOKEN>|<REDACTED>|<redacted>)[A-Za-z0-9._~+/=-]{16,}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Email addresses and Entra UPNs, including B2B guest #EXT# and internal apostrophes (e.g. o'brien@contoso.com)
    private static readonly Regex EmailPattern = new(
        @"[a-zA-Z0-9._%+\-]+(?:[#'][a-zA-Z0-9._%+\-]+)*#?@[a-zA-Z0-9.\-]+\.[a-zA-Z]{2,}",
        RegexOptions.Compiled,
        RegexTimeout);

    // URL-encoded email addresses / UPNs (%40, %23EXT%23, %27)
    private static readonly Regex UrlEncodedEmailPattern = new(
        @"[a-zA-Z0-9._+\-]+(?:(?:%27|%23|%2B|'|#)[a-zA-Z0-9._+\-]+)*(?:%23|#)?%40[a-zA-Z0-9.\-]+\.[a-zA-Z]{2,}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Standalone Entra tenant domain names (commercial, US Gov, China)
    private static readonly Regex TenantDomainPattern = new(
        @"\b[a-zA-Z0-9.-]+\.(?:onmicrosoft\.(?:com|us)|partner\.onmschina\.cn)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // GUIDs in 8-4-4-4-12 format (case-insensitive)
    private static readonly Regex GuidPattern = new(
        @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        RegexOptions.Compiled,
        RegexTimeout);

    // Supported Entra login/authority hosts carrying any tenant segment (GUID or custom verified domain)
    private static readonly Regex AuthorityTenantSegmentPattern = new(
        @"(https?://(?:login\.(?:microsoftonline\.(?:com|us)|partner\.microsoftonline\.cn)|sts\.windows\.net)/)([^/?#\s""'<>]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Tenant GUIDs appearing directly after a tenant label in text/exceptions (TenantId:, Tenant ID:, tenant ...)
    private static readonly Regex TenantContextGuidPattern = new(
        @"\b(tenant(?:\s*id)?(?:\s*[:=('""]\s*['""]?|\s+))([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Custom verified tenant domains appearing directly after a tenant label (e.g. "TenantId: example.org", "in tenant 'example.org'")
    private static readonly Regex TenantContextDomainPattern = new(
        @"\b(tenant(?:\s*id)?(?:\s*[:=('""]\s*['""]?|\s+))([a-zA-Z0-9-]+(?:\.[a-zA-Z0-9-]+)*\.[a-zA-Z]{2,})(?![a-zA-Z0-9.\-])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // OS path usernames supporting spaces, apostrophes, and punctuation in profile names
    // (e.g. C:\Users\Example O'Brien\..., /home/o'brien/..., /Users/Jane (Contractor)/...)
    private static readonly Regex WindowsPathUsernamePattern = new(
        @"([A-Za-z]:\\Users\\)(?!user:[0-9a-f]{8}\b|<username-\d+>)(?:([^/\\\s""<>|:;?*]+(?: +[^/\\\s""<>|:;?*]+)*)(?=\\)|([^/\\\s""'<>|:;?*]+(?:'[^/\\\s""'<>|:;?*]+)*))",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex UnixPathUsernamePattern = new(
        @"(/(?:Users|home)/)(?!user:[0-9a-f]{8}\b|<username-\d+>)(?:([^/\\\s""<>|:;?*]+(?: +[^/\\\s""<>|:;?*]+)*)(?=/)|([^/\\\s""'<>|:;?*]+(?:'[^/\\\s""'<>|:;?*]+)*))",
        RegexOptions.Compiled,
        RegexTimeout);

    // Diagnostic IDs that pair the log against server-side traces (random per-run, non-sensitive).
    // Covers TraceId, Trace ID, CorrelationId, Correlation ID, Server correlation ID (x-ms-correlation-id),
    // Telemetry server correlation ID, x-ms-correlation-id, request-id, and client-request-id.
    private static readonly Regex DiagnosticIdPattern = new(
        @"(?:Trace\s*Id|Correlation\s*Id(?:\s*\(x-ms-correlation-id\))?|x-ms-correlation-id|request-id|client-request-id)[""']?\s*[:=]\s*[""']?([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Matches already-pseudonymized values so repeated passes remain idempotent
    private static readonly Regex PseudonymPattern = new(
        @"^(?:tid|upn|obj|agent|user|id|sub):[0-9a-f]{8}$",
        RegexOptions.Compiled,
        RegexTimeout);

    // Documentation placeholders like <name> or <tenant-id> must not be hashed in guidance lines
    private static readonly Regex AnglePlaceholderPattern = new(
        @"^<[a-zA-Z0-9_-]+>$",
        RegexOptions.Compiled,
        RegexTimeout);

    // JSON secret fields in raw subprocess/HTTP diagnostic output
    private static readonly Regex JsonSecretFieldPattern = new(
        @"(""(?:clientSecret|secretText|access_token|refresh_token|id_token|password|agentBlueprintClientSecret)""\s*:\s*"")([^""\\]*(?:\\.[^""\\]*)*)("")",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // JSON tenant identifier fields (e.g. az account show output)
    private static readonly Regex JsonTenantFieldPattern = new(
        @"(""(?:tenantId|homeTenantId|tenantDefaultDomain|tenantDisplayName)""\s*:\s*"")([^""\\]*(?:\\.[^""\\]*)*)("")",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // JSON user/login-hint fields
    private static readonly Regex JsonUserFieldPattern = new(
        @"(""(?:userPrincipalName|mail|upn|preferred_username|unique_name|loginHint|managerEmail|agentUserPrincipalName)""\s*:\s*"")([^""\\]*(?:\\.[^""\\]*)*)("")",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // JSON agent/application display-name and description fields
    private static readonly Regex JsonAgentFieldPattern = new(
        @"(""(?:displayName|agentBlueprintDisplayName|agentIdentityDisplayName|agentDescription|botName|description)""\s*:\s*"")([^""\\]*(?:\\.[^""\\]*)*)("")",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Unquoted multiword --agent-name / -n / -vn values on Command / Running / Dry run banner lines
    private static readonly Regex BannerMultiwordAgentNamePattern = new(
        @"((?:Command\s*:\s*a365|Running\s+""a365|Dry run:\s*a365)[^\r\n]*?\s(?:--agent-name|-[vy]*n)(?:\s+|[=:]))(?!(?:""|'))([^\r\n""]+?)(?=\s+-|""|\r|\n|$)",
        RegexOptions.Compiled,
        RegexTimeout);

    // Secret-bearing CLI options in logged command invocations (space, '=', or ':' delimiter)
    private static readonly Regex CliSecretOptionPattern = new(
        @"((?:^|\s)--(?:access-token|api-key|auth-token|client-secret|idp-client-secret|password|refresh-token|token)(?:\s+|[=:]))(?:\""([^\""]*)\""|'([^']*)'|([^\s""']+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Tenant CLI options in logged command invocations (az, pwsh Connect-MgGraph, a365)
    private static readonly Regex CliTenantOptionPattern = new(
        @"((?:^|\s)(?:--tenant-id|--tenant|-TenantId)(?:\s+|[=:]))(?:\""([^\""]*)\""|'([^']*)'|([^\s""']+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Long agent name CLI option (case-insensitive)
    private static readonly Regex CliAgentNameOptionPattern = new(
        @"((?:^|\s)--agent-name(?:\s+|[=:]))(?:\""([^\""]*)\""|'([^']*)'|([^\s""']+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Short / bundled agent name CLI option (-n, -vn, -yn, -vyn; case-sensitive lowercase to avoid PowerShell -Name/-NoProfile)
    private static readonly Regex CliShortAgentNameOptionPattern = new(
        @"((?:^|\s)-[vy]*n(?:\s+|[=:]))(?:\""([^\""]*)\""|'([^']*)'|([^\s""']+))",
        RegexOptions.Compiled,
        RegexTimeout);

    // Bundled/attached short option form -n<value>, -vn<value>, -yn<value> (case-sensitive lowercase)
    private static readonly Regex CliAttachedShortAgentNamePattern = new(
        @"((?:^|\s)-[vy]*n)(?![=:\s])(?:\""([^\""]*)\""|'([^']*)'|([^\s""']+))",
        RegexOptions.Compiled,
        RegexTimeout);

    // Object-ID CLI options in logged command invocations (space, '=', or ':' delimiter)
    private static readonly Regex CliObjectIdOptionPattern = new(
        @"((?:^|\s)--(?:agent-blueprint-id|app-id|resource-app-id|environment-id|service-tree-id)(?:\s+|[=:]))(?:\""([^\""]*)\""|'([^']*)'|([^\s""']+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // OData displayName filter values in logged Graph URLs (raw or URI-escaped)
    private static readonly Regex ODataDisplayNamePattern = new(
        @"(displayName(?:\s|%20|\+)+eq(?:\s|%20|\+)+)(?:'((?:''|[^'])*)'|%27((?:%27%27|(?!%27)[^&\s])*)%27)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Quoted display-name phrases in duplicate-blueprint errors and summaries
    private static readonly Regex DisplayNameQuotedPhrasePattern = new(
        @"(with display name ')([^'\r\n]+)(')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Historical cleanup/bootstrap display-name log lines (handles parentheses and punctuation inside names)
    private static readonly Regex CleanupPreviewBlueprintNamePattern = new(
        @"((?:Would|Will) delete blueprint application:\s*)([^\r\n]+?)(\s*\((?:[0-9a-fA-F-]{36}|obj:[0-9a-f]{8}|<id-\d+>)\))",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CleanupInstanceLinePattern = new(
        @"(Instance:\s*)([^\r\n]+?)(\s*\(SP:)",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CleanupForInstancePattern = new(
        @"(for instance\s+)([^\r\n]+?)(\.\.\.)",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CleanupLinkedIdentitySpPattern = new(
        @"(Deleting linked agent identity SP\s+\S+\s+\()([^\r\n]+)(\)\.\.\.)",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CleanupBlueprintNotFoundPattern = new(
        @"(Blueprint ')([^'\r\n]+)(' not found in Entra)",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex FoundBlueprintOrSpPattern = new(
        @"((?:Found blueprint|Found service principal|Looking up blueprint by displayName|No blueprints found with displayName|Failed to look up blueprint by displayName):\s*)([^\r\n]+?)(?=\s*\(ObjectId:|\r|\n|$)",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CleanupNamedLabelLinePattern = new(
        @"((?:^|\n)(?:\[[^\]]+\]\s*\[[^\]]+\]\s*|\[[^\]]+\]\s*)?[ \t]*(?:(?:Blueprint|Identity)?DisplayName|Display Name|Name|Azure Messaging Endpoint|Deleting federated credential|Federated credential deleted|Failed to delete federated credential):\s*)([^\r\n]+)",
        RegexOptions.Compiled,
        RegexTimeout);

    // File extensions / public hostnames excluded from TenantContextDomainPattern
    private static readonly HashSet<string> NonTenantDomainSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".log", ".txt", ".cs", ".md", ".xml", ".yaml", ".yml", ".ps1", ".sh", ".exe", ".dll",
        "microsoft.com", "azure.com", "github.com", "windows.net", "microsoft.us"
    };

    // Sentinel strings that represent absent values rather than real identifiers
    private static readonly HashSet<string> SentinelValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "(none)",
        "(unknown)",
        "(not found)",
        "(unnamed)",
        "(missing)",
        "(null)",
        "unknown"
    };

    // Well-known multi-tenant authority aliases that do not identify a specific tenant
    private static readonly HashSet<string> WellKnownTenantAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        AuthenticationConstants.CommonTenantId,
        "organizations",
        "consumers"
    };

    // Public Microsoft / Agent 365 resource display names safe to preserve for diagnostics
    private static readonly HashSet<string> WellKnownPublicDisplayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft Graph",
        AuthenticationConstants.WellKnownClientAppDisplayName,
        "Agent 365 Tools",
        "Messaging Bot API",
        "Observability API",
        "Power Platform API"
    };

    // Well-known public Microsoft and Agent 365 resource app IDs. These appear verbatim in
    // product documentation and don't identify a specific tenant or user, so preserving them
    // is safe and makes the redacted log readable (the alias "<id-N>" tells you nothing about
    // which resource was being accessed). Values are sourced from AuthenticationConstants,
    // ConfigConstants, and PowerPlatformConstants — keep in sync if those constants change.
    // Tenant-specific service principal object IDs are NOT in this list and remain redacted.
    private static readonly HashSet<string> WellKnownPublicAppIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "00000003-0000-0000-c000-000000000000", // Microsoft Graph
        "5a807f24-c9de-44ee-a3a7-329e88a00ffc", // Agent 365 Messaging Bot API
        "9b975845-388f-4429-889e-eab1ef63949c", // Agent 365 Observability API
        ConfigConstants.GccObservabilityApiAppId,
        ConfigConstants.GccHighObservabilityApiAppId,
        ConfigConstants.DodObservabilityApiAppId,
        "8578e004-a5c6-46e7-913e-12f58912df43", // Power Platform API (Connectivity)
        "ea9ffc3e-8a23-4a7d-836d-234d7c7565c1", // Agent 365 Tools (MCP audience, production)
        AuthenticationConstants.WellKnownClientAppId, // Agent 365 CLI (well-known first-party application)
        AuthenticationConstants.A365ManagerAppId, // Agent 365 manager application
        AuthenticationConstants.AgentXAppId, // AgentX service application
        AuthenticationConstants.AzureCliClientId, // Azure CLI first-party client
        AuthenticationConstants.PowershellClientId, // Azure PowerShell first-party client
        AuthenticationConstants.GraphPowershellClientId, // Microsoft Graph Command Line Tools
        AuthenticationConstants.GlobalAdminRoleTemplateId, // Built-in Entra role template
        AuthenticationConstants.AgentIdAdminRoleTemplateId, // Built-in Entra role template
    };

    /// <summary>
    /// Returns true if <paramref name="value"/> is a well-known public Microsoft or Agent 365 ID.
    /// </summary>
    public static bool IsWellKnownPublicAppId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && WellKnownPublicAppIds.Contains(value.Trim());

    /// <summary>
    /// Computes a deterministic short SHA-256 pseudonym (<c>{prefix}:{8-hex}</c>) for forensic correlation
    /// without recording raw sensitive values in logs. Idempotent on already-pseudonymized values.
    /// </summary>
    public static string HashIdentifier(string prefix, string? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        if (string.IsNullOrWhiteSpace(value))
            return "(none)";

        var trimmed = value.Trim();
        if (SentinelValues.Contains(trimmed)
            || PseudonymPattern.IsMatch(trimmed)
            || AnglePlaceholderPattern.IsMatch(trimmed))
        {
            return trimmed;
        }

        var normalized = trimmed.ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        var shortHex = Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant();
        return $"{prefix}:{shortHex}";
    }

    /// <summary>
    /// Pseudonymizes a tenant ID (GUID or domain) while preserving multi-tenant authority aliases like "common".
    /// </summary>
    public static string RedactTenantId(string? tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
            return "(none)";

        var trimmed = tenantId.Trim();
        if (WellKnownTenantAliases.Contains(trimmed))
            return trimmed;

        return HashIdentifier("tid", trimmed);
    }

    /// <summary>
    /// Pseudonymizes a user UPN, email address, or login hint.
    /// </summary>
    public static string RedactUserIdentifier(string? userOrLoginHint) =>
        HashIdentifier("upn", userOrLoginHint);

    /// <summary>
    /// Pseudonymizes a tenant-specific Entra object, application, or resource ID while preserving
    /// well-known public Microsoft and Agent 365 application IDs.
    /// </summary>
    public static string RedactObjectId(string? objectId)
    {
        if (string.IsNullOrWhiteSpace(objectId))
            return "(none)";

        var trimmed = objectId.Trim();
        if (WellKnownPublicAppIds.Contains(trimmed))
            return trimmed;

        return HashIdentifier("obj", trimmed);
    }

    /// <summary>
    /// Pseudonymizes an agent, blueprint, instance, bot, or credential display name while preserving
    /// well-known public Microsoft and Agent 365 resource names.
    /// </summary>
    public static string RedactAgentName(string? agentName)
    {
        if (string.IsNullOrWhiteSpace(agentName))
            return "(none)";

        var trimmed = agentName.Trim();
        if (WellKnownPublicDisplayNames.Contains(trimmed))
            return trimmed;

        if (Guid.TryParse(trimmed, out _))
            return RedactObjectId(trimmed);

        return HashIdentifier("agent", trimmed);
    }

    /// <summary>
    /// Sanitizes a single local runtime log line or exception text so raw tokens, UPNs/login hints,
    /// tenant IDs, agent names in URLs/JSON/CLI flags, object GUIDs, and OS usernames are replaced
    /// with deterministic pseudonyms while preserving diagnostic and well-known public IDs.
    /// </summary>
    public static string SanitizeRuntimeLogLine(string input)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        try
        {
            var preserveGuids = new HashSet<string>(WellKnownPublicAppIds, StringComparer.OrdinalIgnoreCase);
            foreach (Match m in DiagnosticIdPattern.Matches(input))
                preserveGuids.Add(m.Groups[1].Value);

            // 1. Tokens first so embedded dots/characters cannot interact with later patterns.
            var output = JwtPattern.Replace(input, "<JWT-TOKEN>");
            output = BearerTokenPattern.Replace(output, "Bearer <REDACTED>");

            // 2. JSON secret fields.
            output = JsonSecretFieldPattern.Replace(output, m =>
                string.IsNullOrWhiteSpace(m.Groups[2].Value) ? m.Value : $"{m.Groups[1].Value}<REDACTED>{m.Groups[3].Value}");

            // 3. CLI option values in logged command lines (banners, space, '=', ':', and bundled/attached -n/-vn).
            output = BannerMultiwordAgentNamePattern.Replace(output, m => $"{m.Groups[1].Value}{RedactAgentName(m.Groups[2].Value)}");
            output = CliSecretOptionPattern.Replace(output, m => ReplaceCliOptionValue(m, _ => "<redacted>"));
            output = CliTenantOptionPattern.Replace(output, m => ReplaceCliOptionValue(m, RedactTenantId));
            output = CliAgentNameOptionPattern.Replace(output, m => ReplaceCliOptionValue(m, RedactAgentName));
            output = CliShortAgentNameOptionPattern.Replace(output, m => ReplaceCliOptionValue(m, RedactAgentName));
            output = CliAttachedShortAgentNamePattern.Replace(output, m => ReplaceCliOptionValue(m, RedactAgentName));
            output = CliObjectIdOptionPattern.Replace(output, m => ReplaceCliOptionValue(m, RedactObjectId));

            // 4. Structured JSON identifier fields (e.g. az account show trace, Graph bodies).
            output = JsonTenantFieldPattern.Replace(output, m =>
                string.IsNullOrWhiteSpace(m.Groups[2].Value) ? m.Value : $"{m.Groups[1].Value}{RedactTenantId(m.Groups[2].Value)}{m.Groups[3].Value}");
            output = JsonUserFieldPattern.Replace(output, m =>
                string.IsNullOrWhiteSpace(m.Groups[2].Value) ? m.Value : $"{m.Groups[1].Value}{RedactUserIdentifier(m.Groups[2].Value)}{m.Groups[3].Value}");
            output = JsonAgentFieldPattern.Replace(output, m =>
                string.IsNullOrWhiteSpace(m.Groups[2].Value) ? m.Value : $"{m.Groups[1].Value}{RedactAgentName(m.Groups[2].Value)}{m.Groups[3].Value}");

            // 5. OData displayName filter clauses and duplicate-blueprint display-name phrases.
            output = ReplaceODataDisplayNames(output, RedactAgentName);
            output = DisplayNameQuotedPhrasePattern.Replace(output, m => $"{m.Groups[1].Value}{RedactAgentName(m.Groups[2].Value)}{m.Groups[3].Value}");

            // 6. Emails / UPNs (raw, B2B #EXT#, apostrophes, and URL-encoded %40) before tenant domains.
            output = EmailPattern.Replace(output, m => RedactUserIdentifier(m.Value));
            output = UrlEncodedEmailPattern.Replace(output, m => RedactUserIdentifier(SafeUnescapeDataString(m.Value)));

            // 7. Supported Entra authority URL tenant segments (GUIDs and custom verified domains).
            output = AuthorityTenantSegmentPattern.Replace(output, m =>
            {
                var segment = m.Groups[2].Value;
                if (IsPreservedAuthoritySegment(segment, preserveGuids))
                    return m.Value;
                return m.Groups[1].Value + RedactTenantId(segment);
            });

            // 8. Standalone *.onmicrosoft.* tenant domains and tenant-labeled GUIDs/custom domains.
            output = TenantDomainPattern.Replace(output, m => RedactTenantId(m.Value));
            output = TenantContextGuidPattern.Replace(output, m =>
                preserveGuids.Contains(m.Groups[2].Value)
                    ? m.Value
                    : m.Groups[1].Value + RedactTenantId(m.Groups[2].Value));
            output = TenantContextDomainPattern.Replace(output, m =>
                ShouldRedactTenantContextDomain(m.Groups[2].Value)
                    ? m.Groups[1].Value + RedactTenantId(m.Groups[2].Value)
                    : m.Value);

            // 9. Remaining GUIDs (preserve diagnostic IDs and well-known public app IDs).
            output = GuidPattern.Replace(output, m =>
                preserveGuids.Contains(m.Value) ? m.Value : HashIdentifier("obj", m.Value));

            // 10. OS path usernames (including spaced profile directory names).
            output = ReplacePathUsernames(output, username => HashIdentifier("user", username));

            return output;
        }
        catch (RegexMatchTimeoutException)
        {
            return RedactionTimeoutPlaceholder;
        }
    }

    private static string ReplaceCliOptionValue(Match m, Func<string, string> transform)
    {
        var prefix = m.Groups[1].Value;
        if (m.Groups[2].Success)
            return $"{prefix}\"{transform(m.Groups[2].Value)}\"";
        if (m.Groups[3].Success)
            return $"{prefix}'{transform(m.Groups[3].Value)}'";

        // Preserve trailing ellipsis punctuation outside the transformed token so already-pseudonymized values aren't re-hashed.
        var raw = m.Groups[4].Value;
        if (raw.EndsWith("...", StringComparison.Ordinal) && raw.Length > 3)
            return $"{prefix}{transform(raw[..^3])}...";

        return $"{prefix}{transform(raw)}";
    }

    private static string ReplaceODataDisplayNames(string input, Func<string, string> transform) =>
        ODataDisplayNamePattern.Replace(input, m =>
        {
            var prefix = m.Groups[1].Value;
            if (m.Groups[2].Success)
            {
                var raw = m.Groups[2].Value.Replace("''", "'", StringComparison.Ordinal);
                return $"{prefix}'{transform(raw)}'";
            }

            var unescaped = SafeUnescapeDataString(m.Groups[3].Value).Replace("''", "'", StringComparison.Ordinal);
            return $"{prefix}%27{transform(unescaped)}%27";
        });

    private static string ReplacePathUsernames(string input, Func<string, string> transform)
    {
        var output = WindowsPathUsernamePattern.Replace(input, m =>
        {
            var prefix = m.Groups[1].Value;
            var username = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            if (PseudonymPattern.IsMatch(username) || AnglePlaceholderPattern.IsMatch(username))
                return m.Value;
            return prefix + transform(username);
        });

        output = UnixPathUsernamePattern.Replace(output, m =>
        {
            var prefix = m.Groups[1].Value;
            var username = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            if (PseudonymPattern.IsMatch(username) || AnglePlaceholderPattern.IsMatch(username))
                return m.Value;
            return prefix + transform(username);
        });

        return output;
    }

    private static bool IsPreservedAuthoritySegment(string segment, HashSet<string> preserveGuids) =>
        WellKnownTenantAliases.Contains(segment)
        || PseudonymPattern.IsMatch(segment)
        || AnglePlaceholderPattern.IsMatch(segment)
        || preserveGuids.Contains(segment);

    private static bool ShouldRedactTenantContextDomain(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)
            || PseudonymPattern.IsMatch(candidate)
            || AnglePlaceholderPattern.IsMatch(candidate)
            || WellKnownTenantAliases.Contains(candidate))
        {
            return false;
        }

        foreach (var suffix in NonTenantDomainSuffixes)
        {
            if (candidate.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static string SafeUnescapeDataString(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    public LogRedactionResult Redact(string logContent, string sourceFilePath) =>
        RedactCore(logContent, sourceFilePath, lineHook: null);

    // Test seam for deterministic line-by-line timeout isolation tests.
    internal LogRedactionResult RedactCore(string logContent, string sourceFilePath, Action<string>? lineHook)
    {
        ArgumentNullException.ThrowIfNull(logContent);

        // Consistent alias maps: same value always maps to the same placeholder
        var emailMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var guidMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var agentMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var usernameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int tokenCount = 0;
        int timedOutLines = 0;

        // Build the preserve-GUID set line-by-line so one pathological line cannot lose diagnostic IDs on other lines.
        var preserveGuids = new HashSet<string>(WellKnownPublicAppIds, StringComparer.OrdinalIgnoreCase);
        foreach (var (line, _) in SplitLinesPreservingEndings(logContent))
        {
            try
            {
                foreach (Match m in DiagnosticIdPattern.Matches(line))
                    preserveGuids.Add(m.Groups[1].Value);
            }
            catch (RegexMatchTimeoutException)
            {
                // Ignore timeout during diagnostic scan; the redaction pass below isolates this line.
            }
        }

        // Process body line-by-line so a single RegexMatchTimeoutException replaces only that line
        // instead of discarding the entire exported diagnostic log.
        var bodyBuilder = new StringBuilder(logContent.Length);
        foreach (var (line, lineEnding) in SplitLinesPreservingEndings(logContent))
        {
            var redactedLine = RedactSingleUnit(
                line, emailMap, guidMap, agentMap, usernameMap, preserveGuids, ref tokenCount, ref timedOutLines, lineHook);
            bodyBuilder.Append(redactedLine);
            bodyBuilder.Append(lineEnding);
        }

        // The header line runs through the same redaction pipeline so usernames/emails/GUIDs in the source path don't leak.
        var redactedSourcePath = RedactSingleUnit(
            sourceFilePath, emailMap, guidMap, agentMap, usernameMap, preserveGuids, ref tokenCount, ref timedOutLines, lineHook: null);

        var totalIdsRedacted = guidMap.Count + agentMap.Count;
        var header = BuildHeader(redactedSourcePath, emailMap.Count, totalIdsRedacted, tokenCount, usernameMap.Count, timedOutLines);
        return new LogRedactionResult(
            RedactedContent: header + bodyBuilder,
            EmailsRedacted: emailMap.Count,
            IdsRedacted: totalIdsRedacted,
            TokensRedacted: tokenCount,
            UsernamesRedacted: usernameMap.Count);
    }

    private static IEnumerable<(string Line, string LineEnding)> SplitLinesPreservingEndings(string text)
    {
        if (text.Length == 0)
            yield break;

        var start = 0;
        while (start < text.Length)
        {
            var lf = text.IndexOf('\n', start);
            if (lf < 0)
            {
                yield return (text[start..], string.Empty);
                yield break;
            }

            if (lf > start && text[lf - 1] == '\r')
                yield return (text[start..(lf - 1)], "\r\n");
            else
                yield return (text[start..lf], "\n");

            start = lf + 1;
        }
    }

    private static string RedactSingleUnit(
        string input,
        Dictionary<string, string> emailMap,
        Dictionary<string, string> guidMap,
        Dictionary<string, string> agentMap,
        Dictionary<string, string> usernameMap,
        HashSet<string> preserveGuids,
        ref int tokenCount,
        ref int timedOutLines,
        Action<string>? lineHook)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        // C# lambdas cannot capture ref parameters, so mirror the count locally and write back afterwards.
        int localTokenCount = tokenCount;
        try
        {
            lineHook?.Invoke(input);

            // 1. JWT tokens, Bearer tokens, and JSON secrets first.
            var output = JwtPattern.Replace(input, _ =>
            {
                localTokenCount++;
                return "<JWT-TOKEN>";
            });
            output = BearerTokenPattern.Replace(output, _ =>
            {
                localTokenCount++;
                return "Bearer <REDACTED>";
            });
            output = JsonSecretFieldPattern.Replace(output, m =>
            {
                if (string.IsNullOrWhiteSpace(m.Groups[2].Value))
                    return m.Value;
                localTokenCount++;
                return $"{m.Groups[1].Value}<REDACTED>{m.Groups[3].Value}";
            });

            // 2. CLI command banners (handles historical pre-upgrade multiword values as well as runtime logs).
            output = BannerMultiwordAgentNamePattern.Replace(output, m =>
                $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}");
            output = CliSecretOptionPattern.Replace(output, m => ReplaceCliOptionValue(m, val =>
            {
                if (AnglePlaceholderPattern.IsMatch(val))
                    return val;
                localTokenCount++;
                return "<redacted>";
            }));
            output = CliTenantOptionPattern.Replace(output, m => ReplaceCliOptionValue(m, val =>
                GetOrAddTenantAlias(val, guidMap, preserveGuids)));
            output = CliAgentNameOptionPattern.Replace(output, m => ReplaceCliOptionValue(m, val =>
                GetOrAddAgentAlias(val, agentMap, guidMap, preserveGuids)));
            output = CliShortAgentNameOptionPattern.Replace(output, m => ReplaceCliOptionValue(m, val =>
                GetOrAddAgentAlias(val, agentMap, guidMap, preserveGuids)));
            output = CliAttachedShortAgentNamePattern.Replace(output, m => ReplaceCliOptionValue(m, val =>
                GetOrAddAgentAlias(val, agentMap, guidMap, preserveGuids)));
            output = CliObjectIdOptionPattern.Replace(output, m => ReplaceCliOptionValue(m, val =>
                GetOrAddGuidAlias(val, guidMap, preserveGuids)));

            // 3. Structured JSON identifier fields (e.g. az account show / Graph bodies).
            output = JsonTenantFieldPattern.Replace(output, m =>
                string.IsNullOrWhiteSpace(m.Groups[2].Value)
                    ? m.Value
                    : $"{m.Groups[1].Value}{GetOrAddTenantAlias(m.Groups[2].Value, guidMap, preserveGuids)}{m.Groups[3].Value}");
            output = JsonUserFieldPattern.Replace(output, m =>
                string.IsNullOrWhiteSpace(m.Groups[2].Value)
                    ? m.Value
                    : $"{m.Groups[1].Value}{GetOrAddEmailAlias(m.Groups[2].Value, emailMap)}{m.Groups[3].Value}");
            output = JsonAgentFieldPattern.Replace(output, m =>
                string.IsNullOrWhiteSpace(m.Groups[2].Value)
                    ? m.Value
                    : $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");

            // 4. OData displayName clauses, duplicate-blueprint errors, and historical cleanup/bootstrap display-name lines.
            output = ReplaceODataDisplayNames(output, val => GetOrAddAgentAlias(val, agentMap, guidMap, preserveGuids));
            output = DisplayNameQuotedPhrasePattern.Replace(output, m =>
                $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
            output = CleanupPreviewBlueprintNamePattern.Replace(output, m =>
                $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
            output = CleanupInstanceLinePattern.Replace(output, m =>
                $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
            output = CleanupForInstancePattern.Replace(output, m =>
                $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
            output = CleanupLinkedIdentitySpPattern.Replace(output, m =>
                $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
            output = CleanupBlueprintNotFoundPattern.Replace(output, m =>
                $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
            output = FoundBlueprintOrSpPattern.Replace(output, m =>
                $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}");
            output = CleanupNamedLabelLinePattern.Replace(output, m =>
                $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}");

            // 5. Emails / UPNs (raw, B2B #EXT#, apostrophes, and URL-encoded %40).
            output = EmailPattern.Replace(output, m => GetOrAddEmailAlias(m.Value, emailMap));
            output = UrlEncodedEmailPattern.Replace(output, m => GetOrAddEmailAlias(SafeUnescapeDataString(m.Value), emailMap));

            // 6. Supported Entra authority URL tenant segments (GUIDs and custom verified domains).
            output = AuthorityTenantSegmentPattern.Replace(output, m =>
            {
                var segment = m.Groups[2].Value;
                if (IsPreservedAuthoritySegment(segment, preserveGuids))
                    return m.Value;
                return m.Groups[1].Value + GetOrAddTenantAlias(segment, guidMap, preserveGuids);
            });

            // 7. Standalone *.onmicrosoft.* tenant domains and tenant-labeled custom domains.
            output = TenantDomainPattern.Replace(output, m => GetOrAddTenantAlias(m.Value, guidMap, preserveGuids));
            output = TenantContextDomainPattern.Replace(output, m =>
                ShouldRedactTenantContextDomain(m.Groups[2].Value)
                    ? m.Groups[1].Value + GetOrAddTenantAlias(m.Groups[2].Value, guidMap, preserveGuids)
                    : m.Value);

            // 8. GUIDs with consistent aliases (preserving diagnostic IDs and well-known public appIds).
            output = GuidPattern.Replace(output, m => GetOrAddGuidAlias(m.Value, guidMap, preserveGuids));

            // 9. OS path usernames (including spaced and apostrophe profile names).
            output = ReplacePathUsernames(output, rawUsername =>
            {
                var key = rawUsername.ToLowerInvariant();
                if (!usernameMap.TryGetValue(key, out var alias))
                {
                    alias = $"<username-{usernameMap.Count + 1}>";
                    usernameMap[key] = alias;
                }
                return alias;
            });

            return output;
        }
        catch (RegexMatchTimeoutException)
        {
            timedOutLines++;
            return RedactionTimeoutPlaceholder;
        }
        finally
        {
            tokenCount = localTokenCount;
        }
    }

    private static string GetOrAddEmailAlias(string value, Dictionary<string, string> emailMap)
    {
        var trimmed = value.Trim();
        if (string.IsNullOrEmpty(trimmed)
            || SentinelValues.Contains(trimmed)
            || PseudonymPattern.IsMatch(trimmed)
            || AnglePlaceholderPattern.IsMatch(trimmed))
        {
            return trimmed;
        }

        var key = trimmed.ToLowerInvariant();
        if (!emailMap.TryGetValue(key, out var alias))
        {
            alias = $"<email-{emailMap.Count + 1}>";
            emailMap[key] = alias;
        }
        return alias;
    }

    private static string GetOrAddTenantAlias(
        string value,
        Dictionary<string, string> guidMap,
        HashSet<string> preserveGuids)
    {
        var trimmed = value.Trim();
        if (string.IsNullOrEmpty(trimmed)
            || SentinelValues.Contains(trimmed)
            || WellKnownTenantAliases.Contains(trimmed)
            || PseudonymPattern.IsMatch(trimmed)
            || AnglePlaceholderPattern.IsMatch(trimmed)
            || preserveGuids.Contains(trimmed))
        {
            return trimmed;
        }

        return GetOrAddGuidAlias(trimmed, guidMap, preserveGuids);
    }

    private static string GetOrAddGuidAlias(
        string value,
        Dictionary<string, string> guidMap,
        HashSet<string> preserveGuids)
    {
        var trimmed = value.Trim();
        if (string.IsNullOrEmpty(trimmed)
            || SentinelValues.Contains(trimmed)
            || PseudonymPattern.IsMatch(trimmed)
            || AnglePlaceholderPattern.IsMatch(trimmed)
            || preserveGuids.Contains(trimmed))
        {
            return trimmed;
        }

        var key = trimmed.ToLowerInvariant();
        if (!guidMap.TryGetValue(key, out var alias))
        {
            alias = $"<id-{guidMap.Count + 1}>";
            guidMap[key] = alias;
        }
        return alias;
    }

    private static string GetOrAddAgentAlias(
        string value,
        Dictionary<string, string> agentMap,
        Dictionary<string, string> guidMap,
        HashSet<string> preserveGuids)
    {
        var trimmed = value.Trim();
        if (string.IsNullOrEmpty(trimmed)
            || SentinelValues.Contains(trimmed)
            || WellKnownPublicDisplayNames.Contains(trimmed)
            || PseudonymPattern.IsMatch(trimmed)
            || AnglePlaceholderPattern.IsMatch(trimmed))
        {
            return trimmed;
        }

        if (Guid.TryParse(trimmed, out _))
            return GetOrAddGuidAlias(trimmed, guidMap, preserveGuids);

        var key = trimmed.ToLowerInvariant();
        if (!agentMap.TryGetValue(key, out var alias))
        {
            alias = $"<agent-{agentMap.Count + 1}>";
            agentMap[key] = alias;
        }
        return alias;
    }

    private static string BuildHeader(string sourceFilePath, int emails, int ids, int tokens, int usernames, int timedOutLines = 0)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Redacted by a365 logs export - {DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}");
        sb.AppendLine($"# {emails} email(s), {ids} id(s), {tokens} JWT token(s), {usernames} username(s) replaced");
        if (timedOutLines > 0)
            sb.AppendLine($"# WARNING: {timedOutLines} line(s) replaced with {RedactionTimeoutPlaceholder} due to redaction timeout");
        sb.AppendLine($"# Original: {sourceFilePath}");
        sb.AppendLine("#");
        return sb.ToString();
    }
}
