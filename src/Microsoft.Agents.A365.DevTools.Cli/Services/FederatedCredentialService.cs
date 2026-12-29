// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.Agents.A365.DevTools.Cli.Services;

/// <summary>
/// Service for managing federated identity credentials for agent blueprint applications.
/// Handles checking existing FICs and creating new ones with idempotency.
/// </summary>
public class FederatedCredentialService
{
    private readonly ILogger<FederatedCredentialService> _logger;
    private readonly GraphApiService _graphApiService;

    public FederatedCredentialService(ILogger<FederatedCredentialService> logger, GraphApiService graphApiService)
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
    /// Get all federated credentials for a blueprint application.
    /// </summary>
    /// <param name="tenantId">The tenant ID for authentication</param>
    /// <param name="blueprintObjectId">The blueprint application object ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of federated credentials</returns>
    public async Task<List<FederatedCredentialInfo>> GetFederatedCredentialsAsync(
        string tenantId,
        string blueprintObjectId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!CommandArgumentGuard.TryNormalizeEncodedGuid(blueprintObjectId, out var encodedBlueprintId))
            {
                _logger.LogError("Invalid blueprint object ID '{ObjectId}': must be a valid GUID.", blueprintObjectId);
                return new List<FederatedCredentialInfo>();
            }

            _logger.LogDebug("Retrieving federated credentials for blueprint: {ObjectId}", encodedBlueprintId);

            // Try standard endpoint first
            var primaryDoc = await _graphApiService.GraphGetAsync(
                tenantId,
                $"/beta/applications/{encodedBlueprintId}/federatedIdentityCredentials",
                cancellationToken,
                scopes: AuthenticationConstants.BlueprintDeleteScopes);

            JsonDocument? doc;
            if (primaryDoc != null && primaryDoc.RootElement.TryGetProperty("value", out var valueCheck) && valueCheck.GetArrayLength() > 0)
            {
                _logger.LogDebug("Standard endpoint returned {Count} credential(s)", valueCheck.GetArrayLength());
                doc = primaryDoc;
            }
            else
            {
                primaryDoc?.Dispose();
                _logger.LogDebug("Standard endpoint returned no credentials or failed, trying Agent Blueprint fallback endpoint");
                doc = await _graphApiService.GraphGetAsync(
                    tenantId,
                    $"/beta/applications/microsoft.graph.agentIdentityBlueprint/{encodedBlueprintId}/federatedIdentityCredentials",
                    cancellationToken,
                    scopes: AuthenticationConstants.BlueprintDeleteScopes);
            }

            if (doc == null)
            {
                _logger.LogDebug("No federated credentials found for blueprint: {ObjectId}", encodedBlueprintId);
                return new List<FederatedCredentialInfo>();
            }

