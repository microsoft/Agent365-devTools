// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text;
using System.Text.RegularExpressions;

namespace Microsoft.Agents.A365.DevTools.Cli.Helpers;

/// <summary>
/// Validates and canonicalizes identifiers and values passed to Graph requests and external command lines.
/// </summary>
public static partial class CommandArgumentGuard
{
    /// <summary>
    /// Maximum length of --agent-name so derived display names ("{name} Blueprint", "{name} Identity")
    /// remain within Entra ID's 120-character application displayName limit.
    /// </summary>
    public const int MaxAgentNameLength = 110;

    /// <summary>
    /// Maximum length of an Entra ID application displayName.
    /// </summary>
    public const int MaxDisplayNameLength = 256;

    // Opaque agent registration IDs can be bare GUIDs or tenant-prefixed values like "T_<guid>".
    [GeneratedRegex(@"^[A-Za-z0-9_.:-]{1,120}$")]
    private static partial Regex SafeRegistrationIdPattern();

    // Base64url/alphanumeric allowlist for Entra oauth2PermissionGrant IDs (not GUIDs).
    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,256}$")]
    private static partial Regex SafeOAuthGrantIdPattern();

    /// <summary>
    /// Attempts to parse <paramref name="value"/> as a GUID and returns its canonical lowercase "D" form.
    /// </summary>
    public static bool TryCanonicalizeGuid(string? value, out string canonicalGuid)
    {
        if (!string.IsNullOrWhiteSpace(value) && Guid.TryParse(value.Trim(), out var guid))
        {
            canonicalGuid = guid.ToString("D");
            return true;
        }

        canonicalGuid = string.Empty;
        return false;
    }

    /// <summary>
    /// Attempts to validate <paramref name="value"/> as a GUID and returns its URL-encoded canonical "D" form.
    /// </summary>
    public static bool TryNormalizeEncodedGuid(string? value, out string encodedCanonicalGuid)
    {
        if (TryCanonicalizeGuid(value, out var canonical))
        {
            encodedCanonicalGuid = Uri.EscapeDataString(canonical);
            return true;
        }

        encodedCanonicalGuid = string.Empty;
        return false;
    }

    /// <summary>
    /// Returns the value as a canonical GUID string, or throws if it is not a GUID.
    /// </summary>
    public static string RequireGuid(string? value, string fieldName)
    {
        if (!TryCanonicalizeGuid(value, out var canonical))
        {
            throw new ArgumentException($"{fieldName} must be a valid GUID.", fieldName);
        }

        return canonical;
    }

    /// <summary>
    /// Returns the value as a URL-encoded canonical GUID string, or throws if it is not a GUID.
    /// </summary>
    public static string RequireEncodedGuid(string? value, string fieldName)
        => Uri.EscapeDataString(RequireGuid(value, fieldName));

    /// <summary>
    /// Validates an opaque agent registration ID (for example a GUID or tenant-prefixed "T_&lt;guid&gt;")
    /// without altering its value, rejecting path/query/whitespace/control characters and traversal segments.
    /// </summary>
    public static bool TryValidateRegistrationId(string? value, out string canonicalRegistrationId)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            var trimmed = value.Trim();
            if (!ContainsUnsafeControlChar(value) &&
                SafeRegistrationIdPattern().IsMatch(trimmed) &&
                !trimmed.Contains("..", StringComparison.Ordinal))
            {
                canonicalRegistrationId = trimmed;
                return true;
            }
        }

        canonicalRegistrationId = string.Empty;
        return false;
    }

    /// <summary>
    /// Validates an opaque agent registration ID and returns its URL-encoded path segment
    /// without modifying the underlying ID value.
    /// </summary>
    public static bool TryNormalizeEncodedRegistrationId(string? value, out string encodedRegistrationId)
    {
        if (TryValidateRegistrationId(value, out var canonical))
        {
            encodedRegistrationId = Uri.EscapeDataString(canonical);
            return true;
        }

        encodedRegistrationId = string.Empty;
        return false;
    }

    /// <summary>
    /// Validates an Entra oauth2PermissionGrant ID (base64url) before inserting it into a Graph URL.
    /// </summary>
    public static bool TryNormalizeEncodedGrantId(string? value, out string encodedGrantId)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            var trimmed = value.Trim();
            if (SafeOAuthGrantIdPattern().IsMatch(trimmed) && !trimmed.Contains("..", StringComparison.Ordinal))
            {
                encodedGrantId = Uri.EscapeDataString(trimmed);
                return true;
            }
        }

        encodedGrantId = string.Empty;
        return false;
    }

    /// <summary>
    /// Validates and canonicalizes a user-supplied --agent-name value before Graph display-name queries.
    /// Accepts legitimate Entra display names (including punctuation and Unicode combining marks),
    /// normalizes to NFC, and rejects blank/whitespace, control characters, and excessive length.
    /// </summary>
    public static bool TryValidateAndCanonicalizeAgentName(
        string? value,
        out string canonicalName,
        out string error)
    {
        canonicalName = string.Empty;

        if (string.IsNullOrWhiteSpace(value))
        {
            error = "Agent name cannot be empty or whitespace.";
            return false;
        }

        if (ContainsUnsafeControlChar(value))
        {
            error = "Agent name must not contain control characters.";
            return false;
        }

        var normalized = value.Trim().Normalize(NormalizationForm.FormC);
        if (normalized.Length > MaxAgentNameLength)
        {
            error = $"Agent name must be at most {MaxAgentNameLength} characters.";
            return false;
        }

        canonicalName = normalized;
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Validates and canonicalizes an Entra application displayName before OData filter escaping and URL encoding.
    /// Normalizes to NFC and rejects null/whitespace, control characters, and excessive length.
    /// </summary>
    public static bool TryValidateAndCanonicalizeDisplayName(
        string? value,
        out string canonicalDisplayName,
        out string error)
    {
        canonicalDisplayName = string.Empty;

        if (string.IsNullOrWhiteSpace(value))
        {
            error = "Application display name cannot be empty or whitespace.";
            return false;
        }

        if (ContainsUnsafeControlChar(value))
        {
            error = "Application display name must not contain control characters.";
            return false;
        }

        var normalized = value.Trim().Normalize(NormalizationForm.FormC);
        if (normalized.Length > MaxDisplayNameLength)
        {
            error = $"Application display name must be at most {MaxDisplayNameLength} characters.";
            return false;
        }

        canonicalDisplayName = normalized;
        error = string.Empty;
        return true;
    }

    private static bool ContainsUnsafeControlChar(string value)
    {
        foreach (var ch in value)
        {
            // Reject C0/C1 control characters and Unicode bidi-override characters.
            if (char.IsControl(ch) ||
                ch is '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E'
                    or '\u2066' or '\u2067' or '\u2068' or '\u2069')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Builds a URL-encoded OData exact-match filter for displayName (e.g. displayName eq '...').
    /// </summary>
    public static string BuildEncodedDisplayNameODataFilter(string canonicalDisplayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalDisplayName);
        var escaped = canonicalDisplayName.Replace("'", "''", StringComparison.Ordinal);
        return Uri.EscapeDataString($"displayName eq '{escaped}'");
    }

    /// <summary>
    /// Throws if a command line passed to 'cmd.exe /c' could chain or redirect commands.
    /// Metacharacters are allowed only inside balanced double quotes; '%' is rejected everywhere
    /// because cmd.exe expands %VAR% (which can add or remove quotes) before it parses quotes.
    /// </summary>
    public static void EnsureSafeForCmd(string commandLine)
    {
        var inQuotes = false;
        foreach (var c in commandLine)
        {
            if (c is '\r' or '\n' or '\0')
            {
                throw new ArgumentException("Command line contains a line break or null character.", nameof(commandLine));
            }

            if (c == '%')
            {
                throw new ArgumentException("Command line contains '%', which cmd.exe expands even inside quotes.", nameof(commandLine));
            }

            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (!inQuotes && (c is '&' or '|' or '<' or '>' or '^'))
            {
                throw new ArgumentException($"Command line contains the shell metacharacter '{c}' outside quotes.", nameof(commandLine));
            }
        }

        if (inQuotes)
        {
            throw new ArgumentException("Command line contains unbalanced double quotes.", nameof(commandLine));
        }
    }
}
