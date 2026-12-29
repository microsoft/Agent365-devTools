// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Core;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Identity.Client;

namespace Microsoft.Agents.A365.DevTools.Cli.Services;

/// <summary>
/// Provides interactive authentication to Microsoft Graph using browser authentication.
/// Uses a custom client app registration created by the user in their tenant.
/// 
/// The key difference from Azure CLI authentication:
/// - Azure CLI tokens are delegated (user acting on behalf of themselves)
/// - This service gets application-level access through user consent
/// - Supports AgentApplication.Create application permission
/// 
/// PURE C# IMPLEMENTATION - NO POWERSHELL DEPENDENCIES
/// </summary>
public sealed class InteractiveGraphAuthService
{
    private readonly ILogger _logger;
    private readonly string _clientAppId;
    private readonly Func<string, string, TokenCredential>? _credentialFactory;
    private readonly Func<Task<string?>> _loginHintResolver;
    private readonly string _graphBaseUrl;
    private readonly string _authorityHost;
    private readonly string[] _requiredScopes;
    private GraphServiceClient? _cachedClient;
    private string? _cachedTenantId;

    private static readonly string[] RequiredScopes = AuthenticationConstants.BlueprintInteractiveAuthScopes;

    public InteractiveGraphAuthService(
        ILogger logger,
        string clientAppId,
        Func<string, string, TokenCredential>? credentialFactory = null,
        Func<Task<string?>>? loginHintResolver = null,
        string? graphBaseUrl = null,
        string? authorityHost = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        if (string.IsNullOrWhiteSpace(clientAppId))
        {
            throw new ArgumentNullException(
                nameof(clientAppId),
                $"Client App ID is required. Configure clientAppId in a365.config.json. See {ConfigConstants.Agent365CliDocumentationUrl} for setup instructions.");
        }

        if (!Guid.TryParse(clientAppId, out _))
        {
            throw new ArgumentException(
                $"Client App ID must be a valid GUID format (received: {clientAppId})",
                nameof(clientAppId));
        }

        _clientAppId = clientAppId;
        _credentialFactory = credentialFactory;
        _loginHintResolver = loginHintResolver ?? ResolveAzLoginHintAsync;
        _graphBaseUrl = ConfigConstants.NormalizeGraphBaseUrl(graphBaseUrl);
        _authorityHost = ConfigConstants.NormalizeAuthorityHost(authorityHost);
        _requiredScopes = RequiredScopes
            .Select(scope => scope.Replace(
                AuthenticationConstants.MicrosoftGraphResourceUri,
                _graphBaseUrl,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    /// <summary>
    /// Gets an authenticated GraphServiceClient using interactive browser authentication.
    /// Caches the client instance to avoid repeated authentication prompts.
    ///
    /// NOTE: GraphServiceClient acquires tokens lazily (on first API call). To surface
    /// authentication failures early and ensure the "success" log is accurate, this method
    /// eagerly acquires a token before constructing the client.
    /// </summary>
    public async Task<GraphServiceClient> GetAuthenticatedGraphClientAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        // Return cached client if available for the same tenant
        if (_cachedClient != null && _cachedTenantId == tenantId)
        {
            _logger.LogDebug("Reusing cached Graph client for tenant {TenantId}",
                LogRedactionService.RedactTenantId(tenantId));
            return _cachedClient;
        }

        _logger.LogInformation("Authenticating to Microsoft Graph...");

        // Eagerly acquire a token so authentication failures are detected here rather than
        // surfacing later from inside GraphServiceClient's lazy token acquisition.
        // Resolve credential inside try/catch so factory exceptions are wrapped consistently.
        var tokenContext = new TokenRequestContext(_requiredScopes);
        TokenCredential? credential = null;
        AccessToken acquiredToken;
        try
        {
            // Resolve the current az CLI user so MSAL/WAM targets the correct identity.
            var loginHint = await _loginHintResolver();
            _logger.LogDebug(
                "Starting interactive Graph sign-in (tenant: {TenantId}, clientApp: {ClientAppId}, loginHint: {LoginHint}).",
                LogRedactionService.RedactTenantId(tenantId),
                LogRedactionService.RedactObjectId(_clientAppId),
                LogRedactionService.RedactUserIdentifier(loginHint));

            // Resolve credential: use injected factory (for tests) or default MsalBrowserCredential
            credential = _credentialFactory?.Invoke(_clientAppId, tenantId)
                ?? new MsalBrowserCredential(
                    _clientAppId,
                    tenantId,
                    redirectUri: null,
                    _logger,
                    authority: $"{_authorityHost}/{tenantId}",
                    loginHint: loginHint);

            acquiredToken = await credential.GetTokenAsync(tokenContext, cancellationToken);
        }
        catch (MsalAuthenticationFailedException ex) when (ex.Message.Contains("invalid_grant", StringComparison.Ordinal))
        {
            ThrowInsufficientPermissionsException(ex);
            throw; // Unreachable but required for compiler
        }
        catch (MsalAuthenticationFailedException ex) when (
            ex.Message.Contains("localhost", StringComparison.Ordinal) ||
            ex.Message.Contains("connection", StringComparison.Ordinal) ||
            ex.Message.Contains("redirect_uri", StringComparison.Ordinal))
        {
            _logger.LogError("Browser authentication failed due to connectivity issue: {Message}", ex.Message);
            throw new GraphApiException(
                "Browser authentication",
                $"Authentication failed due to connectivity issue: {ex.Message}. Please ensure you have network connectivity.",
                isPermissionIssue: false);
        }
        catch (Microsoft.Identity.Client.MsalServiceException ex) when (ex.ErrorCode == "access_denied")
        {
            _logger.LogDebug("Authentication was denied or cancelled by user (access_denied)");
            throw new GraphApiException(
                "Interactive browser authentication",
                "Authentication was denied or cancelled by the user",
                isPermissionIssue: false);
        }
        catch (Exception ex)
        {
            var isCanceled = ex.Message.Contains("cancel", StringComparison.OrdinalIgnoreCase);
            if (!isCanceled)
                _logger.LogError("Failed to authenticate to Microsoft Graph: {Message}", ex.Message);
            throw new GraphApiException(
                "Browser authentication",
                $"Authentication failed: {ex.Message}",
                isPermissionIssue: false);
        }

        // Token acquired successfully — log and construct the client.
        // MsalBrowserCredential caches the MSAL account, so subsequent GetTokenAsync calls
        // from GraphServiceClient will hit the silent cache without re-prompting.
        _logger.LogDebug(
            "Interactive Graph sign-in succeeded (tenant: {TenantId}, clientApp: {ClientAppId}, expiresOn: {ExpiresOn:O}).",
            LogRedactionService.RedactTenantId(tenantId),
            LogRedactionService.RedactObjectId(_clientAppId),
            acquiredToken.ExpiresOn);
        _logger.LogInformation("Successfully authenticated to Microsoft Graph!");

        var graphClient = new GraphServiceClient(credential!, _requiredScopes);
        graphClient.RequestAdapter.BaseUrl = $"{_graphBaseUrl}/{GraphApiConstants.Versions.V1}";
        _cachedClient = graphClient;
        _cachedTenantId = tenantId;

        return graphClient;
    }

    private void ThrowInsufficientPermissionsException(Exception innerException)
    {
        _logger.LogError("Authentication failed - insufficient permissions");
        throw new GraphApiException(
            "Graph authentication",
            "Insufficient permissions - you must be a Global Administrator or have all required permissions defined in AuthenticationConstants.RequiredClientAppPermissions",
            isPermissionIssue: true);
    }

    /// <summary>
    /// Resolves the current Azure CLI user UPN from 'az account show'.
    /// Used as a login hint for MSAL/WAM so the correct identity is selected
    /// instead of the default OS-level Windows account.
    /// Returns null if az CLI is unavailable or the user field is absent (non-fatal).
    /// </summary>
    internal static Task<string?> ResolveAzLoginHintAsync()
        => AzCliHelper.ResolveLoginHintAsync();
}