            using (doc)
            {
                var credentials = ParseCredentials(doc.RootElement);
                _logger.LogDebug("Found {Count} federated credential(s) for blueprint: {ObjectId}",
                    credentials.Count, encodedBlueprintId);
                return credentials;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve federated credentials for blueprint: {ObjectId}", blueprintObjectId);
            return new List<FederatedCredentialInfo>();
        }
    }

    private async Task<(bool Succeeded, List<FederatedCredentialInfo> Credentials, bool UsedBlueprintRoute)>
        TryListFederatedCredentialsForDeletionAsync(
            string tenantId,
            string encodedBlueprintId,
            CancellationToken cancellationToken)
    {
        var standardEndpoint = $"/beta/applications/{encodedBlueprintId}/federatedIdentityCredentials";
        var blueprintEndpoint = $"/beta/applications/microsoft.graph.agentIdentityBlueprint/{encodedBlueprintId}/federatedIdentityCredentials";

        var standardResponse = await _graphApiService.GraphGetWithResponseAsync(
            tenantId,
            standardEndpoint,
            scopes: AuthenticationConstants.BlueprintDeleteScopes,
            ct: cancellationToken);

        using (var primaryDoc = standardResponse.Json)
        {
            if (standardResponse.IsSuccess && primaryDoc is not null)
            {
                var primaryCreds = ParseCredentials(primaryDoc.RootElement);
                if (primaryCreds.Count > 0)
                {
                    _logger.LogDebug("Standard endpoint returned {Count} credential(s)", primaryCreds.Count);
                    return (true, primaryCreds, false);
                }
            }
        }

        // Standard route returned empty, 404/400, or an error (e.g. 403 on standard route where blueprint route may work).
        var standardHadNonRouteError = !standardResponse.IsSuccess &&
                                       standardResponse.StatusCode is not (400 or 404);

        _logger.LogDebug(
            "Standard endpoint returned HTTP {StatusCode} with no credentials; checking Agent Blueprint endpoint",
            standardResponse.StatusCode);

        var fallbackResponse = await _graphApiService.GraphGetWithResponseAsync(
            tenantId,
            blueprintEndpoint,
            scopes: AuthenticationConstants.BlueprintDeleteScopes,
            ct: cancellationToken);

        using (var fallbackDoc = fallbackResponse.Json)
        {
            if (fallbackResponse.IsSuccess && fallbackDoc is not null)
            {
                var fallbackCreds = ParseCredentials(fallbackDoc.RootElement);
                _logger.LogDebug("Agent Blueprint endpoint returned {Count} credential(s)", fallbackCreds.Count);
                return (true, fallbackCreds, true);
            }
        }

        // Never mask a primary 403/5xx enumeration failure behind a fallback 404.
        if (standardHadNonRouteError || fallbackResponse.StatusCode != 404)
        {
            var failingStatus = fallbackResponse.StatusCode != 404
                ? fallbackResponse.StatusCode
                : standardResponse.StatusCode;
            _logger.LogError(
                "Failed to enumerate federated credentials for blueprint {ObjectId} (standard HTTP {StandardCode}, blueprint HTTP {BlueprintCode}).",
                encodedBlueprintId, standardResponse.StatusCode, fallbackResponse.StatusCode);
            if (failingStatus == 403)
            {
                _logger.LogWarning("Ensure the signed-in account owns the blueprint or has AgentIdentityBlueprint.ReadWrite.All.");
            }
            return (false, new List<FederatedCredentialInfo>(), true);
        }

        // Both routes confirmed empty/not found (200 empty or 404).
        return (true, new List<FederatedCredentialInfo>(), true);
    }

    private List<FederatedCredentialInfo> ParseCredentials(JsonElement root)
    {
        var credentials = new List<FederatedCredentialInfo>();
        if (!root.TryGetProperty("value", out var valueElement) || valueElement.ValueKind != JsonValueKind.Array)
        {
            return credentials;
        }

        foreach (var item in valueElement.EnumerateArray())
        {
            try
            {
                if (!item.TryGetProperty("id", out var idElement) || string.IsNullOrWhiteSpace(idElement.GetString()))
                {
                    _logger.LogWarning("Skipping federated credential with missing or empty 'id' field");
                    continue;
                }

                if (!item.TryGetProperty("name", out var nameElement) || string.IsNullOrWhiteSpace(nameElement.GetString()))
                {
                    _logger.LogWarning("Skipping federated credential with missing or empty 'name' field");
                    continue;
                }

                if (!item.TryGetProperty("issuer", out var issuerElement) || string.IsNullOrWhiteSpace(issuerElement.GetString()))
                {
                    _logger.LogWarning("Skipping federated credential with missing or empty 'issuer' field");
                    continue;
                }

                if (!item.TryGetProperty("subject", out var subjectElement) || string.IsNullOrWhiteSpace(subjectElement.GetString()))
                {
                    _logger.LogWarning("Skipping federated credential with missing or empty 'subject' field");
                    continue;
                }

                var audiences = new List<string>();
                if (item.TryGetProperty("audiences", out var audiencesElement) && audiencesElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var audience in audiencesElement.EnumerateArray())
                    {
                        var audienceValue = audience.GetString();
                        if (!string.IsNullOrWhiteSpace(audienceValue))
                        {
                            audiences.Add(audienceValue);
                        }
                    }
                }

                credentials.Add(new FederatedCredentialInfo
                {
                    Id = idElement.GetString(),
                    Name = nameElement.GetString(),
                    Issuer = issuerElement.GetString(),
                    Subject = subjectElement.GetString(),
                    Audiences = audiences
                });
            }
            catch (Exception itemEx)
            {
                _logger.LogWarning(itemEx, "Failed to parse federated credential entry, skipping");
            }
        }

        return credentials;
    }

    /// <summary>
    /// Check if a federated credential exists with matching subject and issuer.
    /// </summary>
    /// <param name="tenantId">The tenant ID for authentication</param>
    /// <param name="blueprintObjectId">The blueprint application object ID</param>
    /// <param name="subject">The subject to match (typically MSI principal ID)</param>
    /// <param name="issuer">The issuer to match</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if matching credential exists, false otherwise</returns>
    public async Task<FederatedCredentialCheckResult> CheckFederatedCredentialExistsAsync(
        string tenantId,
        string blueprintObjectId,
        string subject,
        string issuer,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var credentials = await GetFederatedCredentialsAsync(tenantId, blueprintObjectId, cancellationToken);

            var match = credentials.FirstOrDefault(c => 
                string.Equals(c.Subject, subject, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.Issuer, issuer, StringComparison.OrdinalIgnoreCase));

            if (match != null)
            {
                _logger.LogDebug("Found existing federated credential: {Name} (Subject: {Subject})", 
                    match.Name, subject);

                return new FederatedCredentialCheckResult
                {
                    Exists = true,
                    ExistingCredential = match
                };
            }

            _logger.LogDebug("No existing federated credential found with subject: {Subject}", subject);
            return new FederatedCredentialCheckResult
            {
                Exists = false
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to retrieve federated credentials for existence check. Assuming credential does not exist.");
            _logger.LogDebug("Error details: {Message}", ex.Message);
            return new FederatedCredentialCheckResult
            {
                Exists = false,
                ErrorMessage = ex.Message
            };
        }
    }

    /// <summary>
    /// Create a new federated identity credential for a blueprint.
    /// Handles HTTP 409 (already exists) as a success case.
    /// </summary>
    /// <param name="tenantId">The tenant ID for authentication</param>
    /// <param name="blueprintObjectId">The blueprint application object ID</param>
    /// <param name="name">The name for the federated credential</param>
    /// <param name="issuer">The issuer URL</param>
    /// <param name="subject">The subject (typically MSI principal ID)</param>
    /// <param name="audiences">List of audiences (typically ["api://AzureADTokenExchange"])</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Result indicating success or failure</returns>
    public async Task<FederatedCredentialCreateResult> CreateFederatedCredentialAsync(
        string tenantId,
        string blueprintObjectId,
        string name,
        string issuer,
        string subject,
        List<string> audiences,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!CommandArgumentGuard.TryNormalizeEncodedGuid(blueprintObjectId, out var encodedBlueprintId))
            {
                _logger.LogError("Invalid blueprint object ID '{ObjectId}': must be a valid GUID.", blueprintObjectId);
                return new FederatedCredentialCreateResult
                {
                    Success = false,
                    ErrorMessage = "Blueprint object ID must be a valid GUID."
                };
            }

            _logger.LogDebug("Creating federated credential: {Name} for blueprint: {ObjectId}", 
                name, encodedBlueprintId);

            var payload = new
            {
                name,
                issuer,
                subject,
                audiences
            };

            // Try both standard and Agent Blueprint-specific endpoints
            var endpoints = new[]
            {
                $"/beta/applications/{encodedBlueprintId}/federatedIdentityCredentials",
                $"/beta/applications/microsoft.graph.agentIdentityBlueprint/{encodedBlueprintId}/federatedIdentityCredentials"
            };

            foreach (var endpoint in endpoints)
            {
                _logger.LogDebug("Attempting federated credential creation with endpoint: {Endpoint}", endpoint);
                
                var response = await _graphApiService.GraphPostWithResponseAsync(
                    tenantId,
                    endpoint,
                    payload,
                    cancellationToken,
                    scopes: [AuthenticationConstants.AgentIdentityBlueprintReadWriteAllScope]);

                if (response.IsSuccess)
                {
                    _logger.LogInformation("Successfully created federated credential: {Name}", name);
                    return new FederatedCredentialCreateResult
                    {
                        Success = true,
                        AlreadyExisted = false
                    };
                }

                // Check for HTTP 409 (Conflict) - credential already exists
                if (response.StatusCode == 409)
                {
                    _logger.LogDebug("Federated credential already exists: {Name}", name);

                    return new FederatedCredentialCreateResult
                    {
                        Success = true,
                        AlreadyExisted = true
                    };
                }

                // Check if we should try the alternative endpoint
                if (response.StatusCode == 403 && response.Body?.Contains("Agent Blueprints are not supported") == true)
                {
                    _logger.LogDebug("Standard endpoint not supported for Agent Blueprints, trying specialized endpoint...");
                    continue;
                }

                // Check if we should try the alternative endpoint due to calling identity type
                if (response.StatusCode == 403 && response.Body?.Contains("This operation cannot be performed for the specified calling identity type") == true)
                {
                    _logger.LogDebug("Endpoint rejected calling identity type, trying alternative endpoint...");
                    continue;
                }

                // Check for HTTP 404 - resource not found (propagation delay)
                if (response.StatusCode == 404)
                {
                    _logger.LogDebug("Application not yet ready (HTTP 404), will retry...");
                    return new FederatedCredentialCreateResult
                    {
                        Success = false,
                        ErrorMessage = $"HTTP {response.StatusCode}: {response.ReasonPhrase}",
                        ShouldRetry = true
                    };
                }

                // For non-403 errors on first endpoint, try second endpoint
                if (response.StatusCode != 403 && endpoint == endpoints[0])
                {
                    _logger.LogDebug("First endpoint failed with HTTP {StatusCode}, trying second endpoint...", response.StatusCode);
                    continue;
                }

                // For 403 on first endpoint, try second endpoint (different identity path may succeed)
                if (response.StatusCode == 403 && endpoint == endpoints[0])
                {
                    _logger.LogDebug("First endpoint returned HTTP 403, trying alternative endpoint...");
                    continue;
                }

                // Both endpoints failed or single endpoint returned a non-retriable error
                var graphError = TryExtractGraphErrorMessage(response.Body);

                // 403 on second endpoint is a deterministic auth failure — do not retry
                if (response.StatusCode == 403)
                {
                    var errorDetail = graphError ?? "Insufficient privileges to complete the operation";
                    _logger.LogError("Failed to create federated credential '{Name}': {ErrorMessage}", name, errorDetail);
                    _logger.LogError("The authenticated account does not have sufficient privileges for this operation.");
                    _logger.LogError("Ensure the account has Application Administrator or Cloud App Administrator role,");
                    _logger.LogError("or that the user is an owner of the blueprint application in Entra ID.");
                    _logger.LogDebug("Federated credential error response body: {Body}", response.Body);
                    return new FederatedCredentialCreateResult
                    {
                        Success = false,
                        ErrorMessage = errorDetail,
                        ShouldRetry = false
                    };
                }

                if (graphError != null)
                    _logger.LogError("Failed to create federated credential '{Name}': {ErrorMessage}", name, graphError);
                else
                    _logger.LogError("Failed to create federated credential '{Name}': HTTP {StatusCode} {ReasonPhrase}", name, response.StatusCode, response.ReasonPhrase);
                _logger.LogDebug("Federated credential error response body: {Body}", response.Body);
                return new FederatedCredentialCreateResult
                {
                    Success = false,
                    ErrorMessage = $"HTTP {response.StatusCode}: {response.ReasonPhrase}",
                    ShouldRetry = false
                };
            }

            // Should not reach here, but handle it
            return new FederatedCredentialCreateResult
            {
                Success = false,
                ErrorMessage = "Failed after trying all endpoints"
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create federated credential: {Name}", name);
            return new FederatedCredentialCreateResult
            {
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    /// <summary>
    /// Delete a federated credential from a blueprint application.
    /// </summary>
    /// <param name="tenantId">The tenant ID for authentication</param>
    /// <param name="blueprintObjectId">The blueprint application object ID</param>
    /// <param name="credentialId">The federated credential ID to delete</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if deleted successfully or not found, false otherwise</returns>
    public Task<bool> DeleteFederatedCredentialAsync(
        string tenantId,
        string blueprintObjectId,
        string credentialId,
        CancellationToken cancellationToken = default)
        => DeleteFederatedCredentialAsync(tenantId, blueprintObjectId, credentialId, preferBlueprintRoute: true, cancellationToken);

    internal async Task<bool> DeleteFederatedCredentialAsync(
        string tenantId,
        string blueprintObjectId,
        string credentialId,
        bool preferBlueprintRoute,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!CommandArgumentGuard.TryNormalizeEncodedGuid(blueprintObjectId, out var encodedBlueprintId))
            {
                _logger.LogError("Invalid blueprint object ID '{ObjectId}': must be a valid GUID.", blueprintObjectId);
                return false;
            }

            if (!CommandArgumentGuard.TryNormalizeEncodedGuid(credentialId, out var encodedCredentialId))
            {
                _logger.LogError("Invalid federated credential ID '{CredentialId}': must be a valid GUID.", credentialId);
                return false;
            }

            _logger.LogDebug("Deleting federated credential: {CredentialId} from blueprint: {ObjectId}",
                encodedCredentialId, encodedBlueprintId);

            var blueprintEndpoint = $"/beta/applications/microsoft.graph.agentIdentityBlueprint/{encodedBlueprintId}/federatedIdentityCredentials/{encodedCredentialId}";
            var standardEndpoint = $"/beta/applications/{encodedBlueprintId}/federatedIdentityCredentials/{encodedCredentialId}";
            var primaryEndpoint = preferBlueprintRoute ? blueprintEndpoint : standardEndpoint;
            var fallbackEndpoint = preferBlueprintRoute ? standardEndpoint : blueprintEndpoint;

            // Only try the alternate route on 404/400 (route mismatch); never let an alternate 404 mask a 403/5xx failure.
            var primaryResponse = await _graphApiService.GraphDeleteWithResponseAsync(
                tenantId,
                primaryEndpoint,
                cancellationToken,
                scopes: AuthenticationConstants.BlueprintDeleteScopes);

            if (primaryResponse.IsSuccess)
            {
                _logger.LogDebug("Successfully deleted federated credential using primary endpoint: {CredentialId}", encodedCredentialId);
                return true;
            }

            if (primaryResponse.StatusCode is 400 or 404)
            {
                _logger.LogDebug(
                    "Primary endpoint returned HTTP {StatusCode}; trying alternate endpoint for federated credential deletion",
                    primaryResponse.StatusCode);

                var fallbackResponse = await _graphApiService.GraphDeleteWithResponseAsync(
                    tenantId,
                    fallbackEndpoint,
                    cancellationToken,
                    scopes: AuthenticationConstants.BlueprintDeleteScopes);

                if (fallbackResponse.IsSuccess || fallbackResponse.StatusCode == 404)
                {
                    _logger.LogDebug("Successfully deleted (or confirmed absent) federated credential using alternate endpoint: {CredentialId}", encodedCredentialId);
                    return true;
                }

                _logger.LogWarning(
                    "Failed to delete federated credential {CredentialId} on alternate endpoint (HTTP {StatusCode}).",
                    encodedCredentialId, fallbackResponse.StatusCode);
            }
            else
            {
                _logger.LogWarning(
                    "Failed to delete federated credential {CredentialId} on primary endpoint (HTTP {StatusCode}); not falling back to alternate route.",
                    encodedCredentialId, primaryResponse.StatusCode);
            }

            _logger.LogWarning("Federated credential deletion failed. This typically means the signed-in user is not the owner of the blueprint application.");
            _logger.LogWarning("If you own the blueprint, re-run 'a365 cleanup'. Otherwise, remove it manually via Entra portal > App registrations > (blueprint app) > Certificates and secrets > Federated credentials.");
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception deleting federated credential: {CredentialId}", credentialId);
            return false;
        }
    }

    /// <summary>
    /// Delete all federated credentials from a blueprint application.
    /// </summary>
    /// <param name="tenantId">The tenant ID for authentication</param>
    /// <param name="blueprintObjectId">The blueprint application object ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if all credentials deleted successfully, false otherwise</returns>
    public async Task<bool> DeleteAllFederatedCredentialsAsync(
        string tenantId,
        string blueprintObjectId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!CommandArgumentGuard.TryNormalizeEncodedGuid(blueprintObjectId, out var encodedBlueprintId))
            {
                _logger.LogError("Invalid blueprint object ID '{ObjectId}': must be a valid GUID.", blueprintObjectId);
                return false;
            }

            _logger.LogInformation("Retrieving federated credentials for deletion from blueprint: {ObjectId}", encodedBlueprintId);

            var (enumerated, credentials, usedBlueprintRoute) = await TryListFederatedCredentialsForDeletionAsync(
                tenantId, encodedBlueprintId, cancellationToken);

            if (!enumerated)
            {
                return false;
            }

            if (credentials.Count == 0)
            {
                _logger.LogInformation("No federated credentials found to delete");
                return true;
            }

            _logger.LogInformation("Found {Count} federated credential(s) to delete", credentials.Count);

            bool allSuccess = true;
            foreach (var credential in credentials)
            {
                if (string.IsNullOrWhiteSpace(credential.Id))
                {
                    _logger.LogWarning("Skipping credential with missing ID");
                    continue;
                }

                _logger.LogInformation("Deleting federated credential: {Name}", credential.Name ?? credential.Id);

                var deleted = await DeleteFederatedCredentialAsync(
                    tenantId,
                    encodedBlueprintId,
                    credential.Id,
                    preferBlueprintRoute: usedBlueprintRoute,
                    cancellationToken);

                if (deleted)
                {
                    _logger.LogInformation("Federated credential deleted: {Name}", credential.Name ?? credential.Id);
                }
                else
                {
                    _logger.LogWarning("Failed to delete federated credential: {Name}", credential.Name ?? credential.Id);
                    allSuccess = false;
                }
            }

            return allSuccess;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception deleting federated credentials from blueprint: {ObjectId}", blueprintObjectId);
            return false;
        }
    }

    private static string? TryExtractGraphErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error) &&
                error.TryGetProperty("message", out var msg))
            {
                return msg.GetString();
            }
        }
        catch { /* ignore parse errors */ }
        return null;
    }
}
