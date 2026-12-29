// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;

namespace Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;

/// <summary>
/// Outcome of validating an Azure CLI bearer token's tenant, audience, expiration, and session claims.
/// Never contains the raw JWT string.
/// </summary>
internal sealed record AzCliTokenValidationResult(
    bool IsValid,
    string? ErrorMessage,
    string? TenantId = null,
    string? Audience = null,
    DateTimeOffset? ExpiresOnUtc = null,
    string? UserPrincipalName = null,
    string? ObjectId = null);

/// <summary>
/// Validates fallback Azure CLI JWT tokens against the expected tenant, resource/audience,
/// expiration timestamp, and active account identity before any privileged fallback call runs.
/// </summary>
internal static class AzCliTokenValidator
{
    private static readonly HashSet<string> MicrosoftGraphOrigins = new(StringComparer.OrdinalIgnoreCase)
    {
        "https://graph.microsoft.com",
        "https://graph.microsoft.us",
        "https://dod-graph.microsoft.us",
        "https://microsoftgraph.chinacloudapi.cn",
    };

    /// <summary>
    /// Decodes and validates a fallback Azure CLI JWT payload without ever echoing the raw token.
    /// </summary>
    internal static AzCliTokenValidationResult ValidateToken(
        string? jwt,
        string expectedTenantId,
        string expectedResource,
        DateTimeOffset? utcNow = null,
        string? expectedAccountUpn = null,
        string? expectedAccountOid = null)
    {
        if (!CommandArgumentGuard.TryCanonicalizeGuid(expectedTenantId, out var canonicalExpectedTenantId))
        {
            return new AzCliTokenValidationResult(false, "Expected tenant ID must be a valid GUID.");
        }

        if (string.IsNullOrWhiteSpace(expectedResource))
        {
            return new AzCliTokenValidationResult(false, "Expected target resource/audience must be specified.");
        }

        if (!JwtHelper.TryParsePayload(jwt, out var doc, out var parseFailure) || doc is null)
        {
            return new AzCliTokenValidationResult(false, parseFailure);
        }

        using (doc)
        {
            var root = doc.RootElement;

            // 1. Validate tenant binding (tid).
            if (!root.TryGetProperty("tid", out var tidEl) || tidEl.ValueKind != JsonValueKind.String)
            {
                return new AzCliTokenValidationResult(false, "Azure CLI access token does not contain a 'tid' claim.");
            }

            var rawTid = tidEl.GetString();
            if (!CommandArgumentGuard.TryCanonicalizeGuid(rawTid, out var actualTid))
            {
                return new AzCliTokenValidationResult(false, "Azure CLI access token contains a malformed 'tid' claim.");
            }

            if (!string.Equals(actualTid, canonicalExpectedTenantId, StringComparison.OrdinalIgnoreCase))
            {
                return new AzCliTokenValidationResult(
                    false,
                    $"Azure CLI access token tenant '{actualTid}' does not match expected tenant '{canonicalExpectedTenantId}'.",
                    TenantId: actualTid);
            }

            // 2. Validate audience binding (aud).
            if (!root.TryGetProperty("aud", out var audEl) ||
                audEl.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(audEl.GetString()))
            {
                return new AzCliTokenValidationResult(
                    false,
                    "Azure CLI access token does not contain a valid 'aud' claim.",
                    TenantId: actualTid);
            }

            var actualAud = audEl.GetString()!.Trim();
            if (!IsMatchingAudience(actualAud, expectedResource))
            {
                return new AzCliTokenValidationResult(
                    false,
                    $"Azure CLI access token audience '{actualAud}' does not match expected resource '{expectedResource.Trim().TrimEnd('/')}'.",
                    TenantId: actualTid,
                    Audience: actualAud);
            }

            // 3. Validate expiration (exp).
            if (!root.TryGetProperty("exp", out var expEl) ||
                expEl.ValueKind != JsonValueKind.Number ||
                !expEl.TryGetInt64(out var expEpoch))
            {
                return new AzCliTokenValidationResult(
                    false,
                    "Azure CLI access token does not contain a valid numeric 'exp' claim.",
                    TenantId: actualTid,
                    Audience: actualAud);
            }

            var expiresOnUtc = DateTimeOffset.FromUnixTimeSeconds(expEpoch);
            var now = utcNow ?? DateTimeOffset.UtcNow;
            if (expiresOnUtc <= now)
            {
                return new AzCliTokenValidationResult(
                    false,
                    $"Azure CLI access token expired at {expiresOnUtc:u}.",
                    TenantId: actualTid,
                    Audience: actualAud,
                    ExpiresOnUtc: expiresOnUtc);
            }

            // 4. Optional session identity cross-check (supports oid and B2B #EXT# / MSA live.com# guest admin forms).
            var tokenOid = TryGetStringClaim(root, "oid");
            var identityClaims = new List<string>(4);
            foreach (var claimName in new[] { "upn", "preferred_username", "unique_name", "email" })
            {
                var val = TryGetStringClaim(root, claimName);
                if (!string.IsNullOrWhiteSpace(val))
                    identityClaims.Add(val.Trim());
            }

            var tokenUpn = identityClaims.Count > 0 ? identityClaims[0] : null;
            if (!AreMatchingAccountIdentities(expectedAccountUpn, expectedAccountOid, tokenOid, identityClaims))
            {
                return new AzCliTokenValidationResult(
                    false,
                    "Azure CLI access token identity does not match the active Azure CLI account.",
                    TenantId: actualTid,
                    Audience: actualAud,
                    ExpiresOnUtc: expiresOnUtc,
                    UserPrincipalName: tokenUpn,
                    ObjectId: tokenOid);
            }

            return new AzCliTokenValidationResult(
                true,
                ErrorMessage: null,
                TenantId: actualTid,
                Audience: actualAud,
                ExpiresOnUtc: expiresOnUtc,
                UserPrincipalName: tokenUpn,
                ObjectId: tokenOid);
        }
    }

