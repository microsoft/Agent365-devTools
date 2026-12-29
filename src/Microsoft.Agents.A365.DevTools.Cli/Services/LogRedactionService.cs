// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

    // Email addresses and Entra UPNs, including B2B guest #EXT#, internal apostrophes, and !, ^, ~ local-part chars.
    // Local part is atomic and domain label repetition is RFC-bounded to stay linear-time on pathological inputs.
    private static readonly Regex EmailPattern = new(
        @"(?<![a-zA-Z0-9._%+\-!^~])(?>[a-zA-Z0-9._%+\-!^~]{1,128})(?>(?:[#'](?>[a-zA-Z0-9._%+\-!^~]{1,64})){0,4})#?@(?>[A-Za-z0-9\-]{1,63}\.){1,16}[A-Za-z]{2,24}\b",
        RegexOptions.Compiled,
        RegexTimeout);

    // URL-encoded email addresses / UPNs (%40, %23EXT%23, %27, %21, %5E, %7E) with bounded domain repetition.
    private static readonly Regex UrlEncodedEmailPattern = new(
        @"(?<![a-zA-Z0-9._+\-!^~])(?>[a-zA-Z0-9._+\-!^~]{1,128})(?>(?:(?:%21|%23|%27|%2B|%5E|%7E|'|#)(?>[a-zA-Z0-9._+\-!^~]{0,64})){0,6})(?:%23|#)?%40(?>[A-Za-z0-9\-]{1,63}\.){1,16}[A-Za-z]{2,24}\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Standalone Entra tenant domain names (commercial, US Gov, China) with bounded domain labels.
    private static readonly Regex TenantDomainPattern = new(
        @"(?<![a-zA-Z0-9.\-])(?>[A-Za-z0-9\-]{1,63}\.){1,16}(?:onmicrosoft\.(?:com|us)|partner\.onmschina\.cn)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // GUIDs in 8-4-4-4-12 format (case-insensitive)
    private static readonly Regex GuidPattern = new(
        @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        RegexOptions.Compiled,
        RegexTimeout);

    // Whitespace-delimited token splitter used to isolate single-token regex timeouts without dropping whole lines.
    private static readonly Regex TokenBoundaryPattern = new(
        @"\S+",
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
        @"\b(tenant(?:\s*id)?(?:\s*[:=('""]\s*['""]?|\s+))((?>[A-Za-z0-9\-]{1,63}\.){1,16}[A-Za-z]{2,24})(?![a-zA-Z0-9.\-])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private const string PathTerminalWord =
        @"[^/\\\s""'<>|:;?*,()\[\]{}]+(?:'[^/\\\s""'<>|:;?*,()\[\]{}]+)*";

    private const string PathTerminalStopwords =
        @"and|or|in|on|at|to|of|for|is|are|was|were|with|from|by|as|not|does|has|have|had|can|could|will|would|should|may|might|the|a|an";

    private const string PathTerminalSpacedProfile =
        $"(?<user>{PathTerminalWord}(?: +(?!(?i:{PathTerminalStopwords})\\b)(?:{PathTerminalWord}|\\([^/\\\\\\r\\n\"<>|:;?*()]+\\))){{1,2}})(?<!\\.)(?=$|\\r|\\n|[\"',;\\)\\]\\}}]|\\.(?:\\s|$))";

    private const string PathSingleWordProfile =
        $"(?<user>{PathTerminalWord})(?<!\\.)";

    // OS path usernames supporting spaces, apostrophes, and punctuation in profile names,
    // including terminal profile paths without a trailing separator.
    private static readonly Regex WindowsPathUsernamePattern = new(
        $@"([A-Za-z]:\\Users\\)(?!user:[0-9a-f]{{8}}\b|<username-\d+>)(?:(?<user>[^/\\\s""<>|:;?*]+(?: +[^/\\\s""<>|:;?*]+){{0,4}})(?=\\)|{PathTerminalSpacedProfile}|{PathSingleWordProfile})",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex UnixPathUsernamePattern = new(
        $@"(/(?:Users|home)/)(?!user:[0-9a-f]{{8}}\b|<username-\d+>)(?:(?<user>[^/\\\s""<>|:;?*]+(?: +[^/\\\s""<>|:;?*]+){{0,4}})(?=/)|{PathTerminalSpacedProfile}|{PathSingleWordProfile})",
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

    // Documentation and timeout placeholders like <name> or <redaction-timeout:email> must not be hashed
    private static readonly Regex AnglePlaceholderPattern = new(
        @"^<[a-zA-Z0-9_:-]+>$",
        RegexOptions.Compiled,
        RegexTimeout);

    // JSON secret fields in raw subprocess/HTTP diagnostic output
    private static readonly Regex JsonSecretFieldPattern = new(
        @"(""(?:clientSecret|secretText|access_token|refresh_token|id_token|password|agentBlueprintClientSecret)""\s*:\s*"")([^""\\]*(?:\\.[^""\\]*)*)("")",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Generic key/value secrets in form/query bodies, field assignments, and diagnostic text
    // (e.g. client_secret=...&grant_type=..., clientSecret: value, field agentBlueprintClientSecret = value).
    private static readonly Regex GenericSecretKeyValuePattern = new(
        @"(?<![-\w""'])(?<!\b(?:decrypt|create\s+client)\s+)\b((?:client_secret|agentBlueprintClientSecret|[A-Za-z0-9_]*(?:secret|password))\s*[:=]\s*)(?:""([^""\\]*(?:\\.[^""\\]*)*)""|'([^']*)'|([^\s&""',}]+))",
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

    // Teams manifest.json "name": { "short": "...", "full": "..." } object key (parsed with a JSON string-aware brace scanner).
    private static readonly Regex JsonManifestNameKeyPattern = new(
        @"""name""\s*:\s*\{",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex JsonManifestShortOrFullFieldPattern = new(
        @"(""(?:short|full)""\s*:\s*"")([^""\\]*(?:\\.[^""\\]*)*)("")",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex TimestampedLogPrefixPattern = new(
        @"^\[\d{4}-\d{2}-\d{2}\s",
        RegexOptions.Compiled,
        RegexTimeout);

    // Unquoted multiword --agent-name / -n / -vn values on Command / Running / Dry run banner lines
    private static readonly Regex BannerMultiwordAgentNamePattern = new(
        @"((?:Command\s*:\s*a365|Running\s+""a365|Dry run:\s*a365)[^\r\n]*?\s(?:--agent-name|-[vy]*n)(?:\s+|[=:]))(?!(?:""|'))([^\r\n""]+?)(?=\s+-|""|\r|\n|$)",
        RegexOptions.Compiled,
        RegexTimeout);

    // Secret-bearing CLI options in logged command invocations (space, '=', or ':' delimiter; never consume a subsequent secret flag as the value)
    private static readonly Regex CliSecretOptionPattern = new(
        @"((?:^|\s)--(?:access-token|api-key|auth-token|client-secret|idp-client-secret|password|refresh-token|token)(?:\s+(?!--(?:access-token|api-key|auth-token|client-secret|idp-client-secret|password|refresh-token|token)(?:$|\s|[=:]))|[=:]))(?:\""((?:\\\""|[^\""])*)\""|'([^']*)'|([^\s""']+(?:'[^\s""']+)*))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Tenant CLI options in logged command invocations (az, pwsh Connect-MgGraph, a365)
    private static readonly Regex CliTenantOptionPattern = new(
        @"((?:^|\s)(?:--tenant-id|--tenant|-TenantId)(?:\s+|[=:]))(?:\""([^\""]*)\""|'([^']*)'|([^\s""']+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Long agent name CLI option (case-insensitive; allows internal apostrophes when unquoted)
    private static readonly Regex CliAgentNameOptionPattern = new(
        @"((?:^|\s)--agent-name(?:\s+|[=:]))(?:\""((?:\\\""|[^\""])*)\""|'([^']*)'|([^\s""']+(?:'[^\s""']+)*))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Short / bundled agent name CLI option (-n, -vn, -yn, -vyn; case-sensitive lowercase to avoid PowerShell -Name/-NoProfile)
    private static readonly Regex CliShortAgentNameOptionPattern = new(
        @"((?:^|\s)-[vy]*n(?:\s+|[=:]))(?:\""((?:\\\""|[^\""])*)\""|'([^']*)'|([^\s""']+(?:'[^\s""']+)*))",
        RegexOptions.Compiled,
        RegexTimeout);

    // Bundled/attached short option form -n<value>, -vn<value>, -yn<value> (case-sensitive lowercase; handles quoted and unquoted apostrophes)
    private static readonly Regex CliAttachedShortAgentNamePattern = new(
        @"((?:^|\s)-[vy]*n)(?![=:\s])(?:\""((?:\\\""|[^\""])*)\""|'([^']*)'|([^\s""']+(?:'[^\s""']+)*))",
        RegexOptions.Compiled,
        RegexTimeout);

    // Pre-split recognizers for raw/historical logs where a quoted CLI option value embeds a literal newline.
    // Bounded to 256 chars per side and stopped before a new timestamped log line to prevent cross-entry swallowing.
    private static readonly Regex MultilineCliSecretOptionPattern = new(
        @"((?:^|\s)--(?:access-token|api-key|auth-token|client-secret|idp-client-secret|password|refresh-token|token)(?:\s+|[=:]))(?:\""((?:\\\""|[^\""\r\n]){0,256}\r?\n(?:(?!\[\d{4}-\d{2}-\d{2}\s)(?:\\\""|[^\""])){0,256})\""|'([^'\r\n]{0,256}\r?\n(?:(?!\[\d{4}-\d{2}-\d{2}\s)[^']){0,256})')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex MultilineCliAgentNameOptionPattern = new(
        @"((?:^|\s)(?:(?i:--agent-name)(?:\s+|[=:])|-[vy]*n(?:\s+|[=:]|(?![=:\s]))))(?:\""((?:\\\""|[^\""\r\n]){0,256}\r?\n(?:(?!\[\d{4}-\d{2}-\d{2}\s)(?:\\\""|[^\""])){0,256})\""|'([^'\r\n]{0,256}\r?\n(?:(?!\[\d{4}-\d{2}-\d{2}\s)[^']){0,256})')",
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

    // Quoted display-name phrases in duplicate-blueprint errors and summaries (allows internal apostrophes)
    private static readonly Regex DisplayNameQuotedPhrasePattern = new(
        @"(with display name ')([^\r\n]+?)('(?=\.|,\s*but\b|\r|\n|$))",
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
        @"(Blueprint ')([^\r\n]+?)(' not found in Entra)",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex BlueprintCreatedPattern = new(
        @"(Blueprint created:\s*)([^\r\n]+?)(?=\s*\(Object ID:|\r|\n|$)",
        RegexOptions.Compiled,
        RegexTimeout);

    // Historical setup summary rows from SetupHelpers.DisplaySetupSummary (numbered and registration-only).
    private static readonly Regex SetupSummaryRowPattern = new(
        @"((?:\d+\.\s+)?(?:Blueprint|Agent identity|Agent Registration)\s+(?:created|reused|registered)(?:\s+\(service principal failed[^)]*\))?\s+')([^\r\n]+?)('(?=\s*\(ID:|\s*$|\r|\n))",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex FoundBlueprintOrSpPattern = new(
        @"((?:Found blueprint|Found service principal|Looking up blueprint by displayName|No blueprints found with displayName|Failed to look up blueprint by displayName):\s*)([^\r\n]+?)(?=\s*\(ObjectId:|\r|\n|$)",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CleanupNamedLabelLinePattern = new(
        @"((?:^|\n)(?:\[[^\]]+\]\s*\[[^\]]+\]\s*|\[[^\]]+\]\s*)?[ \t]*(?:-\s+)?(?:(?:Blueprint|Identity)?DisplayName|Display Name|Credential Name|Name|Azure Messaging Endpoint|Deleting federated credential|Federated credential deleted|Failed to delete federated credential):\s*)([^\r\n]+)",
        RegexOptions.Compiled,
        RegexTimeout);

    // Historical blueprint lookup, federated credential, dry-run plan, create-instance, and publish log formats.
    private static readonly Regex SearchingBlueprintByDisplayNamePattern = new(
        @"(Searching for existing blueprint by display name:\s*)([^\r\n]+?)(\.\.\.)",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex FederatedCredentialExistsPattern = new(
        @"(Federated Identity Credential already exists \(name:\s*)([^\r\n]+)(\))(?=\s*$|\r|\n)",
        RegexOptions.Compiled,
        RegexTimeout);

    // Historical FederatedCredentialService log messages (preserving 'for blueprint:' and '(Subject: ...)' suffixes).
    private static readonly Regex FederatedCredentialServicePattern = new(
        @"((?:Creating federated credential|Successfully created federated credential|Federated credential already exists|Found existing federated credential):\s*)([^\r\n]+?)(?=\s+for blueprint:|\s*\(Subject:|\r|\n|$)",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex SetupDryRunRowPattern = new(
        @"((?:\d+\.\s+)?(?:Blueprint|Agent identity|Agent Registration)\s+(?:create(?:\s+\([^)\r\n]+\))?|register|reuse):\s+)([^\r\n]+?)(?=\s*\(ID:|\s*$|\r|\n)",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex UserAlreadyExistsPattern = new(
        @"(User already exists:\s*)([^\r\n]+)(\s+\([^)\r\n]+\)\s*$)",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex UpdatedManifestNamePattern = new(
        @"(Updated manifest name to:\s*)([^\r\n]+)",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex PublishManifestShortNamePattern = new(
        @"(name\.short\s+-[^\r\n]*?\bcurrently:\s*"")([^""\r\n]+)("")",
        RegexOptions.Compiled,
        RegexTimeout);

    // File extensions excluded from TenantContextDomainPattern (e.g. "tenant config.json")
    private static readonly HashSet<string> NonTenantFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".log", ".txt", ".cs", ".md", ".xml", ".yaml", ".yml", ".ps1", ".sh", ".exe", ".dll"
    };

    // Public hosts excluded from TenantContextDomainPattern (exact equality or dot-delimited subdomain only)
    private static readonly string[] PublicNonTenantHosts =
    [
        "microsoft.com",
        "azure.com",
        "github.com",
        "windows.net",
        "microsoft.us"
    ];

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
    public static string SanitizeRuntimeLogLine(string input) =>
        SanitizeRuntimeLogLineCore(input, stepHook: null);

    // Test seam for deterministic per-step timeout isolation tests.
    internal static string SanitizeRuntimeLogLineCore(string input, Action<string, string>? stepHook)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        var preserveGuids = CollectPreservedDiagnosticGuids(input);
        var manifestNameBraceDepth = 0;
        if (!input.Contains('\n', StringComparison.Ordinal))
            return SanitizeSingleRuntimeLine(input, preserveGuids, ref manifestNameBraceDepth, stepHook);

        var preprocessed = SanitizeMultilineCliOptions(input, _ => "<redacted>", RedactAgentName);
        var sb = new StringBuilder(preprocessed.Length);
        foreach (var (line, lineEnding) in SplitLinesPreservingEndings(preprocessed))
        {
            sb.Append(SanitizeSingleRuntimeLine(line, preserveGuids, ref manifestNameBraceDepth, stepHook));
            sb.Append(lineEnding);
        }
        return sb.ToString();
    }

    private static string SanitizeSingleRuntimeLine(
        string input,
        HashSet<string> preserveGuids,
        ref int manifestNameBraceDepth,
        Action<string, string>? stepHook)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        int timedOutTokens = 0;
        int timedOutLines = 0;
        var output = input;

        // 1. Tokens and secrets first so embedded punctuation cannot interact with later patterns.
        output = RunTokenStep(output, "jwt", s => JwtPattern.Replace(s, "<JWT-TOKEN>"), ref timedOutTokens, stepHook);
        if (!TryRunLineStep(ref output, "bearer", s => BearerTokenPattern.Replace(s, "Bearer <REDACTED>"), ref timedOutLines, stepHook))
            return output;
        if (!TryRunLineStep(ref output, "json-secret", s => JsonSecretFieldPattern.Replace(s, m =>
                string.IsNullOrWhiteSpace(m.Groups[2].Value) ? m.Value : $"{m.Groups[1].Value}<REDACTED>{m.Groups[3].Value}"), ref timedOutLines, stepHook))
            return output;
        if (!TryRunLineStep(ref output, "generic-secret", s => ReplaceGenericSecrets(s), ref timedOutLines, stepHook))
            return output;

        // 2. CLI option values in logged command lines (banners, space, '=', ':', and bundled/attached -n/-vn).
        if (!TryRunLineStep(ref output, "cli-options", s =>
            {
                var r = BannerMultiwordAgentNamePattern.Replace(s, m => $"{m.Groups[1].Value}{RedactAgentName(m.Groups[2].Value)}");
                r = CliSecretOptionPattern.Replace(r, m => ReplaceCliOptionValue(m, _ => "<redacted>"));
                r = CliTenantOptionPattern.Replace(r, m => ReplaceCliOptionValue(m, RedactTenantId));
                r = CliAgentNameOptionPattern.Replace(r, m => ReplaceCliOptionValue(m, RedactAgentName));
                r = CliShortAgentNameOptionPattern.Replace(r, m => ReplaceCliOptionValue(m, RedactAgentName));
                r = CliAttachedShortAgentNamePattern.Replace(r, m => ReplaceCliOptionValue(m, RedactAgentName));
                return CliObjectIdOptionPattern.Replace(r, m => ReplaceCliOptionValue(m, RedactObjectId));
            }, ref timedOutLines, stepHook))
            return output;

        // 3. Structured JSON identifier fields (e.g. az account show trace, Graph bodies, Teams manifest.json).
        var localManifestDepth = manifestNameBraceDepth;
        if (!TryRunLineStep(ref output, "json-fields", s =>
            {
                var r = JsonTenantFieldPattern.Replace(s, m =>
                    string.IsNullOrWhiteSpace(m.Groups[2].Value)
                        ? m.Value
                        : $"{m.Groups[1].Value}{RedactTenantId(DecodeJsonStringValue(m.Groups[2].Value))}{m.Groups[3].Value}");
                r = JsonUserFieldPattern.Replace(r, m =>
                    string.IsNullOrWhiteSpace(m.Groups[2].Value)
                        ? m.Value
                        : $"{m.Groups[1].Value}{RedactUserIdentifier(DecodeJsonStringValue(m.Groups[2].Value))}{m.Groups[3].Value}");
                r = JsonAgentFieldPattern.Replace(r, m =>
                    string.IsNullOrWhiteSpace(m.Groups[2].Value)
                        ? m.Value
                        : $"{m.Groups[1].Value}{RedactAgentName(DecodeJsonStringValue(m.Groups[2].Value))}{m.Groups[3].Value}");
                return ReplaceManifestNameFields(r, ref localManifestDepth, RedactAgentName);
            }, ref timedOutLines, stepHook))
        {
            manifestNameBraceDepth = 0;
            return output;
        }
        manifestNameBraceDepth = localManifestDepth;

        // 4. OData displayName filter clauses, quoted display-name phrases, and setup/publish lines.
        if (!TryRunLineStep(ref output, "display-name", s =>
            {
                var r = ReplaceODataDisplayNames(s, RedactAgentName);
                r = DisplayNameQuotedPhrasePattern.Replace(r, m => $"{m.Groups[1].Value}{RedactAgentName(m.Groups[2].Value)}{m.Groups[3].Value}");
                r = CleanupBlueprintNotFoundPattern.Replace(r, m => $"{m.Groups[1].Value}{RedactAgentName(m.Groups[2].Value)}{m.Groups[3].Value}");
                r = BlueprintCreatedPattern.Replace(r, m => $"{m.Groups[1].Value}{RedactAgentName(m.Groups[2].Value)}");
                r = SearchingBlueprintByDisplayNamePattern.Replace(r, m => $"{m.Groups[1].Value}{RedactAgentName(m.Groups[2].Value)}{m.Groups[3].Value}");
                r = FederatedCredentialExistsPattern.Replace(r, m => $"{m.Groups[1].Value}{RedactAgentName(m.Groups[2].Value)}{m.Groups[3].Value}");
                r = FederatedCredentialServicePattern.Replace(r, m => $"{m.Groups[1].Value}{RedactAgentName(m.Groups[2].Value)}");
                r = SetupSummaryRowPattern.Replace(r, m => $"{m.Groups[1].Value}{RedactAgentName(m.Groups[2].Value)}{m.Groups[3].Value}");
                r = SetupDryRunRowPattern.Replace(r, m => $"{m.Groups[1].Value}{RedactAgentName(m.Groups[2].Value)}");
                r = UserAlreadyExistsPattern.Replace(r, m => $"{m.Groups[1].Value}{RedactAgentName(m.Groups[2].Value)}{m.Groups[3].Value}");
                r = UpdatedManifestNamePattern.Replace(r, m => $"{m.Groups[1].Value}{RedactAgentName(m.Groups[2].Value)}");
                return PublishManifestShortNamePattern.Replace(r, m => $"{m.Groups[1].Value}{RedactAgentName(m.Groups[2].Value)}{m.Groups[3].Value}");
            }, ref timedOutLines, stepHook))
            return output;

        // 5. Emails / UPNs (raw, B2B #EXT#, apostrophes, and URL-encoded %40) before tenant domains.
        output = RunTokenStep(output, "email", s => EmailPattern.Replace(s, m => RedactUserIdentifier(m.Value)), ref timedOutTokens, stepHook);
        output = RunTokenStep(output, "url-email", s => UrlEncodedEmailPattern.Replace(s, m => RedactUserIdentifier(SafeUnescapeDataString(m.Value))), ref timedOutTokens, stepHook);

        // 6. Supported Entra authority URL tenant segments (GUIDs and custom verified domains).
        if (!TryRunLineStep(ref output, "authority-tenant", s => AuthorityTenantSegmentPattern.Replace(s, m =>
            {
                var segment = m.Groups[2].Value;
                if (IsPreservedAuthoritySegment(segment, preserveGuids))
                    return m.Value;
                return m.Groups[1].Value + RedactTenantId(segment);
            }), ref timedOutLines, stepHook))
            return output;

        // 7. Standalone *.onmicrosoft.* tenant domains and tenant-labeled GUIDs/custom domains.
        output = RunTokenStep(output, "tenant-domain", s => TenantDomainPattern.Replace(s, m => RedactTenantId(m.Value)), ref timedOutTokens, stepHook);
        if (!TryRunLineStep(ref output, "tenant-context", s =>
            {
                var r = TenantContextGuidPattern.Replace(s, m =>
                    preserveGuids.Contains(m.Groups[2].Value)
                        ? m.Value
                        : m.Groups[1].Value + RedactTenantId(m.Groups[2].Value));
                return TenantContextDomainPattern.Replace(r, m =>
                    ShouldRedactTenantContextDomain(m.Groups[2].Value)
                        ? m.Groups[1].Value + RedactTenantId(m.Groups[2].Value)
                        : m.Value);
            }, ref timedOutLines, stepHook))
            return output;

        // 8. Remaining GUIDs (preserve diagnostic IDs and well-known public app IDs).
        output = RunTokenStep(output, "guid", s => GuidPattern.Replace(s, m =>
            preserveGuids.Contains(m.Value) ? m.Value : HashIdentifier("obj", m.Value)), ref timedOutTokens, stepHook);

        // 9. OS path usernames (including spaced and terminal profile directory names).
        if (!TryRunLineStep(ref output, "path-username", s => ReplacePathUsernames(s, username => HashIdentifier("user", username)), ref timedOutLines, stepHook))
            return output;

        return output;
    }

    private static HashSet<string> CollectPreservedDiagnosticGuids(string text)
    {
        var preserveGuids = new HashSet<string>(WellKnownPublicAppIds, StringComparer.OrdinalIgnoreCase);
        foreach (var (line, _) in SplitLinesPreservingEndings(text))
        {
            try
            {
                foreach (Match m in DiagnosticIdPattern.Matches(line))
                    preserveGuids.Add(m.Groups[1].Value);
            }
            catch (RegexMatchTimeoutException)
            {
                // Ignore timeout during diagnostic scan; the redaction pass isolates this line.
            }
        }
        return preserveGuids;
    }

    private static string RunTokenStep(
        string input,
        string stepName,
        Func<string, string> step,
        ref int timedOutTokens,
        Action<string, string>? stepHook)
    {
        try
        {
            stepHook?.Invoke(stepName, input);
            return step(input);
        }
        catch (RegexMatchTimeoutException)
        {
            // Isolate per whitespace-delimited token so only the pathological token is replaced
            // with a fail-closed pattern-specific placeholder while surrounding tokens still redact.
            var localTimedOut = timedOutTokens;
            var placeholder = $"<redaction-timeout:{stepName}>";
            var isolated = TokenBoundaryPattern.Replace(input, tokenMatch =>
            {
                try
                {
                    stepHook?.Invoke(stepName, tokenMatch.Value);
                    return step(tokenMatch.Value);
                }
                catch (RegexMatchTimeoutException)
                {
                    localTimedOut++;
                    return placeholder;
                }
            });
            timedOutTokens = localTimedOut;
            return isolated;
        }
    }

    private static bool TryRunLineStep(
        ref string output,
        string stepName,
        Func<string, string> step,
        ref int timedOutLines,
        Action<string, string>? stepHook)
    {
        try
        {
            stepHook?.Invoke(stepName, output);
            output = step(output);
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            timedOutLines++;
            output = $"<redaction-timeout:{stepName}>";
            return false;
        }
    }

    private static string ReplaceGenericSecrets(string input, Action? onReplaced = null) =>
        GenericSecretKeyValuePattern.Replace(input, m =>
        {
            var prefix = m.Groups[1].Value;
            var raw = m.Groups[2].Success
                ? m.Groups[2].Value
                : m.Groups[3].Success
                    ? m.Groups[3].Value
                    : m.Groups[4].Value;

            if (string.IsNullOrWhiteSpace(raw)
                || raw.Equals("<REDACTED>", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("<JWT-TOKEN>", StringComparison.OrdinalIgnoreCase)
                || AnglePlaceholderPattern.IsMatch(raw)
                || raw.StartsWith("[displayed", StringComparison.OrdinalIgnoreCase)
                || (prefix.Contains(':', StringComparison.Ordinal)
                    && (raw.Equals("null", StringComparison.OrdinalIgnoreCase)
                        || raw.Equals("true", StringComparison.OrdinalIgnoreCase)
                        || raw.Equals("false", StringComparison.OrdinalIgnoreCase))))
            {
                return m.Value;
            }

            onReplaced?.Invoke();
            if (m.Groups[2].Success)
                return $"{prefix}\"<REDACTED>\"";
            if (m.Groups[3].Success)
                return $"{prefix}'<REDACTED>'";
            return $"{prefix}<REDACTED>";
        });

    private static string ReplaceCliOptionValue(Match m, Func<string, string> transform)
    {
        var prefix = m.Groups[1].Value;
        if (m.Groups[2].Success)
            return $"{prefix}\"{transform(m.Groups[2].Value.Replace("\\\"", "\"", StringComparison.Ordinal))}\"";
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
            var username = m.Groups["user"].Value;
            if (PseudonymPattern.IsMatch(username) || AnglePlaceholderPattern.IsMatch(username))
                return m.Value;
            return prefix + transform(username);
        });

        output = UnixPathUsernamePattern.Replace(output, m =>
        {
            var prefix = m.Groups[1].Value;
            var username = m.Groups["user"].Value;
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

    private static bool IsPublicNonTenantHost(string domain)
    {
        foreach (var host in PublicNonTenantHosts)
        {
            if (domain.Equals(host, StringComparison.OrdinalIgnoreCase)
                || (domain.Length > host.Length
                    && domain.EndsWith(host, StringComparison.OrdinalIgnoreCase)
                    && domain[domain.Length - host.Length - 1] == '.'))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ShouldRedactTenantContextDomain(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)
            || PseudonymPattern.IsMatch(candidate)
            || AnglePlaceholderPattern.IsMatch(candidate)
            || WellKnownTenantAliases.Contains(candidate))
        {
            return false;
        }

        foreach (var ext in NonTenantFileExtensions)
        {
            if (candidate.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return !IsPublicNonTenantHost(candidate);
    }

    // Decodes JSON string escape sequences (e.g. \u0027 -> ') so JSON-escaped values produce the same
    // deterministic pseudonym and export alias as plain-text occurrences.
    private static string DecodeJsonStringValue(string raw)
    {
        if (!raw.Contains('\\', StringComparison.Ordinal))
            return raw;

        try
        {
            return JsonSerializer.Deserialize<string>($"\"{raw}\"") ?? raw;
        }
        catch (JsonException)
        {
            // Fail closed: fall back to the raw captured text so malformed escapes are still redacted.
            return raw;
        }
    }

    private static string SanitizeMultilineCliOptions(
        string input,
        Func<string, string> secretTransform,
        Func<string, string> agentTransform)
    {
        if (!input.Contains('\n', StringComparison.Ordinal))
            return input;

        try
        {
            var output = MultilineCliSecretOptionPattern.Replace(input, m => ReplaceCliOptionValue(m, secretTransform));
            return MultilineCliAgentNameOptionPattern.Replace(output, m => ReplaceCliOptionValue(m, agentTransform));
        }
        catch (RegexMatchTimeoutException)
        {
            return input;
        }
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
        RedactCore(logContent, sourceFilePath, lineHook: null, stepHook: null);

    // Test seam for deterministic line-by-line and per-step timeout isolation tests.
    internal LogRedactionResult RedactCore(
        string logContent,
        string sourceFilePath,
        Action<string>? lineHook,
        Action<string, string>? stepHook = null)
    {
        ArgumentNullException.ThrowIfNull(logContent);

        // Consistent alias maps: same value always maps to the same placeholder
        var emailMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var guidMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var agentMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var usernameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int tokenCount = 0;
        int timedOutLines = 0;
        int timedOutTokens = 0;

        // Build the preserve-GUID set line-by-line so one pathological line cannot lose diagnostic IDs on other lines.
        var preserveGuids = CollectPreservedDiagnosticGuids(logContent);

        // Scrub any raw/historical quoted CLI option values spanning literal newlines before line-by-line processing.
        int preSplitTokenCount = tokenCount;
        var preprocessedContent = SanitizeMultilineCliOptions(
            logContent,
            val =>
            {
                if (AnglePlaceholderPattern.IsMatch(val))
                    return val;
                preSplitTokenCount++;
                return "<redacted>";
            },
            val => GetOrAddAgentAlias(val, agentMap, guidMap, preserveGuids));
        tokenCount = preSplitTokenCount;

        // Process body line-by-line so a single RegexMatchTimeoutException replaces only that line or token
        // instead of discarding the entire exported diagnostic log.
        var manifestNameBraceDepth = 0;
        var bodyBuilder = new StringBuilder(preprocessedContent.Length);
        foreach (var (line, lineEnding) in SplitLinesPreservingEndings(preprocessedContent))
        {
            var redactedLine = RedactSingleUnit(
                line, emailMap, guidMap, agentMap, usernameMap, preserveGuids,
                ref tokenCount, ref timedOutLines, ref timedOutTokens, ref manifestNameBraceDepth, lineHook, stepHook);
            bodyBuilder.Append(redactedLine);
            bodyBuilder.Append(lineEnding);
        }

        // The header line runs through the same redaction pipeline so usernames/emails/GUIDs in the source path don't leak.
        var headerManifestDepth = 0;
        var redactedSourcePath = RedactSingleUnit(
            sourceFilePath, emailMap, guidMap, agentMap, usernameMap, preserveGuids,
            ref tokenCount, ref timedOutLines, ref timedOutTokens, ref headerManifestDepth, lineHook: null, stepHook: null);

        var totalIdsRedacted = guidMap.Count + agentMap.Count;
        var header = BuildHeader(redactedSourcePath, emailMap.Count, totalIdsRedacted, tokenCount, usernameMap.Count, timedOutLines, timedOutTokens);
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

    private static string ReplaceManifestNameFields(
        string input,
        ref int manifestNameBraceDepth,
        Func<string, string> transform)
    {
        // Reset multiline state if a new timestamped log entry starts after a truncated manifest dump.
        if (manifestNameBraceDepth > 0 && TimestampedLogPrefixPattern.IsMatch(input))
            manifestNameBraceDepth = 0;

        if (manifestNameBraceDepth == 0 && !input.Contains("\"name\"", StringComparison.OrdinalIgnoreCase))
            return input;

        var result = new StringBuilder(input.Length);
        var pos = 0;

        // Continue an open multiline "name": { ... } object using JSON string-aware brace tracking.
        if (manifestNameBraceDepth > 0)
        {
            var closeBrace = FindJsonObjectCloseBrace(input, 0, ref manifestNameBraceDepth);
            if (closeBrace < 0)
                return ReplaceShortOrFullFields(input, transform);

            result.Append(ReplaceShortOrFullFields(input[..closeBrace], transform));
            result.Append('}');
            pos = closeBrace + 1;
        }

        while (pos < input.Length)
        {
            var match = JsonManifestNameKeyPattern.Match(input, pos);
            if (!match.Success)
            {
                result.Append(input, pos, input.Length - pos);
                break;
            }

            var bodyStart = match.Index + match.Length;
            result.Append(input, pos, bodyStart - pos);

            var depth = 1;
            var closeBrace = FindJsonObjectCloseBrace(input, bodyStart, ref depth);
            if (closeBrace < 0)
            {
                result.Append(ReplaceShortOrFullFields(input[bodyStart..], transform));
                manifestNameBraceDepth = depth;
                break;
            }

            result.Append(ReplaceShortOrFullFields(input[bodyStart..closeBrace], transform));
            result.Append('}');
            pos = closeBrace + 1;
        }

        return result.ToString();
    }

    // Scans a JSON fragment outside quoted strings so literal '{' / '}' inside names like "Payroll {West}" do not end the object early.
    private static int FindJsonObjectCloseBrace(string text, int startIndex, ref int braceDepth)
    {
        var inString = false;
        var escaped = false;

        for (var i = startIndex; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped)
                    escaped = false;
                else if (ch == '\\')
                    escaped = true;
                else if (ch == '"')
                    inString = false;
                continue;
            }

            if (ch == '"')
            {
                inString = true;
            }
            else if (ch == '{')
            {
                braceDepth++;
            }
            else if (ch == '}')
            {
                braceDepth--;
                if (braceDepth == 0)
                    return i;
            }
        }

        return -1;
    }

    private static string ReplaceShortOrFullFields(string input, Func<string, string> transform) =>
        JsonManifestShortOrFullFieldPattern.Replace(input, m =>
            string.IsNullOrWhiteSpace(m.Groups[2].Value)
                ? m.Value
                : $"{m.Groups[1].Value}{transform(DecodeJsonStringValue(m.Groups[2].Value))}{m.Groups[3].Value}");

    private static string RedactSingleUnit(
        string input,
        Dictionary<string, string> emailMap,
        Dictionary<string, string> guidMap,
        Dictionary<string, string> agentMap,
        Dictionary<string, string> usernameMap,
        HashSet<string> preserveGuids,
        ref int tokenCount,
        ref int timedOutLines,
        ref int timedOutTokens,
        ref int manifestNameBraceDepth,
        Action<string>? lineHook,
        Action<string, string>? stepHook)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        // C# lambdas cannot capture ref parameters, so mirror the count locally and write back afterwards.
        int localTokenCount = tokenCount;
        try
        {
            lineHook?.Invoke(input);

            var output = input;

            // 1. JWT tokens, Bearer tokens, JSON secrets, and generic key/value secrets first.
            output = RunTokenStep(output, "jwt", s => JwtPattern.Replace(s, _ =>
            {
                localTokenCount++;
                return "<JWT-TOKEN>";
            }), ref timedOutTokens, stepHook);
            if (!TryRunLineStep(ref output, "bearer", s => BearerTokenPattern.Replace(s, _ =>
                {
                    localTokenCount++;
                    return "Bearer <REDACTED>";
                }), ref timedOutLines, stepHook))
                return output;
            if (!TryRunLineStep(ref output, "json-secret", s => JsonSecretFieldPattern.Replace(s, m =>
                {
                    if (string.IsNullOrWhiteSpace(m.Groups[2].Value))
                        return m.Value;
                    localTokenCount++;
                    return $"{m.Groups[1].Value}<REDACTED>{m.Groups[3].Value}";
                }), ref timedOutLines, stepHook))
                return output;
            if (!TryRunLineStep(ref output, "generic-secret", s => ReplaceGenericSecrets(s, () => localTokenCount++), ref timedOutLines, stepHook))
                return output;

            // 2. CLI command banners (handles historical pre-upgrade multiword values as well as runtime logs).
            if (!TryRunLineStep(ref output, "cli-options", s =>
                {
                    var r = BannerMultiwordAgentNamePattern.Replace(s, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}");
                    r = CliSecretOptionPattern.Replace(r, m => ReplaceCliOptionValue(m, val =>
                    {
                        if (AnglePlaceholderPattern.IsMatch(val))
                            return val;
                        localTokenCount++;
                        return "<redacted>";
                    }));
                    r = CliTenantOptionPattern.Replace(r, m => ReplaceCliOptionValue(m, val =>
                        GetOrAddTenantAlias(val, guidMap, preserveGuids)));
                    r = CliAgentNameOptionPattern.Replace(r, m => ReplaceCliOptionValue(m, val =>
                        GetOrAddAgentAlias(val, agentMap, guidMap, preserveGuids)));
                    r = CliShortAgentNameOptionPattern.Replace(r, m => ReplaceCliOptionValue(m, val =>
                        GetOrAddAgentAlias(val, agentMap, guidMap, preserveGuids)));
                    r = CliAttachedShortAgentNamePattern.Replace(r, m => ReplaceCliOptionValue(m, val =>
                        GetOrAddAgentAlias(val, agentMap, guidMap, preserveGuids)));
                    return CliObjectIdOptionPattern.Replace(r, m => ReplaceCliOptionValue(m, val =>
                        GetOrAddGuidAlias(val, guidMap, preserveGuids)));
                }, ref timedOutLines, stepHook))
                return output;

            // 3. Structured JSON identifier fields (e.g. az account show / Graph bodies / Teams manifest.json).
            var localManifestDepth = manifestNameBraceDepth;
            if (!TryRunLineStep(ref output, "json-fields", s =>
                {
                    var r = JsonTenantFieldPattern.Replace(s, m =>
                        string.IsNullOrWhiteSpace(m.Groups[2].Value)
                            ? m.Value
                            : $"{m.Groups[1].Value}{GetOrAddTenantAlias(DecodeJsonStringValue(m.Groups[2].Value), guidMap, preserveGuids)}{m.Groups[3].Value}");
                    r = JsonUserFieldPattern.Replace(r, m =>
                        string.IsNullOrWhiteSpace(m.Groups[2].Value)
                            ? m.Value
                            : $"{m.Groups[1].Value}{GetOrAddEmailAlias(DecodeJsonStringValue(m.Groups[2].Value), emailMap)}{m.Groups[3].Value}");
                    r = JsonAgentFieldPattern.Replace(r, m =>
                        string.IsNullOrWhiteSpace(m.Groups[2].Value)
                            ? m.Value
                            : $"{m.Groups[1].Value}{GetOrAddAgentAlias(DecodeJsonStringValue(m.Groups[2].Value), agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
                    return ReplaceManifestNameFields(r, ref localManifestDepth, val => GetOrAddAgentAlias(val, agentMap, guidMap, preserveGuids));
                }, ref timedOutLines, stepHook))
            {
                manifestNameBraceDepth = 0;
                return output;
            }
            manifestNameBraceDepth = localManifestDepth;

            // 4. OData displayName clauses, duplicate-blueprint errors, and historical cleanup/bootstrap/setup/publish lines.
            if (!TryRunLineStep(ref output, "display-name", s =>
                {
                    var r = ReplaceODataDisplayNames(s, val => GetOrAddAgentAlias(val, agentMap, guidMap, preserveGuids));
                    r = DisplayNameQuotedPhrasePattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
                    r = CleanupPreviewBlueprintNamePattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
                    r = CleanupInstanceLinePattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
                    r = CleanupForInstancePattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
                    r = CleanupLinkedIdentitySpPattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
                    r = CleanupBlueprintNotFoundPattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
                    r = BlueprintCreatedPattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}");
                    r = SearchingBlueprintByDisplayNamePattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
                    r = FederatedCredentialExistsPattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
                    r = FederatedCredentialServicePattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}");
                    r = SetupSummaryRowPattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
                    r = SetupDryRunRowPattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}");
                    r = UserAlreadyExistsPattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
                    r = UpdatedManifestNamePattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}");
                    r = PublishManifestShortNamePattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}{m.Groups[3].Value}");
                    r = FoundBlueprintOrSpPattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}");
                    return CleanupNamedLabelLinePattern.Replace(r, m =>
                        $"{m.Groups[1].Value}{GetOrAddAgentAlias(m.Groups[2].Value, agentMap, guidMap, preserveGuids)}");
                }, ref timedOutLines, stepHook))
                return output;

            // 5. Emails / UPNs (raw, B2B #EXT#, apostrophes, and URL-encoded %40).
            output = RunTokenStep(output, "email", s => EmailPattern.Replace(s, m => GetOrAddEmailAlias(m.Value, emailMap)), ref timedOutTokens, stepHook);
            output = RunTokenStep(output, "url-email", s => UrlEncodedEmailPattern.Replace(s, m => GetOrAddEmailAlias(SafeUnescapeDataString(m.Value), emailMap)), ref timedOutTokens, stepHook);

            // 6. Supported Entra authority URL tenant segments (GUIDs and custom verified domains).
            if (!TryRunLineStep(ref output, "authority-tenant", s => AuthorityTenantSegmentPattern.Replace(s, m =>
                {
                    var segment = m.Groups[2].Value;
                    if (IsPreservedAuthoritySegment(segment, preserveGuids))
                        return m.Value;
                    return m.Groups[1].Value + GetOrAddTenantAlias(segment, guidMap, preserveGuids);
                }), ref timedOutLines, stepHook))
                return output;

            // 7. Standalone *.onmicrosoft.* tenant domains and tenant-labeled custom domains.
            output = RunTokenStep(output, "tenant-domain", s => TenantDomainPattern.Replace(s, m => GetOrAddTenantAlias(m.Value, guidMap, preserveGuids)), ref timedOutTokens, stepHook);
            if (!TryRunLineStep(ref output, "tenant-context", s => TenantContextDomainPattern.Replace(s, m =>
                ShouldRedactTenantContextDomain(m.Groups[2].Value)
                    ? m.Groups[1].Value + GetOrAddTenantAlias(m.Groups[2].Value, guidMap, preserveGuids)
                    : m.Value), ref timedOutLines, stepHook))
                return output;

            // 8. GUIDs with consistent aliases (preserving diagnostic IDs and well-known public appIds).
            output = RunTokenStep(output, "guid", s => GuidPattern.Replace(s, m => GetOrAddGuidAlias(m.Value, guidMap, preserveGuids)), ref timedOutTokens, stepHook);

            // 9. OS path usernames (including spaced, apostrophe, and terminal profile names).
            if (!TryRunLineStep(ref output, "path-username", s => ReplacePathUsernames(s, rawUsername =>
                {
                    var key = rawUsername.ToLowerInvariant();
                    if (!usernameMap.TryGetValue(key, out var alias))
                    {
                        alias = $"<username-{usernameMap.Count + 1}>";
                        usernameMap[key] = alias;
                    }
                    return alias;
                }), ref timedOutLines, stepHook))
                return output;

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

    private static string BuildHeader(
        string sourceFilePath,
        int emails,
        int ids,
        int tokens,
        int usernames,
        int timedOutLines = 0,
        int timedOutTokens = 0)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Redacted by a365 logs export - {DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}");
        sb.AppendLine($"# {emails} email(s), {ids} id(s), {tokens} JWT token(s), {usernames} username(s) replaced");
        if (timedOutLines > 0)
            sb.AppendLine($"# WARNING: {timedOutLines} line(s) replaced with {RedactionTimeoutPlaceholder} due to redaction timeout");
        if (timedOutTokens > 0)
            sb.AppendLine($"# WARNING: {timedOutTokens} token(s) replaced with <redaction-timeout:*> due to redaction timeout");
        sb.AppendLine($"# Original: {sourceFilePath}");
        sb.AppendLine("#");
        return sb.ToString();
    }
}
