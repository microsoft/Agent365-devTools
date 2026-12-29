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
/// Assigns S2S app roles on the agent blueprint service principal against the Graph
/// <c>servicePrincipals/{id}/appRoleAssignments</c> endpoint using a validated Azure CLI token
/// bound to the expected tenant, audience, and ephemeral fallback session.
/// </summary>
internal static partial class AzRestS2SRunner
{
    [GeneratedRegex(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"^[A-Za-z0-9._-]+$")]
    private static partial Regex SafeRolePattern();

    /// <summary>
    /// Assigns every <see cref="ResourcePermissionSpec.AppRoleScopes"/> on every spec to
    /// the blueprint SP inside a tenant-, audience-, and session-bound Azure CLI fallback session.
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
            logger.LogWarning("az rest S2S runner: invalid blueprint SP id - skipping.");
            return (false, false);
        }

        if (string.IsNullOrWhiteSpace(expectedTenantId) || !GuidPattern().IsMatch(expectedTenantId))
        {
            logger.LogWarning("az rest S2S runner: invalid or missing expected tenant id - skipping.");
            return (false, false);
        }

        var s2sSpecs = specs
            .Where(s => s.AppRoleScopes is { Length: > 0 })
            .ToList();

        if (s2sSpecs.Count == 0) return (false, false);

        foreach (var spec in s2sSpecs)
        {
            if (!GuidPattern().IsMatch(spec.ResourceAppId))
            {
                logger.LogWarning("az rest S2S runner: spec '{ResourceName}' has invalid ResourceAppId - skipping.", spec.ResourceName);
                return (false, false);
            }
            foreach (var role in spec.AppRoleScopes!)
            {
                if (!SafeRolePattern().IsMatch(role))
                {
                    logger.LogWarning("az rest S2S runner: spec '{ResourceName}' has unsafe role value '{Role}' - skipping.", spec.ResourceName, role);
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

        logger.LogInformation("Assigning S2S app roles...");

        HashSet<(string ResourceId, string AppRoleId)>? existingAssignments;
        try
        {
            existingAssignments = await GetExistingAssignmentsAsync(session, blueprintSpObjectId, baseUrl, logger, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Failed to read existing S2S app role assignments - {Message}", ex.Message);
            return (true, false);
        }

        if (existingAssignments is null)
        {
            return (true, false);
        }

        var allOk = true;
        foreach (var spec in s2sSpecs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var ok = await AssignOneAsync(session, blueprintSpObjectId, spec, existingAssignments, baseUrl, logger, ct);
                if (!ok) allOk = false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning("  '{Name}': unexpected exception while assigning app role - {Message}", spec.ResourceName, ex.Message);
                allOk = false;
            }
        }

        return (true, allOk);
    }

    private static async Task<bool> AssignOneAsync(
        AzCliFallbackSession session,
        string blueprintSpObjectId,
        ResourcePermissionSpec spec,
        HashSet<(string ResourceId, string AppRoleId)> existingAssignments,
        string graphBaseUrl,
        ILogger logger,
        CancellationToken ct)
    {
        var spResult = await session.ExecuteGraphGetAsync(
            $"{graphBaseUrl}/v1.0/servicePrincipals?$filter={Uri.EscapeDataString($"appId eq '{spec.ResourceAppId}'")}&$select=id,appRoles",
            ct);

        if (!spResult.Success)
        {
            logger.LogWarning(
                "  '{Name}': failed to look up resource service principal (HTTP {StatusCode}): {Error}",
                spec.ResourceName, spResult.StatusCode, spResult.Error.Trim());
            return false;
        }

        var (resourceSpId, appRolesByValue) = TryExtractFirstSpIdAndAppRoles(spResult.Body);
        if (string.IsNullOrWhiteSpace(resourceSpId) || !GuidPattern().IsMatch(resourceSpId))
        {
            logger.LogWarning("  '{Name}': resource service principal not found in tenant - cannot assign app role.", spec.ResourceName);
            return false;
        }

        var allOk = true;
        foreach (var role in spec.AppRoleScopes!)
        {
            if (!appRolesByValue.TryGetValue(role, out var appRoleId))
            {
                logger.LogWarning("  '{Name}': app role '{Role}' is not published on the resource - skipping.", spec.ResourceName, role);
                allOk = false;
                continue;
            }

            if (existingAssignments.Contains((resourceSpId, appRoleId)))
            {
                logger.LogInformation("  '{Name}': app role '{Role}' already assigned - no change needed.", spec.ResourceName, role);
                continue;
            }

            var createBody = JsonSerializer.Serialize(new
            {
                principalId = blueprintSpObjectId,
                resourceId = resourceSpId,
                appRoleId = appRoleId,
            });
            var created = await session.ExecuteGraphWithBodyAsync(
                method: "POST",
                url: $"{graphBaseUrl}/v1.0/servicePrincipals/{Uri.EscapeDataString(blueprintSpObjectId)}/appRoleAssignments",
                bodyJson: createBody,
                ct: ct);

            if (!created)
            {
                logger.LogWarning("  '{Name}': POST of new appRoleAssignment for role '{Role}' failed.", spec.ResourceName, role);
                allOk = false;
                continue;
            }

            existingAssignments.Add((resourceSpId, appRoleId));
            logger.LogInformation("  '{Name}': app role '{Role}' assigned.", spec.ResourceName, role);
        }

        return allOk;
    }

    private static async Task<HashSet<(string, string)>?> GetExistingAssignmentsAsync(
        AzCliFallbackSession session,
        string blueprintSpObjectId,
        string graphBaseUrl,
        ILogger logger,
        CancellationToken ct)
    {
        var result = await session.ExecuteGraphGetAsync(
            $"{graphBaseUrl}/v1.0/servicePrincipals/{Uri.EscapeDataString(blueprintSpObjectId)}/appRoleAssignments",
            ct);

        if (!result.Success)
        {
            logger.LogWarning(
                "Fallback Graph GET appRoleAssignments failed (HTTP {StatusCode}): {Error}",
                result.StatusCode, result.Error.Trim());
            return null;
        }

        var assignments = new HashSet<(string, string)>();
        if (string.IsNullOrWhiteSpace(result.Body)) return assignments;
        try
        {
            using var doc = JsonDocument.Parse(result.Body);
            if (doc.RootElement.TryGetProperty("value", out var arr))
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.TryGetProperty("resourceId", out var resourceEl) &&
                        item.TryGetProperty("appRoleId", out var roleEl) &&
                        resourceEl.ValueKind == JsonValueKind.String &&
                        roleEl.ValueKind == JsonValueKind.String)
                    {
                        var resourceId = resourceEl.GetString();
                        var appRoleId = roleEl.GetString();
                        if (!string.IsNullOrEmpty(resourceId) && !string.IsNullOrEmpty(appRoleId))
                            assignments.Add((resourceId, appRoleId));
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            logger.LogWarning("Failed to parse appRoleAssignments response - assuming empty set: {Message}", ex.Message);
            return assignments;
        }
        return assignments;
    }

    /// <summary>
    /// Parses the resource-SP-with-appRoles response and returns the SP id plus a
    /// case-insensitive map from app role <c>value</c> (the user-facing name like
    /// "Agent365.Observability.OtelWrite") to <c>id</c> (the GUID required by the
    /// assignment body). Map is empty when the SP exposes no app roles.
    /// </summary>
    internal static (string? SpId, Dictionary<string, string> AppRolesByValue) TryExtractFirstSpIdAndAppRoles(string? azStandardOutput)
    {
        var rolesByValue = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(azStandardOutput)) return (null, rolesByValue);
        try
        {
            using var doc = JsonDocument.Parse(azStandardOutput);
            if (!doc.RootElement.TryGetProperty("value", out var value)) return (null, rolesByValue);
            if (value.GetArrayLength() == 0) return (null, rolesByValue);

            var first = value[0];
            string? spId = first.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                ? idEl.GetString()
                : null;

            if (first.TryGetProperty("appRoles", out var rolesEl) && rolesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var role in rolesEl.EnumerateArray())
                {
                    if (role.TryGetProperty("value", out var roleValEl) &&
                        role.TryGetProperty("id", out var roleIdEl) &&
                        roleValEl.ValueKind == JsonValueKind.String &&
                        roleIdEl.ValueKind == JsonValueKind.String)
                    {
                        var v = roleValEl.GetString();
                        var i = roleIdEl.GetString();
                        if (!string.IsNullOrEmpty(v) && !string.IsNullOrEmpty(i))
                            rolesByValue[v] = i;
                    }
                }
            }

            return (spId, rolesByValue);
        }
        catch (JsonException)
        {
            return (null, rolesByValue);
        }
    }
}
