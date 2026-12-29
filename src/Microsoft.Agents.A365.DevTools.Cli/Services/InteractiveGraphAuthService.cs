// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Core;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Services.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Identity.Client;
using Microsoft.Kiota.Authentication.Azure;
using Microsoft.Kiota.Http.HttpClientLibrary.Middleware;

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
public sealed class InteractiveGraphAuthService : IDisposable
{
    private readonly ILogger _logger;
    private readonly string _clientAppId;
    private readonly Func<string, string, TokenCredential>? _credentialFactory;
    private readonly Func<Task<string?>> _loginHintResolver;
    private readonly string _graphBaseUrl;
    private readonly string _authorityHost;
    private readonly string[] _requiredScopes;
    private readonly IAuthThrottleAndMonitorService? _authThrottle;
    private readonly SemaphoreSlim _clientLock = new(1, 1);
    private readonly Dictionary<string, GraphServiceClient> _cachedClients = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    private static readonly string[] RequiredScopes = AuthenticationConstants.BlueprintInteractiveAuthScopes;

    public InteractiveGraphAuthService(
        ILogger logger,
        string clientAppId,
        Func<string, string, TokenCredential>? credentialFactory = null,
        Func<Task<string?>>? loginHintResolver = null,
        string? graphBaseUrl = null,
        string? authorityHost = null,
        IAuthThrottleAndMonitorService? authThrottle = null)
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
        _authThrottle = authThrottle;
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
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Serialize cache-miss initialization so concurrent callers never race and dispose an active client.
        await _clientLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_cachedClients.TryGetValue(tenantId, out var cachedClient))
            {
                _logger.LogDebug("Reusing cached Graph client for tenant {TenantId}", tenantId);
                return cachedClient;
            }

            _logger.LogInformation("Authenticating to Microsoft Graph...");

            var tokenContext = new TokenRequestContext(_requiredScopes);
            TokenCredential? credential = null;
            try
            {
                var loginHint = await _loginHintResolver();

                credential = _credentialFactory?.Invoke(_clientAppId, tenantId)
                    ?? new MsalBrowserCredential(
                        _clientAppId,
                        tenantId,
                        redirectUri: null,
                        _logger,
                        authority: $"{_authorityHost}/{tenantId}",
                        loginHint: loginHint,
                        authThrottle: _authThrottle);

                await credential.GetTokenAsync(tokenContext, cancellationToken);
            }
            catch (RateLimitExceededException)
            {
                throw;
            }
            catch (MsalAuthenticationFailedException ex) when (ex.Message.Contains("invalid_grant", StringComparison.Ordinal))
            {
                ThrowInsufficientPermissionsException(ex);
                throw;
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

            _logger.LogInformation("Successfully authenticated to Microsoft Graph!");

            // Remove Kiota's RetryHandler so RateLimitingHttpHandler is the single owner of bounded 429/503/504 retries and timeouts.
            var graphHandlers = GraphClientFactory.CreateDefaultHandlers();
            for (int i = graphHandlers.Count - 1; i >= 0; i--)
            {
                if (graphHandlers[i] is RetryHandler)
                {
                    graphHandlers[i].Dispose();
                    graphHandlers.RemoveAt(i);
                }
            }

            graphHandlers.Add(HttpClientFactory.CreateRateLimitingHandler());

            HttpClient? httpClient = null;
            GraphServiceClient? graphClient = null;
            try
            {
                httpClient = GraphClientFactory.Create(graphHandlers);
                httpClient.Timeout = Timeout.InfiniteTimeSpan;

                var allowedHost = new Uri(_graphBaseUrl).Host;
                var authProvider = new AzureIdentityAuthenticationProvider(
                    credential!,
                    allowedHosts: [allowedHost],
                    scopes: _requiredScopes);
                var adapter = new OwnedHttpClientGraphRequestAdapter(authProvider, httpClient);
                graphClient = new GraphServiceClient(adapter, $"{_graphBaseUrl}/{GraphApiConstants.Versions.V1}");
            }
            catch
            {
                graphClient?.Dispose();
                httpClient?.Dispose();
                throw;
            }

            // Retain per-tenant clients until service disposal so switching tenants never disposes an active caller's client.
            _cachedClients[tenantId] = graphClient;

            return graphClient;
        }
        finally
        {
            if (!_disposed)
            {
                _clientLock.Release();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        foreach (var client in _cachedClients.Values)
        {
            client.Dispose();
        }
        _cachedClients.Clear();
        _clientLock.Dispose();
    }

    private sealed class OwnedHttpClientGraphRequestAdapter(
        AzureIdentityAuthenticationProvider authenticationProvider,
        HttpClient httpClient) : BaseGraphRequestAdapter(authenticationProvider, httpClient: httpClient)
    {
        private readonly HttpClient _ownedHttpClient = httpClient;
        private int _disposed;

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _ownedHttpClient.Dispose();
            }
        }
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