    internal static bool AreMatchingAccountIdentities(
        string? expectedUpn,
        string? expectedOid,
        string? tokenOid,
        IReadOnlyList<string> tokenIdentityClaims)
    {
        // Prefer stable object ID comparison when expected oid is a valid GUID.
        if (CommandArgumentGuard.TryCanonicalizeGuid(expectedOid, out var canonicalExpectedOid))
        {
            if (CommandArgumentGuard.TryCanonicalizeGuid(tokenOid, out var canonicalTokenOid))
            {
                return string.Equals(canonicalExpectedOid, canonicalTokenOid, StringComparison.OrdinalIgnoreCase);
            }

            if (string.IsNullOrWhiteSpace(expectedUpn) ||
                !expectedUpn.Contains('@', StringComparison.Ordinal))
            {
                return false;
            }
        }

        // Non-interactive accounts (such as service principals without '@') or omitted expectations skip UPN binding.
        if (string.IsNullOrWhiteSpace(expectedUpn) ||
            !expectedUpn.Contains('@', StringComparison.Ordinal))
        {
            return true;
        }

        // Fail closed when an interactive user account is expected but the token carries no comparable identity claims.
        if (tokenIdentityClaims.Count == 0)
        {
            return false;
        }

        var normalizedExpected = NormalizeAccountIdentity(expectedUpn);
        foreach (var candidate in tokenIdentityClaims)
        {
            if (string.Equals(candidate, expectedUpn.Trim(), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(NormalizeAccountIdentity(candidate), normalizedExpected, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static string NormalizeAccountIdentity(string value)
    {
        var normalized = value.Trim();

        // Strip IdP prefix on MSA/external tokens (e.g. "live.com#user@outlook.com").
        const string extMarker = "#EXT#";
        var extIndex = normalized.IndexOf(extMarker, StringComparison.OrdinalIgnoreCase);
        if (extIndex > 0)
        {
            // B2B guest UPN form: "local_domain.tld#EXT#@tenant.onmicrosoft.com" -> "local@domain.tld".
            var guestPrefix = normalized[..extIndex];
            var lastUnderscore = guestPrefix.LastIndexOf('_');
            if (lastUnderscore > 0 && lastUnderscore < guestPrefix.Length - 1)
            {
                return $"{guestPrefix[..lastUnderscore]}@{guestPrefix[(lastUnderscore + 1)..]}";
            }

            return guestPrefix;
        }

        var hashIndex = normalized.IndexOf('#', StringComparison.Ordinal);
        var atIndex = normalized.IndexOf('@', StringComparison.Ordinal);
        if (hashIndex > 0 && hashIndex < atIndex)
        {
            return normalized[(hashIndex + 1)..];
        }

        return normalized;
    }

    /// <summary>
    /// Checks whether a token's <c>aud</c> claim matches the expected target resource,
    /// handling trailing slashes, well-known Microsoft Graph GUID equivalence, and api://{guid} forms
    /// while rejecting cross-cloud Graph URI mismatches.
    /// </summary>
    internal static bool IsMatchingAudience(string actualAud, string expectedResource)
    {
        if (string.IsNullOrWhiteSpace(actualAud) || string.IsNullOrWhiteSpace(expectedResource))
            return false;

        var normalizedActual = actualAud.Trim().TrimEnd('/');
        var normalizedExpected = expectedResource.Trim().TrimEnd('/');

        if (string.Equals(normalizedActual, normalizedExpected, StringComparison.OrdinalIgnoreCase))
            return true;

        // Microsoft Graph tokens may carry aud as either an allowlisted Graph cloud URI or the well-known Graph appId GUID.
        var expectedIsGraphUri = MicrosoftGraphOrigins.Contains(normalizedExpected);

        var expectedIsGraphGuid = CommandArgumentGuard.TryCanonicalizeGuid(normalizedExpected, out var expectedGuid) &&
            string.Equals(expectedGuid, AuthenticationConstants.MicrosoftGraphResourceAppId, StringComparison.OrdinalIgnoreCase);

        if (expectedIsGraphUri &&
            CommandArgumentGuard.TryCanonicalizeGuid(normalizedActual, out var actualGuid) &&
            string.Equals(actualGuid, AuthenticationConstants.MicrosoftGraphResourceAppId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (expectedIsGraphGuid && MicrosoftGraphOrigins.Contains(normalizedActual))
        {
            return true;
        }

        // Handle api://{guid} <-> {guid} equivalence for app-ID-based resources.
        if (TryExtractResourceGuid(normalizedExpected, out var expectedResourceGuid) &&
            TryExtractResourceGuid(normalizedActual, out var actualResourceGuid))
        {
            return string.Equals(expectedResourceGuid, actualResourceGuid, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool TryExtractResourceGuid(string value, out string canonicalGuid)
    {
        const string apiPrefix = "api://";
        var candidate = value.StartsWith(apiPrefix, StringComparison.OrdinalIgnoreCase)
            ? value[apiPrefix.Length..]
            : value;
        return CommandArgumentGuard.TryCanonicalizeGuid(candidate, out canonicalGuid);
    }

    private static string? TryGetStringClaim(JsonElement root, string claimName)
        => root.TryGetProperty(claimName, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
}
