// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;

namespace Microsoft.Agents.A365.DevTools.Cli.Services;

/// <summary>
/// Service for validating Azure CLI authentication using the existing CommandExecutor.
/// </summary>
public class AzureAuthValidator
{
    private const string AppServiceResourceUrl = "https://appservice.azure.com";
    private readonly ILogger<AzureAuthValidator> _logger;
    private readonly CommandExecutor _executor;

    public AzureAuthValidator(ILogger<AzureAuthValidator> logger, CommandExecutor executor)
    {
        _logger = logger;
        _executor = executor;
    }

    /// <summary>
    /// Validates Azure CLI authentication and optionally checks the active subscription.
    /// </summary>
    /// <param name="expectedSubscriptionId">The expected subscription ID to validate against. If null, only checks authentication.</param>
    /// <returns>True if authenticated and subscription matches (if specified), false otherwise.</returns>
    public virtual Task<bool> ValidateAuthenticationAsync(string? expectedSubscriptionId = null, CancellationToken ct = default)
        => ValidateAuthenticationCoreAsync(expectedSubscriptionId, expectedTenantId: null, ct);

    /// <summary>
    /// Validates Azure CLI authentication and verifies that the active account matches
    /// <paramref name="expectedTenantId"/> (and optionally <paramref name="expectedSubscriptionId"/>).
    /// </summary>
    public virtual Task<bool> ValidateTenantAuthenticationAsync(
        string expectedTenantId,
        string? expectedSubscriptionId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedTenantId);
        return ValidateAuthenticationCoreAsync(expectedSubscriptionId, expectedTenantId, ct);
    }

    private async Task<bool> ValidateAuthenticationCoreAsync(
        string? expectedSubscriptionId,
        string? expectedTenantId,
        CancellationToken ct)
    {
        try
        {
            string? canonicalExpectedTenantId = null;
            if (!string.IsNullOrWhiteSpace(expectedTenantId))
            {
                if (!CommandArgumentGuard.TryCanonicalizeGuid(expectedTenantId, out var parsedTenant))
                {
                    _logger.LogError("Expected tenant ID '{TenantId}' is not a valid GUID.", expectedTenantId);
                    return false;
                }

                canonicalExpectedTenantId = parsedTenant;
            }

            // Check Azure CLI authentication by trying to get current account
            var result = await _executor.ExecuteAsync("az", "account show --output json", captureOutput: true, suppressErrorLogging: true, cancellationToken: ct);

            if (!result.Success)
            {
                _logger.LogDebug("Azure CLI authentication check failed: {Error}", result.StandardError);
                return false;
            }

            // Clean and parse the account information
            var cleanedOutput = JsonDeserializationHelper.CleanAzureCliJsonOutput(result.StandardOutput);
            using var accountJson = JsonDocument.Parse(cleanedOutput);
            var root = accountJson.RootElement;

            var subscriptionId = root.GetProperty("id").GetString() ?? string.Empty;
            var subscriptionName = root.GetProperty("name").GetString() ?? string.Empty;
            var userName = root.GetProperty("user").GetProperty("name").GetString() ?? string.Empty;

            _logger.LogDebug("Azure CLI authenticated as: {UserName}", userName);
            _logger.LogDebug("   Active subscription: {SubscriptionName} ({SubscriptionId})", 
                subscriptionName, subscriptionId);

            if (canonicalExpectedTenantId is not null)
            {
                var actualTenantRaw = root.TryGetProperty("tenantId", out var tidEl) && tidEl.ValueKind == JsonValueKind.String
                    ? tidEl.GetString()
                    : null;
                if (!CommandArgumentGuard.TryCanonicalizeGuid(actualTenantRaw, out var actualTenantId) ||
                    !string.Equals(actualTenantId, canonicalExpectedTenantId, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning(
                        "Azure CLI tenant mismatch - expected: {Expected}, current: {Current}",
                        canonicalExpectedTenantId, actualTenantRaw ?? "(missing)");
                    return false;
                }
            }

            // Validate subscription if specified
            if (!string.IsNullOrEmpty(expectedSubscriptionId))
            {
                if (!string.Equals(subscriptionId, expectedSubscriptionId, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogDebug("Subscription mismatch — expected: {Expected}, current: {Current}", expectedSubscriptionId, subscriptionId);
                    return false;
                }
                
                _logger.LogDebug("Using correct subscription: {SubscriptionId}", expectedSubscriptionId);
            }

            return true;
        }
        catch (JsonException ex)
        {
            _logger.LogError("Failed to parse Azure account information: {Message}", ex.Message);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to validate Azure CLI authentication");
            return false;
        }
    }

    /// <summary>
    /// Probes the Azure App Service token scope to verify deployment credentials are valid.
    /// Returns false if the grant is expired or revoked (AADSTS50173 / invalid_grant) or
    /// if a returned token fails audience/expiration validation.
    /// </summary>
    public virtual async Task<bool> GetAppServiceTokenAsync(CancellationToken ct = default)
    {
        var result = await _executor.ExecuteAsync(
            "az",
            $"account get-access-token --resource {AppServiceResourceUrl}",
            captureOutput: true,
            suppressErrorLogging: true,
            cancellationToken: ct);

        if (!result.Success)
        {
            _logger.LogDebug("App Service token probe: expired or revoked");
            return false;
        }

        // When az returns JSON with accessToken, verify audience and expiration without logging the token.
        if (!string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            try
            {
                var cleaned = JsonDeserializationHelper.CleanAzureCliJsonOutput(result.StandardOutput);
                using var doc = JsonDocument.Parse(cleaned);
                if (doc.RootElement.TryGetProperty("accessToken", out var tokenEl) &&
                    tokenEl.ValueKind == JsonValueKind.String)
                {
                    var jwt = tokenEl.GetString();
                    var tid = JwtHelper.TryDecodeClaim(jwt, "tid");
                    if (!string.IsNullOrWhiteSpace(tid))
                    {
                        var validation = AzCliTokenValidator.ValidateToken(jwt, tid, AppServiceResourceUrl);
                        if (!validation.IsValid)
                        {
                            _logger.LogWarning("App Service token probe rejected: {Reason}", validation.ErrorMessage);
                            return false;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore non-JSON output from test stubs that only verify exit code.
            }
        }

        _logger.LogDebug("App Service token probe: valid");
        return true;
    }
}