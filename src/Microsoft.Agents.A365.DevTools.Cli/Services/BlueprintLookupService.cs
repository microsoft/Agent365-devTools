// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Agents.A365.DevTools.Cli.Models;

namespace Microsoft.Agents.A365.DevTools.Cli.Services;

/// <summary>
/// Service for discovering and looking up agent blueprint applications and service principals.
/// Implements dual-path discovery: primary lookup by objectId, fallback to query by displayName.
/// </summary>
public class BlueprintLookupService
{
    private const string BlueprintCollectionPath = "/beta/applications/microsoft.graph.agentIdentityBlueprint";

    private readonly ILogger<BlueprintLookupService> _logger;
    private readonly GraphApiService _graphApiService;

    public BlueprintLookupService(ILogger<BlueprintLookupService> logger, GraphApiService graphApiService)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _graphApiService = graphApiService ?? throw new ArgumentNullException(nameof(graphApiService));
    }

    /// <summary>
    /// Gets or sets the custom client app ID to use for Microsoft Graph authentication.
    /// </summary>
    public string? CustomClientAppId
    {
        get => _graphApiService.CustomClientAppId;
        set => _graphApiService.CustomClientAppId = value;
    }

    /// <summary>
    /// Get blueprint application by object ID (primary path).
    /// </summary>
    /// <param name="tenantId">The tenant ID for authentication</param>
    /// <param name="objectId">The blueprint application object ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Lookup result with blueprint details if found</returns>
    public async Task<BlueprintLookupResult> GetApplicationByObjectIdAsync(
        string tenantId,
        string objectId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!CommandArgumentGuard.TryNormalizeEncodedGuid(objectId, out var encodedObjectId))
            {
                _logger.LogWarning("Rejected non-GUID blueprint objectId: {ObjectId}", objectId);
                return new BlueprintLookupResult
                {
                    Found = false,
                    LookupMethod = "objectId",
                    ErrorMessage = "Blueprint object ID must be a valid GUID."
                };
            }

            _logger.LogDebug("Looking up blueprint by objectId: {ObjectId}", encodedObjectId);

            using var doc = await _graphApiService.GraphGetAsync(
                tenantId,
                $"/beta/applications/{encodedObjectId}",
                cancellationToken);

            if (doc == null)
            {
                _logger.LogDebug("Blueprint not found with objectId: {ObjectId}", encodedObjectId);
                return new BlueprintLookupResult
                {
                    Found = false,
                    LookupMethod = "objectId"
                };
            }

            var root = doc.RootElement;
            var appId = root.GetProperty("appId").GetString();
            var displayName = root.GetProperty("displayName").GetString();

            _logger.LogDebug("Found blueprint: {DisplayName} (ObjectId: {ObjectId}, AppId: {AppId})",
                displayName, encodedObjectId, appId);

            return new BlueprintLookupResult
            {
                Found = true,
                ObjectId = encodedObjectId,
                AppId = appId,
                DisplayName = displayName,
                LookupMethod = "objectId"
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to look up blueprint by objectId: {ObjectId}", objectId);
            return new BlueprintLookupResult
            {
                Found = false,
                LookupMethod = "objectId",
                ErrorMessage = ex.Message
            };
        }
    }

    /// <summary>
    /// Get blueprint application by display name (fallback path for migration).
    /// Only agent identity blueprints are matched; sign-in audience is not a criterion.
    /// </summary>
    /// <param name="tenantId">The tenant ID for authentication</param>
    /// <param name="displayName">The blueprint display name to search for</param>
    /// <param name="preferredObjectId">Stored object ID used to pick among multiple matches</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Lookup result with blueprint details if found</returns>
    public async Task<BlueprintLookupResult> GetApplicationByDisplayNameAsync(
        string tenantId,
        string displayName,
        string? preferredObjectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!CommandArgumentGuard.TryValidateAndCanonicalizeDisplayName(
                    displayName, out var canonicalDisplayName, out var validationError))
            {
                _logger.LogWarning("Rejected invalid blueprint displayName: {Error}", validationError);
                return new BlueprintLookupResult
                {
                    Found = false,
                    LookupMethod = "displayName",
                    ErrorMessage = validationError
                };
            }

            string? canonicalPreferredObjectId = null;
            if (!string.IsNullOrWhiteSpace(preferredObjectId))
            {
                if (!CommandArgumentGuard.TryCanonicalizeGuid(preferredObjectId, out var parsedPreferred))
                {
                    _logger.LogWarning("Rejected non-GUID preferred blueprint objectId: {ObjectId}", preferredObjectId);
                    return new BlueprintLookupResult
                    {
                        Found = false,
                        LookupMethod = "displayName",
                        ErrorMessage = "Stored blueprint object ID must be a valid GUID."
                    };
                }

                canonicalPreferredObjectId = parsedPreferred;
            }

            _logger.LogDebug("Looking up blueprint by displayName: {DisplayName}", canonicalDisplayName);

            var encodedFilter = CommandArgumentGuard.BuildEncodedDisplayNameODataFilter(canonicalDisplayName);
            var matches = new List<JsonElement>();
            string? nextPath = $"{BlueprintCollectionPath}?$filter={encodedFilter}";
            var visited = new HashSet<string>(StringComparer.Ordinal);

            // Follow pagination so duplicate blueprints on later pages are never silently missed.
            while (nextPath is not null && visited.Add(nextPath))
            {
                // The type cast restricts matches to blueprints; this endpoint requires AgentIdentityBlueprint.* scopes.
                var response = await _graphApiService.GraphGetWithResponseAsync(
                    tenantId,
                    nextPath,
                    scopes: [AuthenticationConstants.AgentIdentityBlueprintReadWriteAllScope],
                    ct: cancellationToken);

                if (!response.IsSuccess)
                {
                    response.Json?.Dispose();
                    var errorMessage = $"Graph application lookup failed with HTTP {response.StatusCode} {response.ReasonPhrase}.";
                    _logger.LogDebug(
                        "Blueprint lookup by displayName failed with HTTP {StatusCode} {ReasonPhrase}: {Body}",
                        response.StatusCode,
                        response.ReasonPhrase,
                        response.Body);
                    return new BlueprintLookupResult
                    {
                        Found = false,
                        LookupMethod = "displayName",
                        ErrorMessage = errorMessage
                    };
                }

                using var doc = response.Json;
                if (doc == null)
                {
                    return new BlueprintLookupResult
                    {
                        Found = false,
                        LookupMethod = "displayName",
                        ErrorMessage = "Graph application lookup returned an empty response."
                    };
                }

                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("value", out var valueElement) ||
                    valueElement.ValueKind != JsonValueKind.Array)
                {
                    throw new JsonException("Graph application lookup returned an invalid application collection.");
                }

                foreach (var item in valueElement.EnumerateArray())
                {
                    matches.Add(item.Clone());
                }

                nextPath = root.TryGetProperty("@odata.nextLink", out var nextLinkEl) &&
                           nextLinkEl.ValueKind == JsonValueKind.String
                    ? nextLinkEl.GetString()
                    : null;
            }

            if (matches.Count == 0)
            {
                _logger.LogDebug("No blueprints found with displayName: {DisplayName}", canonicalDisplayName);
                return new BlueprintLookupResult
                {
                    Found = false,
                    LookupMethod = "displayName"
                };
            }

            JsonElement? selectedMatch = null;
            if (!string.IsNullOrWhiteSpace(canonicalPreferredObjectId))
            {
                foreach (var candidate in matches)
                {
                    if (candidate.ValueKind != JsonValueKind.Object ||
                        !candidate.TryGetProperty("id", out var candidateId) ||
                        candidateId.ValueKind != JsonValueKind.String ||
                        string.IsNullOrWhiteSpace(candidateId.GetString()))
                    {
                        _logger.LogWarning("Graph application lookup returned a row without a valid object ID; skipping it while locating the stored blueprint.");
                        continue;
                    }

                    if (string.Equals(
                            candidateId.GetString(),
                            canonicalPreferredObjectId,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        selectedMatch = candidate;
                        break;
                    }
                }
            }

            if (selectedMatch is null && matches.Count == 1)
            {
                selectedMatch = matches[0];
            }

            if (selectedMatch is null)
            {
                var conflictingIds = matches
                    .Where(m => m.ValueKind == JsonValueKind.Object)
                    .Select(m =>
                    {
                        var oid = m.TryGetProperty("id", out var oidEl) && oidEl.ValueKind == JsonValueKind.String ? oidEl.GetString() : null;
                        var aid = m.TryGetProperty("appId", out var aidEl) && aidEl.ValueKind == JsonValueKind.String ? aidEl.GetString() : null;
                        return !string.IsNullOrWhiteSpace(aid) && !string.IsNullOrWhiteSpace(oid)
                            ? $"{aid} (objectId: {oid})"
                            : aid ?? oid ?? "(unknown)";
                    })
                    .ToArray();

                var conflictList = conflictingIds.Length > 0
                    ? $" Conflicting IDs: {string.Join(", ", conflictingIds)}."
                    : string.Empty;

                var errorMessage = string.IsNullOrWhiteSpace(canonicalPreferredObjectId)
                    ? $"Multiple blueprints were found with display name '{canonicalDisplayName}'.{conflictList}"
                    : $"Multiple blueprints were found with display name '{canonicalDisplayName}', but none matched the stored object ID '{canonicalPreferredObjectId}'.{conflictList}";
                _logger.LogWarning("{ErrorMessage}", errorMessage);
                return new BlueprintLookupResult
                {
                    Found = false,
                    LookupMethod = "displayName",
                    ErrorMessage = errorMessage
                };
            }

            var selected = selectedMatch.Value;
            if (selected.ValueKind != JsonValueKind.Object ||
                !selected.TryGetProperty("id", out var idElement) ||
                idElement.ValueKind != JsonValueKind.String ||
                !CommandArgumentGuard.TryCanonicalizeGuid(idElement.GetString(), out var objectId) ||
                !selected.TryGetProperty("appId", out var appIdElement) ||
                appIdElement.ValueKind != JsonValueKind.String ||
                !CommandArgumentGuard.TryCanonicalizeGuid(appIdElement.GetString(), out var appId) ||
                !selected.TryGetProperty("displayName", out var displayNameElement) ||
                displayNameElement.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(displayNameElement.GetString()))
            {
                throw new JsonException("Graph application lookup returned an invalid blueprint.");
            }

            var foundDisplayName = displayNameElement.GetString();
            var foundSignInAudience = selected.TryGetProperty("signInAudience", out var audienceElement) &&
                audienceElement.ValueKind == JsonValueKind.String
                    ? audienceElement.GetString()
                    : null;

            if (!string.IsNullOrWhiteSpace(canonicalPreferredObjectId) &&
                !string.Equals(objectId, canonicalPreferredObjectId, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "Stored blueprint object ID {StoredObjectId} did not match the sole application found for display name '{DisplayName}'. Continuing with object ID {SelectedObjectId}; setup will update the stored blueprint identifiers.",
                    canonicalPreferredObjectId, foundDisplayName, objectId);
            }

            _logger.LogDebug("Found blueprint: {DisplayName} (ObjectId: {ObjectId}, AppId: {AppId})",
                foundDisplayName, objectId, appId);

            return new BlueprintLookupResult
            {
                Found = true,
                ObjectId = objectId,
                AppId = appId,
                DisplayName = foundDisplayName,
                SignInAudience = foundSignInAudience,
                LookupMethod = "displayName",
                RequiresPersistence = true
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to look up blueprint by displayName: {DisplayName}", displayName);
            return new BlueprintLookupResult
            {
                Found = false,
                LookupMethod = "displayName",
                ErrorMessage = ex.Message
            };
        }
    }

    /// <summary>
    /// Get service principal by object ID (primary path).
    /// </summary>
    /// <param name="tenantId">The tenant ID for authentication</param>
    /// <param name="objectId">The service principal object ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Lookup result with service principal details if found</returns>
    public async Task<ServicePrincipalLookupResult> GetServicePrincipalByObjectIdAsync(
        string tenantId,
        string objectId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!CommandArgumentGuard.TryNormalizeEncodedGuid(objectId, out var encodedObjectId))
            {
                _logger.LogWarning("Rejected non-GUID service principal objectId: {ObjectId}", objectId);
                return new ServicePrincipalLookupResult
                {
                    Found = false,
                    LookupMethod = "objectId",
                    ErrorMessage = "Service principal object ID must be a valid GUID."
                };
            }

            _logger.LogDebug("Looking up service principal by objectId: {ObjectId}", encodedObjectId);

            using var doc = await _graphApiService.GraphGetAsync(
                tenantId,
                $"/v1.0/servicePrincipals/{encodedObjectId}",
                cancellationToken);

            if (doc == null)
            {
                _logger.LogDebug("Service principal not found with objectId: {ObjectId}", encodedObjectId);
                return new ServicePrincipalLookupResult
                {
                    Found = false,
                    LookupMethod = "objectId"
                };
            }

            var root = doc.RootElement;
            var appId = root.GetProperty("appId").GetString();
            var displayName = root.GetProperty("displayName").GetString();

            _logger.LogDebug("Found service principal: {DisplayName} (ObjectId: {ObjectId}, AppId: {AppId})",
                displayName, encodedObjectId, appId);

            return new ServicePrincipalLookupResult
            {
                Found = true,
                ObjectId = encodedObjectId,
                AppId = appId,
                DisplayName = displayName,
                LookupMethod = "objectId"
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to look up service principal by objectId: {ObjectId}", objectId);
            return new ServicePrincipalLookupResult
            {
                Found = false,
                LookupMethod = "objectId",
                ErrorMessage = ex.Message
            };
        }
    }

    /// <summary>
    /// Get service principal by app ID (fallback path for migration).
    /// </summary>
    /// <param name="tenantId">The tenant ID for authentication</param>
    /// <param name="appId">The application (client) ID to search for</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Lookup result with service principal details if found</returns>
    public async Task<ServicePrincipalLookupResult> GetServicePrincipalByAppIdAsync(
        string tenantId,
        string appId,
        CancellationToken cancellationToken = default,
        IEnumerable<string>? scopes = null)
    {
        try
        {
            if (!CommandArgumentGuard.TryCanonicalizeGuid(appId, out var canonicalAppId))
            {
                _logger.LogWarning("Rejected non-GUID service principal appId: {AppId}", appId);
                return new ServicePrincipalLookupResult
                {
                    Found = false,
                    LookupMethod = "appId",
                    ErrorMessage = "Application ID must be a valid GUID."
                };
            }

            _logger.LogDebug("Looking up service principal by appId: {AppId}", canonicalAppId);

            // Pass scopes so the caller can opt-in to a MSAL token with Application.Read.All.
            // Without Application.Read.All the az CLI token causes Graph to return an empty array silently.
            var objectId = await _graphApiService.LookupServicePrincipalByAppIdAsync(tenantId, canonicalAppId, cancellationToken, scopes);

            if (objectId == null)
            {
                _logger.LogDebug("No service principal found with appId: {AppId}", canonicalAppId);
                return new ServicePrincipalLookupResult
                {
                    Found = false,
                    LookupMethod = "appId"
                };
            }

            _logger.LogDebug("Found service principal (ObjectId: {ObjectId}, AppId: {AppId})", objectId, canonicalAppId);

            // Note: DisplayName is not queried in this lookup path ($select=id only) — callers must not rely on it being populated.
            return new ServicePrincipalLookupResult
            {
                Found = true,
                ObjectId = objectId,
                AppId = canonicalAppId,
                LookupMethod = "appId",
                RequiresPersistence = true
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to look up service principal by appId: {AppId}", appId);
            return new ServicePrincipalLookupResult
            {
                Found = false,
                LookupMethod = "appId",
                ErrorMessage = ex.Message
            };
        }
    }
}
