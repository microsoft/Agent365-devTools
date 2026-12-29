// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Microsoft.Agents.A365.DevTools.Cli.Commands.SetupSubcommands;

/// <summary>
/// Grants delegated admin consent on the agent blueprint service principal against the Graph
/// <c>oauth2PermissionGrants</c> endpoint using a validated Azure CLI token bound to the expected
/// tenant, audience, and ephemeral fallback session.
/// </summary>
internal static partial class AzRestConsentRunner
{
    [GeneratedRegex(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    private static partial Regex GuidPattern();

    // Delegated scope value names allow alphanumerics, dots, hyphens, underscores.
    [GeneratedRegex(@"^[A-Za-z0-9._-]+$")]
    private static partial Regex SafeScopePattern();

    /// <summary>
    /// Executes the delegated admin-consent grants, one resource at a time, inside a
    /// tenant-, audience-, and session-bound Azure CLI fallback session.
    /// </summary>
    public static async Task<(bool Attempted, bool Succeeded)> TryRunAsync(
        CommandExecutor executor,
        string blueprintSpObjectId,
        IReadOnlyList<ResourcePermissionSpec> specs,
        ILogger logger,
        CancellationToken ct,
        string graphBaseUrl = GraphApiConstants.BaseUrl,
        string? expectedTenantId = null,
        HttpMessageHandler? httpMessageHandler = null)
    {
        if (!GuidPattern().IsMatch(blueprintSpObjectId))
        {
            logger.LogWarning("az rest consent runner: invalid blueprint SP id - skipping.");
            return (false, false);
        }

        if (string.IsNullOrWhiteSpace(expectedTenantId) || !GuidPattern().IsMatch(expectedTenantId))
        {
            logger.LogWarning("az rest consent runner: invalid or missing expected tenant id - skipping.");
            return (false, false);
        }

        var delegatedSpecs = specs
            .Where(s => s.Scopes is { Length: > 0 })
            .ToList();

        if (delegatedSpecs.Count == 0) return (false, false);

        // Validate appId / scope values upfront before any az calls.
        foreach (var spec in delegatedSpecs)
        {
            if (!GuidPattern().IsMatch(spec.ResourceAppId))
            {
                logger.LogWarning("az rest consent runner: spec '{ResourceName}' has invalid ResourceAppId - skipping.", spec.ResourceName);
                return (false, false);
            }

            foreach (var scope in spec.Scopes)
            {
                if (!SafeScopePattern().IsMatch(scope))
                {
                    logger.LogWarning("az rest consent runner: spec '{ResourceName}' has unsafe scope value '{Scope}' - skipping.", spec.ResourceName, scope);
                    return (false, false);
                }
            }
        }

        var baseUrl = ConfigConstants.NormalizeGraphBaseUrl(graphBaseUrl);

        // Verify active az account tenant, validate JWT tid/aud/exp, and bind in-process HttpClient to the token.
        using var session = await AzCliFallbackSession.CreateAndValidateAsync(
            executor, expectedTenantId, baseUrl, logger, ct, httpMessageHandler: httpMessageHandler);
        if (session is null)
        {
            return (true, false);
        }

        logger.LogInformation("Granting delegated admin consent...");

        var allOk = true;
        foreach (var spec in delegatedSpecs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var ok = await GrantOneAsync(session, blueprintSpObjectId, spec, baseUrl, logger, ct);
                if (!ok) allOk = false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning("  '{Name}': unexpected exception while granting consent - {Message}", spec.ResourceName, ex.Message);
                allOk = false;
            }
        }

        return (true, allOk);
    }

    private static async Task<bool> GrantOneAsync(
        AzCliFallbackSession session,
        string blueprintSpObjectId,
        ResourcePermissionSpec spec,
        string graphBaseUrl,
        ILogger logger,
        CancellationToken ct)
    {
        // 1. Resolve the resource SP object id using the validated in-process bearer token.
        var resourceSpResult = await session.ExecuteGraphGetAsync(
            $"{graphBaseUrl}/v1.0/servicePrincipals?$filter={Uri.EscapeDataString($"appId eq '{spec.ResourceAppId}'")}&$select=id",
            ct);

        if (!resourceSpResult.Success)
        {
            logger.LogWarning(
                "  '{Name}': failed to look up resource service principal (HTTP {StatusCode}): {Error}",
                spec.ResourceName, resourceSpResult.StatusCode, resourceSpResult.Error.Trim());
            return false;
        }

        var resourceSpId = TryExtractFirstId(resourceSpResult.Body);
        if (string.IsNullOrWhiteSpace(resourceSpId) || !GuidPattern().IsMatch(resourceSpId))
        {
            logger.LogWarning(
                "  '{Name}': resource service principal not found in tenant - cannot grant consent.",
                spec.ResourceName);
            return false;
        }

        // 2. Check for an existing AllPrincipals grant for this (client, resource) pair.
        var grantFilter = $"clientId eq '{blueprintSpObjectId}' and resourceId eq '{resourceSpId}' and consentType eq 'AllPrincipals'";
        var grantQueryResult = await session.ExecuteGraphGetAsync(
            $"{graphBaseUrl}/v1.0/oauth2PermissionGrants?$filter={Uri.EscapeDataString(grantFilter)}",
            ct);

        if (!grantQueryResult.Success)
        {
            logger.LogWarning(
                "  '{Name}': failed to query existing oauth2PermissionGrants (HTTP {StatusCode}): {Error}",
                spec.ResourceName, grantQueryResult.StatusCode, grantQueryResult.Error.Trim());
            return false;
        }

        var (existingGrantId, existingScope) = TryExtractFirstGrantIdAndScope(grantQueryResult.Body);
        var existingScopes = string.IsNullOrWhiteSpace(existingScope)
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : existingScope.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mergedScopes = new HashSet<string>(existingScopes, StringComparer.OrdinalIgnoreCase);
        foreach (var s in spec.Scopes) mergedScopes.Add(s);

        if (existingGrantId is not null && mergedScopes.Count == existingScopes.Count)
        {
            logger.LogInformation("  '{Name}': delegated grant already includes the required scopes - no change needed.", spec.ResourceName);
            return true;
        }

        // 3. PATCH the existing grant (merged scope set) or POST a new one.
        var scopeValue = string.Join(' ', mergedScopes.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
        if (existingGrantId is not null)
        {
            if (!SafeScopePattern().IsMatch(existingGrantId))
            {
                logger.LogWarning("  '{Name}': existing oauth2PermissionGrant has an unexpected id format - skipping.", spec.ResourceName);
                return false;
            }

            var patchBody = JsonSerializer.Serialize(new { scope = scopeValue });
            var patched = await session.ExecuteGraphWithBodyAsync(
                method: "PATCH",
                url: $"{graphBaseUrl}/v1.0/oauth2PermissionGrants/{Uri.EscapeDataString(existingGrantId)}",
                bodyJson: patchBody,
                ct: ct);
            if (!patched)
            {
                logger.LogWarning("  '{Name}': PATCH of existing oauth2PermissionGrant failed.", spec.ResourceName);
                return false;
            }
            logger.LogInformation("  '{Name}': delegated grant updated (merged {New} new scope(s) into existing grant).",
                spec.ResourceName, mergedScopes.Count - existingScopes.Count);
            return true;
        }

        var createBody = JsonSerializer.Serialize(new
        {
            clientId = blueprintSpObjectId,
            consentType = "AllPrincipals",
            resourceId = resourceSpId,
            scope = scopeValue,
        });
        var created = await session.ExecuteGraphWithBodyAsync(
            method: "POST",
            url: $"{graphBaseUrl}/v1.0/oauth2PermissionGrants",
            bodyJson: createBody,
            ct: ct);
        if (!created)
        {
            logger.LogWarning("  '{Name}': POST of new oauth2PermissionGrant failed.", spec.ResourceName);
            return false;
        }

        logger.LogInformation("  '{Name}': delegated grant created ({Count} scope(s)).", spec.ResourceName, mergedScopes.Count);
        return true;
    }

    /// <summary>
    /// Parses an OData collection response (<c>{"value":[{...},...]}</c>) and returns the
    /// <c>id</c> of the first element, or null when the JSON is empty / unparseable / missing
    /// the id property. Used to convert a <c>$filter=appId eq '...'</c> lookup into an SP
    /// object id without needing System.Text.Json elsewhere.
    /// </summary>
    internal static string? TryExtractFirstId(string? azStandardOutput)
    {
        if (string.IsNullOrWhiteSpace(azStandardOutput)) return null;
        try
        {
            using var doc = JsonDocument.Parse(azStandardOutput);
            if (!doc.RootElement.TryGetProperty("value", out var value)) return null;
            if (value.GetArrayLength() == 0) return null;
            if (!value[0].TryGetProperty("id", out var id)) return null;
            if (id.ValueKind != JsonValueKind.String) return null;
            return id.GetString();
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Parses an oauth2PermissionGrants OData collection response and returns the first
    /// element's <c>id</c> and <c>scope</c> (space-separated scope set). Both can be null
    /// when the collection is empty.
    /// </summary>
    internal static (string? GrantId, string? Scope) TryExtractFirstGrantIdAndScope(string? azStandardOutput)
    {
        if (string.IsNullOrWhiteSpace(azStandardOutput)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(azStandardOutput);
            if (!doc.RootElement.TryGetProperty("value", out var value)) return (null, null);
            if (value.GetArrayLength() == 0) return (null, null);
            var first = value[0];
            string? id = first.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                ? idEl.GetString()
                : null;
            string? scope = first.TryGetProperty("scope", out var scEl) && scEl.ValueKind == JsonValueKind.String
                ? scEl.GetString()
                : null;
            return (id, scope);
        }
        catch (JsonException) { return (null, null); }
    }
}
