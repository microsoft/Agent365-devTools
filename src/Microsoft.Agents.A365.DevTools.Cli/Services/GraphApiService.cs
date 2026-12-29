// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Services.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Microsoft.Agents.A365.DevTools.Cli.Services;

/// <summary>
/// Service for managing Microsoft Graph API permissions and registrations
/// </summary>
public class GraphApiService
{
    private readonly ILogger<GraphApiService> _logger;
    private readonly CommandExecutor _executor;
    private readonly HttpClient _httpClient;
    private readonly IMicrosoftGraphTokenProvider? _tokenProvider;
    private readonly IAuthenticationService _authService;
    private readonly RetryHelper _retryHelper;
    private string _graphBaseUrl;
    private string _authorityHost = ConfigConstants.DefaultAuthorityHost;
    private string? GraphBaseUrlOverride =>
        string.Equals(_graphBaseUrl, GraphApiConstants.BaseUrl, StringComparison.OrdinalIgnoreCase) ? null : _graphBaseUrl;
    private string? AuthorityHostOverride =>
        string.Equals(_authorityHost, ConfigConstants.DefaultAuthorityHost, StringComparison.OrdinalIgnoreCase) ? null : _authorityHost;

    // Login hint resolved once per GraphApiService instance.
    // Used to direct MSAL/WAM to the correct identity, preventing the Windows default
    // account (WAM) or a stale cached MSAL account from being used instead.
    // Resolved from az CLI if available, otherwise from the AuthenticationService token cache.
    private string? _loginHint;
    private bool _loginHintResolved;

    // Resolver delegate for the login hint.
    // Defaults to az CLI first, then AuthenticationService JWT cache as fallback.
    // Injectable via constructor so unit tests can bypass the real az process.
    private readonly Func<string?, Task<string?>> _loginHintResolver;

    // Delay before retrying a 403 from the agent registry (role propagation lag).
    // Injectable so unit tests can pass TimeSpan.Zero and avoid the real 30s wait.
    private readonly TimeSpan _agentRegistryRetryDelay;

    // Graph path for the copilot agent registrations endpoint.
    // Both RegisterAgentInstanceAsyncV2 and DeleteAgentRegistrationAsync use this path.
    private const string AgentRegistrationsPath = "/beta/copilot/agentRegistrations";

    // Maps (tenantId|appId) -> application objectId observed during display-name or appId lookups.
    private readonly ConcurrentDictionary<string, string> _resolvedAppObjectIds = new(StringComparer.OrdinalIgnoreCase);

    // Tracks (tenantId|objectId) pairs already confirmed as Entra directory object IDs.
    private readonly ConcurrentDictionary<string, byte> _knownApplicationObjectIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional custom client app ID to use for authentication with Microsoft Graph PowerShell.
    /// When set, this will be passed to Connect-MgGraph -ClientId parameter.
    /// </summary>
    public string? CustomClientAppId { get; set; }

    /// <summary>
    /// Override the Microsoft Graph base URL for sovereign / government cloud tenants.
    /// Defaults to <see cref="GraphApiConstants.BaseUrl"/> (commercial cloud).
    /// Set this after construction when the config is available (e.g. from Agent365Config.GraphBaseUrl).
    /// </summary>
    public string GraphBaseUrl
    {
        get => _graphBaseUrl;
        set => _graphBaseUrl = ConfigConstants.NormalizeGraphBaseUrl(value);
    }

    /// <summary>
    /// OAuth authority host used for token acquisition.
    /// </summary>
    public string AuthorityHost
    {
        get => _authorityHost;
        set => _authorityHost = ConfigConstants.NormalizeAuthorityHost(value);
    }

    /// <summary>
    /// Applies cloud endpoints and the custom client app from a loaded project config.
    /// </summary>
    public void ConfigureCloudEndpoints(Agent365Config config)
    {
        ArgumentNullException.ThrowIfNull(config);

        GraphBaseUrl = ConfigConstants.GetGraphBaseUrl(config.Environment, config.GraphBaseUrl);
        AuthorityHost = ConfigConstants.GetAuthorityHost(config.Environment, config.AuthorityHost);
        if (!string.IsNullOrWhiteSpace(config.ClientAppId))
            CustomClientAppId = config.ClientAppId;
    }

    // Lightweight wrapper to surface HTTP status, reason and body to callers
    public record GraphResponse
    {
        public bool IsSuccess { get; init; }
        public int StatusCode { get; init; }
        public string ReasonPhrase { get; init; } = string.Empty;
        public string Body { get; init; } = string.Empty;
        public JsonDocument? Json { get; init; }
    }

    /// <summary>
    /// Status-bearing result for a service-principal lookup. A successful result with a null
    /// <see cref="ServicePrincipalId"/> means Graph completed the query and found no match.
    /// </summary>
    public sealed record ServicePrincipalLookupResult
    {
        public bool IsSuccess { get; init; }
        public string? ServicePrincipalId { get; init; }
        public int StatusCode { get; init; }
        public string FailureReason { get; init; } = string.Empty;
    }

    /// <summary>
    /// Status-bearing result for an application lookup. A successful result with a null
    /// <see cref="ApplicationId"/> means Graph completed the query and found no match.
    /// </summary>
    public sealed record ApplicationLookupResult
    {
        public bool IsSuccess { get; init; }
        public string? ApplicationId { get; init; }
        public int StatusCode { get; init; }
        public string FailureReason { get; init; } = string.Empty;
    }

    // Allow injecting a custom HttpMessageHandler for unit testing.
    // loginHintResolver: optional override for login-hint resolution.
    // Pass () => Task.FromResult<string?>(null) in unit tests to skip login-hint resolution.
    public GraphApiService(ILogger<GraphApiService> logger, CommandExecutor executor, IAuthenticationService authService, HttpMessageHandler? handler = null, IMicrosoftGraphTokenProvider? tokenProvider = null, Func<Task<string?>>? loginHintResolver = null, string? graphBaseUrl = null, RetryHelper? retryHelper = null, TimeSpan? agentRegistryRetryDelay = null)
    {
        _logger = logger;
        _executor = executor;
        _authService = authService;
        _httpClient = handler != null ? new HttpClient(handler) : HttpClientFactory.CreateAuthenticatedClient();
        _tokenProvider = tokenProvider;
        _retryHelper = retryHelper ?? new RetryHelper(_logger);
        // Default: try az CLI first (if present), fall back to JWT cache in AuthenticationService.
        _loginHintResolver = loginHintResolver is not null
            ? _ => loginHintResolver()
            : clientId => ResolveLoginHintWithFallbackAsync(authService, clientId);
        _graphBaseUrl = ConfigConstants.NormalizeGraphBaseUrl(graphBaseUrl);
        _agentRegistryRetryDelay = agentRegistryRetryDelay ?? TimeSpan.FromSeconds(30);
    }

    // Parameterless constructor to ease test mocking/substitution frameworks which may
    // require creating proxy instances without providing constructor arguments.
    public GraphApiService()
        : this(NullLogger<GraphApiService>.Instance, new CommandExecutor(NullLogger<CommandExecutor>.Instance), new AuthenticationService(NullLogger<AuthenticationService>.Instance), null, null, null)
    {
    }

    // Convenience constructors for tests. Castle DynamicProxy (used by NSubstitute) resolves
    // constructors by exact argument count — it does not handle C# optional parameters.
    // Both forms must exist as separate constructors so Castle can proxy either call site.
    //
    // 2-arg form: used by tests that do not need loginHintResolver control.
    public GraphApiService(ILogger<GraphApiService> logger, CommandExecutor executor)
        : this(logger ?? NullLogger<GraphApiService>.Instance, executor ?? throw new ArgumentNullException(nameof(executor)), new AuthenticationService(NullLogger<AuthenticationService>.Instance), null, null, null)
    {
    }

    // 3-arg form: used by partial-mock tests that inject loginHintResolver to prevent
    // a real az account show subprocess. Pass () => Task.FromResult<string?>(null).
    public GraphApiService(ILogger<GraphApiService> logger, CommandExecutor executor, Func<Task<string?>>? loginHintResolver)
        : this(logger ?? NullLogger<GraphApiService>.Instance, executor ?? throw new ArgumentNullException(nameof(executor)), new AuthenticationService(NullLogger<AuthenticationService>.Instance), null, null, loginHintResolver)
    {
    }

    private static async Task<string?> ResolveLoginHintWithFallbackAsync(IAuthenticationService authService, string? clientId)
    {
        // Try az CLI first — most reliable when the user has run 'az login'.
        var hint = await AzCliHelper.ResolveLoginHintAsync();
        if (!string.IsNullOrWhiteSpace(hint))
            return hint;
        // Fall back to the UPN embedded in a previously cached MSAL JWT. MSAL partitions its cache
        // per client, so this must read the same app the token is acquired as (issue #500).
        return await authService.ResolveLoginHintFromCacheAsync(clientId);
    }

    /// <summary>
    /// Client app used for in-process MSAL acquisition. The Azure PowerShell client is not
    /// preauthorized for Graph delegated scopes (AADSTS65002), so the device-code path must use
    /// the Graph CLI client. Null leaves the default in place for the normal path.
    /// </summary>
    private static string? GetEffectiveGraphClientId(bool useDeviceCode) =>
        useDeviceCode ? AuthenticationConstants.GraphPowershellClientId : null;

    /// <summary>
    /// Clears the persistent MSAL token cache. Passthrough to <see cref="IAuthenticationService.ClearTokenCacheAsync"/>
    /// so callers that only hold a <see cref="GraphApiService"/> reference (e.g. <c>ClientAppValidator</c>)
    /// can invalidate after an operation that makes cached tokens stale — most commonly after adding
    /// the <c>wids</c> optional claim to the client app registration.
    /// </summary>
    public virtual async Task ClearTokenCacheAsync()
    {
        _tokenProvider?.ClearTokenCache();
        await _authService.ClearTokenCacheAsync();
    }

    /// <summary>
    /// Acquires an access token for Microsoft Graph API via MSAL (WAM on Windows,
    /// browser/device-code on macOS/Linux). Token is cached persistently by
    /// AuthenticationService — no az CLI subprocess involved.
    /// </summary>
    /// <param name="useDeviceCode">
    /// Routes interactive sign-in through the device code flow instead of the WAM broker. Passed
    /// per call rather than held on this singleton so it cannot leak into unrelated Graph calls.
    /// </param>
    public virtual async Task<string?> GetGraphAccessTokenAsync(string tenantId, bool forceRefresh = false, CancellationToken ct = default, bool useDeviceCode = false)
    {
        _logger.LogDebug("Acquiring Graph API access token for tenant {TenantId}", tenantId);
        try
        {
            var resource = GraphApiConstants.GetResource(_graphBaseUrl);
            var clientId = GetEffectiveGraphClientId(useDeviceCode);
            var loginHint = await _loginHintResolver(clientId);

            // AuthenticationService builds a fresh DeviceCodeCredential per call with no
            // AuthenticationRecord, so it re-prompts for a device code on every acquisition. The
            // token provider attempts a silent cache read first, so route device code through it.
            var token = useDeviceCode && _tokenProvider != null
                ? await _tokenProvider.GetMgGraphAccessTokenAsync(
                    tenantId, [AuthenticationConstants.UserReadScope], true, null, ct, loginHint, forceRefresh,
                    GraphBaseUrlOverride, AuthorityHostOverride)
                : await _authService.GetAccessTokenAsync(
                    resource, tenantId, forceRefresh: forceRefresh, clientId: clientId,
                    useInteractiveBrowser: !useDeviceCode, userId: loginHint, ct: ct,
                    authorityHost: AuthorityHostOverride);
            if (!string.IsNullOrWhiteSpace(token))
            {
                _logger.LogDebug("Graph API access token acquired successfully");
                return token;
            }
            _logger.LogError("Failed to acquire Graph API access token for tenant {TenantId}", tenantId);
            return null;
        }
        catch (OperationCanceledException)
        {
            // Honor cancellation — never swallow. Otherwise Ctrl+C is silently converted to
            // a "no token" result, and the caller falls through to interactive prompts or
            // misleading "not found" errors.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error acquiring Graph API access token");
            return null;
        }
    }


    /// <summary>
    /// Acquires a delegated access token for a client app so its own claims (e.g. 'scp') can be
    /// inspected directly. Returns null if no token provider is configured; other failures propagate.
    /// </summary>
    public virtual async Task<string?> GetClientAppAccessTokenAsync(
        string tenantId, string clientAppId, IEnumerable<string> scopes, CancellationToken ct = default)
    {
        if (_tokenProvider == null)
        {
            _logger.LogDebug("Cannot acquire an access token for client app {ClientAppId} — no token provider configured.", clientAppId);
            return null;
        }

        var loginHint = await ResolveLoginHintAsync();
        return await _tokenProvider.GetMgGraphAccessTokenAsync(
            tenantId,
            scopes,
            useDeviceCode: false,
            clientAppId: clientAppId,
            ct: ct,
            loginHint: loginHint,
            forceRefresh: false,
            graphBaseUrl: GraphBaseUrlOverride,
            authorityHost: AuthorityHostOverride);
    }

    private async Task<bool> EnsureGraphHeadersAsync(
        string tenantId,
        bool forceRefresh = false,
        IEnumerable<string>? scopes = null,
        CancellationToken ct = default,
        GraphAuthenticationMode authenticationMode = GraphAuthenticationMode.ResolvedClientApp,
        bool useDeviceCode = false)
    {
        // Authentication strategy:
        //
        // 1. Token provider with CustomClientAppId resolved (steady-state): route through
        //    `_tokenProvider.GetMgGraphAccessTokenAsync(..., CustomClientAppId, ...)` so the
        //    JWT carries per-app-registration optional claims (like `wids`) configured on the
        //    custom client app. Default the scope to User.Read when the caller didn't pass any
        //    (some callers pass an empty array as a "no extra scopes" signal — they still need
        //    a custom-app token, not a PowerShell well-known token).
        //
        // 2. Token provider but CustomClientAppId not yet resolved (bootstrap phase, before
        //    config is loaded): fall through to the legacy AuthenticationService path. The
        //    bootstrap config resolver uses this to look up the custom client app by display
        //    name before its ID is known. Routing through `_tokenProvider` with a null clientId
        //    would prompt PowerShell `Connect-MgGraph` and hang on user input.
        //
        // 3. No token provider (test/legacy scenarios only): same legacy fallback. Operations
        //    that need claims from the custom-app JWT (e.g. CheckDirectoryRoleAsync) must guard
        //    for both `_tokenProvider == null` and an empty `CustomClientAppId` themselves.
        //
        // 4. GraphAuthenticationMode.Ambient: the caller is diagnosing or repairing a client app.
        //    Authenticating as that app would make an underconfigured registration unable to
        //    authorize its own repair, so the resolved app and requested scopes are ignored.
        //
        // 5. GraphAuthenticationMode.McpAgentAccess: authenticate as the Graph Command Line Tools
        //    app with a fixed scope set. The custom app is deliberately not used — #409 removed
        //    DelegatedPermissionGrant.ReadWrite.All from it, and preferring it would surface a
        //    consent prompt that widens it back. The Ambient app is not preauthorized for these
        //    scopes, so its '.default' token omits them and the calls 403.
        //
        // All paths go through MSAL — no az CLI subprocess involved.

        string? token;
        bool useMcpAgentAccess = authenticationMode == GraphAuthenticationMode.McpAgentAccess;
        bool useAmbient = authenticationMode == GraphAuthenticationMode.Ambient;
        bool hasScopes = !useAmbient && !useMcpAgentAccess && scopes?.Any() == true;
        bool hasCustomApp = !useAmbient && !useMcpAgentAccess && !string.IsNullOrWhiteSpace(CustomClientAppId);

        // Dedicated branch so no other command's token acquisition is affected. The scope set is
        // fixed by the mode rather than taken from the caller, so every call in the flow shares
        // one token-provider cache entry and the whole command costs one sign-in.
        if (useMcpAgentAccess)
        {
            if (_tokenProvider == null)
            {
                _logger.LogError("Cannot acquire a Graph token for the agent-access flow — no token provider configured.");
                return false;
            }

            var mcpScopes = AuthenticationConstants.McpAgentAccessScopes;
            var mcpLoginHint = await ResolveLoginHintAsync(useDeviceCode);

            token = await _tokenProvider.GetMgGraphAccessTokenAsync(
                tenantId, mcpScopes, useDeviceCode, AuthenticationConstants.GraphPowershellClientId,
                ct, mcpLoginHint, forceRefresh, GraphBaseUrlOverride, AuthorityHostOverride);

            if (string.IsNullOrWhiteSpace(token))
            {
                _logger.LogError(ErrorMessages.AgentAccessTokenUnavailable, string.Join(", ", mcpScopes));
                return false;
            }
        }
        // Use the token provider when the caller passed explicit scopes (the call site is asking
        // for a scoped token — clientId can be null until config resolves; production callers that
        // pass scopes do so post-bootstrap) OR when CustomClientAppId is set (the only condition
        // that makes a default-scope token meaningful — without it the token would have no link to
        // the custom app's optional claims). The remaining case (no scopes AND no CustomClientAppId
        // — the bootstrap phase config-resolver lookup) falls through to the legacy path below.
        else if (_tokenProvider != null && (hasScopes || hasCustomApp))
        {
            var effectiveScopes = hasScopes ? scopes! : [AuthenticationConstants.UserReadScope];
            _logger.LogDebug(
                "Acquiring Graph token via token provider (clientId: {AppId}, scopes: {Scopes})",
                CustomClientAppId, string.Join(", ", effectiveScopes));
            var loginHint = await ResolveLoginHintAsync(useDeviceCode);
            token = await _tokenProvider.GetMgGraphAccessTokenAsync(
                tenantId, effectiveScopes, useDeviceCode, CustomClientAppId, ct, loginHint, forceRefresh,
                GraphBaseUrlOverride, AuthorityHostOverride);

            if (string.IsNullOrWhiteSpace(token))
            {
                _logger.LogError("Failed to acquire Graph token from token provider (scopes: {Scopes})",
                    string.Join(", ", effectiveScopes));
                return false;
            }

            _logger.LogDebug("Successfully acquired Graph token from token provider (cached or new)");
        }
        else if (hasScopes && _tokenProvider == null)
        {
            // Specific scopes required but no token provider — configuration issue.
            _logger.LogError("Token provider is not configured, but specific scopes are required: {Scopes}", string.Join(", ", scopes!));
            return false;
        }
        else
        {
            // Bootstrap or legacy fallback: token comes from the PowerShell well-known clientId
            // via AuthenticationService. Reached when CustomClientAppId hasn't been resolved
            // yet (initial app lookup) or when no token provider is configured (tests). Token
            // does NOT carry custom-app optional claims — callers that depend on those must
            // not reach this branch.
            token = await GetGraphAccessTokenAsync(tenantId, forceRefresh: forceRefresh, ct: ct, useDeviceCode: useDeviceCode);

            if (string.IsNullOrWhiteSpace(token))
            {
                _logger.LogError("Failed to acquire Graph token. Sign-in will be prompted on the next attempt.");
                return false;
            }
        }

        // Remove all newline characters and trim whitespace to prevent header validation errors
        token = token.ReplaceLineEndings(string.Empty).Trim();

        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        // NOTE: Do NOT add "ConsistencyLevel: eventual" header here.
        // This header is only required for advanced Graph query capabilities ($count, $search, certain $filter operations).
        // For simple queries like service principal lookups, this header is not needed and causes HTTP 400 errors.
        // See: https://learn.microsoft.com/en-us/graph/aad-advanced-queries

        return true;
    }

    /// <summary>
    /// Returns the object ID of the currently signed-in user via GET /v1.0/me.
    /// Replaces 'az ad signed-in-user show --query id -o tsv' (~30s) with a Graph HTTP call (~200ms).
    /// Returns null if the call fails (caller should fall back to az CLI).
    /// </summary>
    public virtual async Task<string?> GetCurrentUserObjectIdAsync(string tenantId, CancellationToken ct = default)
    {
        using var doc = await GraphGetAsync(tenantId, "/v1.0/me?$select=id", ct);
        if (doc == null) return null;
        return doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
    }

    /// <summary>
    /// Returns the set of delegated scope value names (e.g. "Agent365.Observability.OtelWrite")
    /// that are published by the service principal's resource app manifest.
    /// Used to filter permission grant calls to only include scopes that exist in the tenant.
    /// Returns an empty set if the call fails or the SP exposes no delegated scopes.
    /// </summary>
    public virtual async Task<HashSet<string>> GetAvailableScopeNamesAsync(
        string tenantId, string spObjectId, CancellationToken ct = default)
    {
        using var doc = await GraphGetAsync(tenantId, $"/v1.0/servicePrincipals/{spObjectId}?$select=oauth2PermissionScopes", ct);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (doc?.RootElement.TryGetProperty("oauth2PermissionScopes", out var arr) == true)
        {
            foreach (var scope in arr.EnumerateArray())
            {
                if (scope.TryGetProperty("value", out var val) && val.GetString() is string name)
                    result.Add(name);
            }
        }
        return result;
    }

    /// <summary>
    /// Checks whether a service principal with the given object ID exists in the tenant.
    /// Replaces 'az ad sp show --id {principalId}' (~30s) with a Graph HTTP call (~200ms).
    /// Used for MSI propagation polling — returns true when the SP is visible in the tenant.
    /// </summary>
    public virtual async Task<bool> ServicePrincipalExistsAsync(string tenantId, string principalId, CancellationToken ct = default)
    {
        using var doc = await GraphGetAsync(tenantId, $"/v1.0/servicePrincipals/{principalId}?$select=id", ct);
        return doc != null;
    }

    /// <summary>
    /// Executes a GET request to Microsoft Graph API.
    /// Virtual to allow mocking in unit tests using Moq.
    /// </summary>
    public virtual Task<JsonDocument?> GraphGetAsync(
        string tenantId,
        string relativePath,
        CancellationToken ct = default,
        IEnumerable<string>? scopes = null,
        bool useDeviceCode = false)
    {
        return GraphGetAsync(
            tenantId,
            relativePath,
            ct,
            scopes,
            GraphAuthenticationMode.ResolvedClientApp,
            useDeviceCode);
    }

    /// <summary>
    /// Executes a GET request to Microsoft Graph API using the selected authentication identity.
    /// </summary>
    public virtual async Task<JsonDocument?> GraphGetAsync(
        string tenantId,
        string relativePath,
        CancellationToken ct,
        IEnumerable<string>? scopes,
        GraphAuthenticationMode authenticationMode,
        bool useDeviceCode = false)
    {
        if (!await EnsureGraphHeadersAsync(
                tenantId,
                scopes: scopes,
                ct: ct,
                authenticationMode: authenticationMode,
                useDeviceCode: useDeviceCode))
            return null;
        var url = GraphApiConstants.BuildUrl(_graphBaseUrl, relativePath);
        try
        {
            using var resp = await _retryHelper.ExecuteWithRetryAsync(
                ct => _httpClient.GetAsync(url, ct), cancellationToken: ct);
            if (!resp.IsSuccessStatusCode)
            {
                var errorBody = await resp.Content.ReadAsStringAsync(ct);
                _logger.LogDebug("Graph GET {Url} failed {Code} {Reason}: {Body}",
                    url, (int)resp.StatusCode, resp.ReasonPhrase, FormatGraphErrorBody(errorBody));
                return null;
            }
            var json = await resp.Content.ReadAsStringAsync(ct);
            return JsonDocument.Parse(json);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (NetworkHelper.IsConnectionResetByProxy(ex))
                _logger.LogWarning(NetworkHelper.ConnectionResetWarning);
            else
                _logger.LogDebug(ex, "Graph GET {Url} failed with exception", url);
            return null;
        }
    }

    /// <summary>
    /// GET from Graph and always return HTTP response details (status, body, parsed JSON).
    /// Use this instead of GraphGetAsync when the caller needs to distinguish auth failures
    /// (401) from transient server errors (503, 429, network exceptions).
    /// </summary>
    public virtual async Task<GraphResponse> GraphGetWithResponseAsync(
        string tenantId,
        string relativePath,
        bool forceRefresh = false,
        IEnumerable<string>? scopes = null,
        CancellationToken ct = default,
        GraphAuthenticationMode authenticationMode = GraphAuthenticationMode.ResolvedClientApp,
        bool useDeviceCode = false)
    {
        if (!await EnsureGraphHeadersAsync(
                tenantId,
                forceRefresh: forceRefresh,
                scopes: scopes,
                ct: ct,
                authenticationMode: authenticationMode,
                useDeviceCode: useDeviceCode))
            return new GraphResponse { IsSuccess = false, StatusCode = 0, ReasonPhrase = "NoAuth", Body = "Failed to acquire token" };

        var url = GraphApiConstants.BuildUrl(_graphBaseUrl, relativePath);

        try
        {
            return await _retryHelper.ExecuteWithRetryAsync(async (token) =>
            {
                using var resp = await _httpClient.GetAsync(url, token);
                var body = await resp.Content.ReadAsStringAsync(token);

                JsonDocument? json = null;
                if (resp.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(body))
                {
                    try
                    {
                        json = JsonDocument.Parse(body);
                    }
                    catch (JsonException ex)
                    {
                        _logger.LogDebug(ex, "Graph GET {Url} returned invalid JSON", url);
                    }
                }

                if (!resp.IsSuccessStatusCode)
                    _logger.LogDebug("Graph GET {Url} failed {Code} {Reason}: {Body}",
                        url, (int)resp.StatusCode, resp.ReasonPhrase, FormatGraphErrorBody(body));

                return new GraphResponse
                {
                    IsSuccess = resp.IsSuccessStatusCode,
                    StatusCode = (int)resp.StatusCode,
                    ReasonPhrase = resp.ReasonPhrase ?? string.Empty,
                    Body = body ?? string.Empty,
                    Json = json
                };
            }, cancellationToken: ct);
        }
        // Only caller-requested cancellation propagates; an HttpClient timeout surfaces as a
        // TaskCanceledException with no cancellation requested and is a lookup failure, not a cancel.
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (NetworkHelper.IsConnectionResetByProxy(ex))
                _logger.LogWarning(NetworkHelper.ConnectionResetWarning);
            else
                _logger.LogDebug(ex, "Graph GET {Url} threw an exception", url);
            return new GraphResponse { IsSuccess = false, StatusCode = 0, ReasonPhrase = ex.Message, Body = string.Empty };
        }
    }

    public virtual async Task<JsonDocument?> GraphPostAsync(string tenantId, string relativePath, object payload, CancellationToken ct = default, IEnumerable<string>? scopes = null, bool logWarningOnFailure = true)
    {
        if (!await EnsureGraphHeadersAsync(tenantId, scopes: scopes, ct: ct)) return null;
        var url = GraphApiConstants.BuildUrl(_graphBaseUrl, relativePath);
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        try
        {
            using var resp = await _httpClient.PostAsync(url, content, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                var errorMessage = TryExtractGraphErrorMessage(body);
                if (logWarningOnFailure)
                {
                    if (errorMessage != null)
                        _logger.LogWarning("Graph POST {Url} failed: {ErrorMessage}", url, errorMessage);
                    else
                        _logger.LogWarning("Graph POST {Url} failed {Code} {Reason}", url, (int)resp.StatusCode, resp.ReasonPhrase);
                }
                else
                {
                    if (errorMessage != null)
                        _logger.LogDebug("Graph POST {Url} failed: {ErrorMessage}", url, errorMessage);
                    else
                        _logger.LogDebug("Graph POST {Url} failed {Code} {Reason}", url, (int)resp.StatusCode, resp.ReasonPhrase);
                }
                _logger.LogDebug("Graph POST response body: {Body}", body);
                return null;
            }

            return string.IsNullOrWhiteSpace(body) ? null : JsonDocument.Parse(body);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (NetworkHelper.IsConnectionResetByProxy(ex))
                _logger.LogWarning(NetworkHelper.ConnectionResetWarning);
            else
                _logger.LogDebug(ex, "Graph POST {Url} failed with exception", url);
            throw;
        }
    }

    /// <summary>
    /// POST to Graph but always return HTTP response details (status, body, parsed JSON)
    /// </summary>
    public virtual Task<GraphResponse> GraphPostWithResponseAsync(string tenantId, string relativePath, object payload, CancellationToken ct = default, IEnumerable<string>? scopes = null, bool forceRefresh = false, bool useDeviceCode = false)
        => GraphPostWithResponseCoreAsync(tenantId, relativePath, payload, ct, scopes, forceRefresh, useDeviceCode, GraphAuthenticationMode.ResolvedClientApp);

    private async Task<GraphResponse> GraphPostWithResponseCoreAsync(string tenantId, string relativePath, object payload, CancellationToken ct, IEnumerable<string>? scopes, bool forceRefresh, bool useDeviceCode, GraphAuthenticationMode authenticationMode)
    {
        if (!await EnsureGraphHeadersAsync(tenantId, forceRefresh: forceRefresh, scopes: scopes, ct: ct, authenticationMode: authenticationMode, useDeviceCode: useDeviceCode))
        {
            return new GraphResponse { IsSuccess = false, StatusCode = 0, ReasonPhrase = "NoAuth", Body = "Failed to acquire token" };
        }

        var url = GraphApiConstants.BuildUrl(_graphBaseUrl, relativePath);

        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        try
        {
            using var resp = await _httpClient.PostAsync(url, content, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            JsonDocument? json = null;
            if (!string.IsNullOrWhiteSpace(body))
            {
                try { json = JsonDocument.Parse(body); } catch { /* ignore parse errors */ }
            }

            return new GraphResponse
            {
                IsSuccess = resp.IsSuccessStatusCode,
                StatusCode = (int)resp.StatusCode,
                ReasonPhrase = resp.ReasonPhrase ?? string.Empty,
                Body = body ?? string.Empty,
                Json = json
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (NetworkHelper.IsConnectionResetByProxy(ex))
                _logger.LogWarning(NetworkHelper.ConnectionResetWarning);
            else
                _logger.LogDebug(ex, "Graph POST {Url} failed with exception", url);
            throw;
        }
    }

    /// <summary>
    /// Executes a PATCH request to Microsoft Graph API.
    /// Virtual to allow mocking in unit tests using Moq.
    /// </summary>
    public virtual Task<bool> GraphPatchAsync(
        string tenantId,
        string relativePath,
        object payload,
        CancellationToken ct = default,
        IEnumerable<string>? scopes = null,
        bool useDeviceCode = false)
    {
        return GraphPatchAsync(
            tenantId,
            relativePath,
            payload,
            ct,
            scopes,
            GraphAuthenticationMode.ResolvedClientApp,
            useDeviceCode);
    }

    /// <summary>
    /// Executes a PATCH request to Microsoft Graph API using the selected authentication identity.
    /// </summary>
    public virtual async Task<bool> GraphPatchAsync(
        string tenantId,
        string relativePath,
        object payload,
        CancellationToken ct,
        IEnumerable<string>? scopes,
        GraphAuthenticationMode authenticationMode,
        bool useDeviceCode = false)
    {
        if (!await EnsureGraphHeadersAsync(
                tenantId,
                scopes: scopes,
                ct: ct,
                authenticationMode: authenticationMode,
                useDeviceCode: useDeviceCode))
            return false;
        var url = GraphApiConstants.BuildUrl(_graphBaseUrl, relativePath);
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        try
        {
            using var request = new HttpRequestMessage(new HttpMethod("PATCH"), url) { Content = content };
            using var resp = await _httpClient.SendAsync(request, ct);

            // Many PATCH calls return 204 NoContent on success
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                var errorMessage = TryExtractGraphErrorMessage(body);
                if (errorMessage != null)
                    _logger.LogDebug("Graph PATCH {Url} failed: {ErrorMessage}", url, errorMessage);
                else
                    _logger.LogDebug("Graph PATCH {Url} failed {Code} {Reason}", url, (int)resp.StatusCode, resp.ReasonPhrase);
                _logger.LogDebug("Graph PATCH response body: {Body}", body);
            }

            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (NetworkHelper.IsConnectionResetByProxy(ex))
                _logger.LogWarning(NetworkHelper.ConnectionResetWarning);
            else
                _logger.LogDebug(ex, "Graph PATCH {Url} failed with exception", url);
            throw;
        }
    }

    /// <summary>
    /// Executes a DELETE request to Microsoft Graph API and returns full HTTP response details
    /// so callers can distinguish HTTP 404 from authorization or server failures (403/5xx).
    /// </summary>
    public virtual async Task<GraphResponse> GraphDeleteWithResponseAsync(
        string tenantId,
        string relativePath,
        CancellationToken ct = default,
        IEnumerable<string>? scopes = null,
        GraphAuthenticationMode authenticationMode = GraphAuthenticationMode.ResolvedClientApp)
    {
        if (!await EnsureGraphHeadersAsync(tenantId, scopes: scopes, ct: ct, authenticationMode: authenticationMode))
            return new GraphResponse { IsSuccess = false, StatusCode = 0, ReasonPhrase = "NoAuth", Body = "Failed to acquire token" };

        var url = GraphApiConstants.BuildUrl(_graphBaseUrl, relativePath);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Delete, url);
            using var resp = await _httpClient.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            return new GraphResponse
            {
                IsSuccess = resp.IsSuccessStatusCode,
                StatusCode = (int)resp.StatusCode,
                ReasonPhrase = resp.ReasonPhrase ?? string.Empty,
                Body = body,
                Json = null
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (NetworkHelper.IsConnectionResetByProxy(ex))
                _logger.LogWarning(NetworkHelper.ConnectionResetWarning);
            else
                _logger.LogDebug(ex, "Graph DELETE {Url} failed with exception", url);
            throw;
        }
    }

    public async Task<bool> GraphDeleteAsync(
        string tenantId,
        string relativePath,
        CancellationToken ct = default,
        bool treatNotFoundAsSuccess = true,
        IEnumerable<string>? scopes = null,
        GraphAuthenticationMode authenticationMode = GraphAuthenticationMode.ResolvedClientApp)
    {
        var resp = await GraphDeleteWithResponseAsync(tenantId, relativePath, ct, scopes, authenticationMode);
        if (resp.StatusCode == 0 && !resp.IsSuccess) return false;

        // 404 can be considered success for idempotent deletes
        if (treatNotFoundAsSuccess && resp.StatusCode == 404) return true;

        if (!resp.IsSuccess)
        {
            var url = GraphApiConstants.BuildUrl(_graphBaseUrl, relativePath);
            var errorMessage = TryExtractGraphErrorMessage(resp.Body);
            if (!string.IsNullOrWhiteSpace(errorMessage))
                _logger.LogError("Graph DELETE {Url} failed {Code}: {ErrorMessage}", url, resp.StatusCode, errorMessage);
            else
                _logger.LogError("Graph DELETE {Url} failed {Code} {Reason}: {Body}", url, resp.StatusCode, resp.ReasonPhrase, resp.Body);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Looks up a service principal by its application (client) ID.
    /// Virtual to allow mocking in unit tests using Moq.
    /// </summary>
    public virtual Task<string?> LookupServicePrincipalByAppIdAsync(
        string tenantId, string appId, CancellationToken ct = default, IEnumerable<string>? scopes = null, bool useDeviceCode = false)
        => LookupServicePrincipalByAppIdCoreAsync(tenantId, appId, ct, scopes, useDeviceCode, GraphAuthenticationMode.ResolvedClientApp);

    /// <summary>
    /// Looks up a service principal for the grant-agents-access flow, under the Graph Command Line
    /// Tools app so the token actually carries the Graph scopes the lookup needs.
    /// </summary>
    public virtual Task<string?> LookupServicePrincipalByAppIdForAgentAccessAsync(
        string tenantId, string appId, CancellationToken ct = default, bool useDeviceCode = false)
        => LookupServicePrincipalByAppIdCoreAsync(tenantId, appId, ct, scopes: null, useDeviceCode, GraphAuthenticationMode.McpAgentAccess);

    private async Task<string?> LookupServicePrincipalByAppIdCoreAsync(
        string tenantId, string appId, CancellationToken ct, IEnumerable<string>? scopes, bool useDeviceCode,
        GraphAuthenticationMode authenticationMode)
    {
        // $filter=appId eq is "Default+Advanced" per Graph docs - no ConsistencyLevel header required.
        // The token must have Application.Read.All; pass scopes to ensure MSAL token is used when needed.
        using var doc = await GraphGetAsync(
            tenantId,
            $"/v1.0/servicePrincipals?$filter=appId eq '{appId}'&$select=id",
            ct,
            scopes,
            authenticationMode,
            useDeviceCode);
        if (doc == null) return null;
        if (!doc.RootElement.TryGetProperty("value", out var value) || value.GetArrayLength() == 0) return null;
        return value[0].GetProperty("id").GetString();
    }

    /// <summary>
    /// Looks up a service principal by application ID while preserving the distinction between
    /// a successful empty result and an authentication, HTTP, network, or response-format failure.
    /// Defaults to ambient authentication because the app being probed may itself be absent.
    /// Callers validating an already-resolved app can request resolved-client authentication.
    /// </summary>
    public virtual async Task<ServicePrincipalLookupResult> LookupServicePrincipalByAppIdWithResponseAsync(
        string tenantId,
        string appId,
        CancellationToken ct = default,
        GraphAuthenticationMode authenticationMode = GraphAuthenticationMode.Ambient)
    {
        if (!Guid.TryParse(appId, out var validAppId))
        {
            return new ServicePrincipalLookupResult
            {
                IsSuccess = false,
                FailureReason = $"Invalid service-principal appId '{appId}'. Expected a GUID."
            };
        }

        var normalizedAppId = validAppId.ToString("D");
        var response = await GraphGetWithResponseAsync(
            tenantId,
            $"/v1.0/servicePrincipals?$filter=appId eq '{normalizedAppId}'&$select=id",
            scopes: authenticationMode == GraphAuthenticationMode.ResolvedClientApp
                ? [AuthenticationConstants.ApplicationReadAllScope]
                : null,
            ct: ct,
            authenticationMode: authenticationMode);
        using var responseJson = response.Json;

        if (!response.IsSuccess)
        {
            var status = response.StatusCode > 0
                ? $"HTTP {response.StatusCode} {response.ReasonPhrase}".TrimEnd()
                : response.ReasonPhrase;
            return new ServicePrincipalLookupResult
            {
                IsSuccess = false,
                StatusCode = response.StatusCode,
                FailureReason = string.IsNullOrWhiteSpace(status)
                    ? "Microsoft Graph service-principal lookup failed before a response was received."
                    : $"Microsoft Graph service-principal lookup failed: {status}."
            };
        }

        if (responseJson is null ||
            responseJson.RootElement.ValueKind != JsonValueKind.Object ||
            !responseJson.RootElement.TryGetProperty("value", out var value) ||
            value.ValueKind != JsonValueKind.Array)
        {
            return new ServicePrincipalLookupResult
            {
                IsSuccess = false,
                StatusCode = response.StatusCode,
                FailureReason = "Microsoft Graph returned an invalid service-principal lookup response."
            };
        }

        if (value.GetArrayLength() == 0)
        {
            return new ServicePrincipalLookupResult
            {
                IsSuccess = true,
                StatusCode = response.StatusCode
            };
        }

        var firstResult = value[0];
        if (firstResult.ValueKind != JsonValueKind.Object ||
            !firstResult.TryGetProperty("id", out var id) ||
            id.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(id.GetString()))
        {
            return new ServicePrincipalLookupResult
            {
                IsSuccess = false,
                StatusCode = response.StatusCode,
                FailureReason = "Microsoft Graph returned a service-principal result without a valid object ID."
            };
        }

        return new ServicePrincipalLookupResult
        {
            IsSuccess = true,
            ServicePrincipalId = id.GetString(),
            StatusCode = response.StatusCode
        };
    }

    /// <summary>
    /// Looks up a service principal's displayName by application (client) ID. Used by display-only
    /// commands (e.g. `query-entra inheritance`) to render readable names for resources that aren't
    /// in the small well-known list. Returns null when the SP is not present in the tenant or the
    /// query fails — callers should fall back to the raw GUID.
    /// </summary>
    public virtual async Task<string?> GetServicePrincipalDisplayNameByAppIdAsync(
        string tenantId, string appId, CancellationToken ct = default, IEnumerable<string>? scopes = null)
    {
        using var doc = await GraphGetAsync(
            tenantId,
            $"/v1.0/servicePrincipals?$filter=appId eq '{appId}'&$select=displayName",
            ct,
            scopes);
        if (doc == null) return null;
        if (!doc.RootElement.TryGetProperty("value", out var value) || value.GetArrayLength() == 0) return null;
        return value[0].TryGetProperty("displayName", out var dn) ? dn.GetString() : null;
    }

    /// <summary>
    /// Looks up an Entra application by appId while preserving the distinction between absence
    /// and an authentication, HTTP, network, or response-format failure.
    /// Virtual to allow mocking in unit tests.
    /// </summary>
    public virtual async Task<ApplicationLookupResult> LookupApplicationByAppIdWithResponseAsync(
        string tenantId, string appId, CancellationToken ct = default)
    {
        if (!Guid.TryParse(appId, out var validGuid))
        {
            return new ApplicationLookupResult
            {
                IsSuccess = false,
                FailureReason = $"Invalid application appId '{appId}'. Expected a GUID."
            };
        }

        var response = await GraphGetWithResponseAsync(
            tenantId,
            $"/v1.0/applications?$filter=appId eq '{validGuid:D}'&$select=appId&$top=1",
            ct: ct);
        using var responseJson = response.Json;

        if (!response.IsSuccess)
        {
            var status = response.StatusCode > 0
                ? $"HTTP {response.StatusCode} {response.ReasonPhrase}".TrimEnd()
                : response.ReasonPhrase;
            return new ApplicationLookupResult
            {
                IsSuccess = false,
                StatusCode = response.StatusCode,
                FailureReason = string.IsNullOrWhiteSpace(status)
                    ? "Microsoft Graph application lookup failed before a response was received."
                    : $"Microsoft Graph application lookup failed: {status}."
            };
        }

        if (responseJson is null ||
            responseJson.RootElement.ValueKind != JsonValueKind.Object ||
            !responseJson.RootElement.TryGetProperty("value", out var value) ||
            value.ValueKind != JsonValueKind.Array)
        {
            return new ApplicationLookupResult
            {
                IsSuccess = false,
                StatusCode = response.StatusCode,
                FailureReason = "Microsoft Graph returned an invalid application lookup response."
            };
        }

        if (value.GetArrayLength() == 0)
        {
            return new ApplicationLookupResult
            {
                IsSuccess = true,
                StatusCode = response.StatusCode
            };
        }

        var firstResult = value[0];
        if (firstResult.ValueKind != JsonValueKind.Object ||
            !firstResult.TryGetProperty("appId", out var returnedAppId) ||
            returnedAppId.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(returnedAppId.GetString()))
        {
            return new ApplicationLookupResult
            {
                IsSuccess = false,
                StatusCode = response.StatusCode,
                FailureReason = "Microsoft Graph returned an application result without a valid appId."
            };
        }

        return new ApplicationLookupResult
        {
            IsSuccess = true,
            ApplicationId = returnedAppId.GetString(),
            StatusCode = response.StatusCode
        };
    }

    /// <summary>
    /// Checks whether an Entra application with the given appId exists in the tenant.
    /// Returns false when the app is absent or the lookup is inconclusive.
    /// </summary>
    public virtual async Task<bool> ApplicationExistsByAppIdAsync(
        string tenantId, string appId, CancellationToken ct = default)
    {
        var result = await LookupApplicationByAppIdWithResponseAsync(tenantId, appId, ct);
        return result.IsSuccess && !string.IsNullOrWhiteSpace(result.ApplicationId);
    }

    /// <summary>
    /// Looks up the display name of a service principal by its application ID.
    /// Returns null if the service principal is not found.
    /// Virtual to allow substitution in unit tests using NSubstitute.
    /// </summary>
    public virtual async Task<string?> GetServicePrincipalDisplayNameAsync(
        string tenantId, string appId, CancellationToken ct = default, IEnumerable<string>? scopes = null)
    {
        // Validate GUID format to prevent OData injection
        if (!Guid.TryParse(appId, out var validGuid))
        {
            _logger.LogWarning("Invalid appId format for service principal lookup: {AppId}", appId);
            return null;
        }

        // Use validated GUID in normalized format to prevent OData injection
        using var doc = await GraphGetAsync(tenantId, $"/v1.0/servicePrincipals?$filter=appId eq '{validGuid:D}'&$select=displayName", ct, scopes);
        if (doc == null) return null;
        if (!doc.RootElement.TryGetProperty("value", out var value) || value.GetArrayLength() == 0) return null;
        if (!value[0].TryGetProperty("displayName", out var displayName)) return null;
        return displayName.GetString();
    }

    /// <summary>
    /// Identity pair returned from a Graph application query: directory object ID (<c>id</c>)
    /// and client/application ID (<c>appId</c>).
    /// </summary>
    public sealed record ApplicationIdentityMatch(string? ObjectId, string AppId);

    /// <summary>
    /// Status-bearing outcome for a unique application lookup by display name.
    /// Distinguishes an HTTP/auth failure (<see cref="IsSuccess"/>=false, no conflicts),
    /// an empty search result (<see cref="IsSuccess"/>=true, <see cref="Match"/>=null),
    /// a unique match, and an ambiguous duplicate match (<see cref="ConflictingMatches"/>.Count &gt; 1).
    /// </summary>
    public sealed record UniqueApplicationLookupResult(
        bool IsSuccess,
        ApplicationIdentityMatch? Match,
        IReadOnlyList<ApplicationIdentityMatch> ConflictingMatches,
        int StatusCode = 0,
        string? ErrorMessage = null);

    /// <summary>
    /// Outcome status for resolving an application's directory object ID (<c>id</c>) from its <c>appId</c>.
    /// </summary>
    public enum ApplicationObjectIdLookupStatus
    {
        Found,
        NotFound,
        LookupFailed
    }

    /// <summary>
    /// Status-bearing result for resolving an Entra application's directory object ID (<c>id</c>) from its <c>appId</c>.
    /// Distinguishes a confirmed missing application (<see cref="ApplicationObjectIdLookupStatus.NotFound"/>)
    /// from authorization, server, or transport errors (<see cref="ApplicationObjectIdLookupStatus.LookupFailed"/>).
    /// </summary>
    public sealed record ApplicationObjectIdLookupResult(
        ApplicationObjectIdLookupStatus Status,
        string? ObjectId = null,
        int StatusCode = 0,
        string? ErrorMessage = null);

    /// <summary>
    /// Records a known Entra directory object ID (<c>id</c>) for <paramref name="tenantId"/> so
    /// downstream delete helpers can target the object ID directly without re-querying by <c>appId</c>.
    /// </summary>
    public void RememberApplicationObjectId(string tenantId, string objectId)
    {
        if (string.IsNullOrWhiteSpace(tenantId) ||
            !CommandArgumentGuard.TryCanonicalizeGuid(objectId, out var canonicalObjectId))
        {
            return;
        }

        _knownApplicationObjectIds[MakeAppObjectIdCacheKey(tenantId, canonicalObjectId)] = 0;
    }

    /// <summary>
    /// Returns true if <paramref name="objectId"/> was previously observed or registered as a
    /// directory object ID (<c>id</c>) in <paramref name="tenantId"/>.
    /// </summary>
    public bool IsKnownApplicationObjectId(string tenantId, string objectId)
    {
        if (string.IsNullOrWhiteSpace(tenantId) ||
            !CommandArgumentGuard.TryCanonicalizeGuid(objectId, out var canonicalObjectId))
        {
            return false;
        }

        return _knownApplicationObjectIds.ContainsKey(MakeAppObjectIdCacheKey(tenantId, canonicalObjectId));
    }

    /// <summary>
    /// Returns a previously observed application object ID (<c>id</c>) for (<paramref name="tenantId"/>,
    /// <paramref name="appId"/>) from an earlier display-name or appId lookup in this process.
    /// </summary>
    public bool TryGetCachedApplicationObjectId(string tenantId, string appId, out string objectId)
    {
        objectId = string.Empty;
        if (string.IsNullOrWhiteSpace(tenantId) ||
            !CommandArgumentGuard.TryCanonicalizeGuid(appId, out var canonicalAppId))
        {
            return false;
        }

        return _resolvedAppObjectIds.TryGetValue(MakeAppObjectIdCacheKey(tenantId, canonicalAppId), out objectId!);
    }

    private static string MakeAppObjectIdCacheKey(string tenantId, string canonicalAppId)
        => $"{tenantId.Trim()}|{canonicalAppId}";

    /// <summary>
    /// Resolves an Entra application's directory object ID (<c>id</c>) from its <c>appId</c>,
    /// distinguishing <see cref="ApplicationObjectIdLookupStatus.Found"/>,
    /// <see cref="ApplicationObjectIdLookupStatus.NotFound"/>, and
    /// <see cref="ApplicationObjectIdLookupStatus.LookupFailed"/> (HTTP 403/5xx/network/auth failure).
    /// </summary>
    public virtual async Task<ApplicationObjectIdLookupResult> ResolveApplicationObjectIdByAppIdWithStatusAsync(
        string tenantId,
        string appId,
        CancellationToken ct = default)
    {
        if (!CommandArgumentGuard.TryCanonicalizeGuid(appId, out var canonicalAppId))
        {
            return new ApplicationObjectIdLookupResult(
                ApplicationObjectIdLookupStatus.LookupFailed,
                ErrorMessage: $"Invalid application ID '{appId}': must be a valid GUID.");
        }

        if (TryGetCachedApplicationObjectId(tenantId, canonicalAppId, out var cachedObjectId))
        {
            return new ApplicationObjectIdLookupResult(ApplicationObjectIdLookupStatus.Found, cachedObjectId, StatusCode: 200);
        }

        // Request Application.Read.All only after CustomClientAppId is resolved; keep ambient auth during initial discovery.
        IEnumerable<string>? lookupScopes = _tokenProvider != null && !string.IsNullOrWhiteSpace(CustomClientAppId)
            ? [AuthenticationConstants.ApplicationReadAllScope]
            : null;

        var response = await GraphGetWithResponseAsync(
            tenantId,
            $"/v1.0/applications?$filter=appId eq '{canonicalAppId}'&$select=id",
            scopes: lookupScopes,
            ct: ct);

        using var doc = response.Json;
        if (response.StatusCode == 404)
        {
            return new ApplicationObjectIdLookupResult(ApplicationObjectIdLookupStatus.NotFound, StatusCode: 404);
        }

        if (!response.IsSuccess)
        {
            var errorMessage = TryExtractGraphErrorMessage(response.Body)
                ?? (response.StatusCode > 0
                    ? $"Microsoft Graph application lookup failed with HTTP {response.StatusCode} {response.ReasonPhrase}.".TrimEnd()
                    : $"Microsoft Graph application lookup failed: {response.Body}");
            return new ApplicationObjectIdLookupResult(
                ApplicationObjectIdLookupStatus.LookupFailed,
                StatusCode: response.StatusCode,
                ErrorMessage: errorMessage);
        }

        if (doc is null ||
            !doc.RootElement.TryGetProperty("value", out var value) ||
            value.ValueKind != JsonValueKind.Array)
        {
            return new ApplicationObjectIdLookupResult(
                ApplicationObjectIdLookupStatus.LookupFailed,
                StatusCode: response.StatusCode,
                ErrorMessage: "Microsoft Graph returned an unexpected application lookup payload.");
        }

        if (value.GetArrayLength() == 0)
        {
            return new ApplicationObjectIdLookupResult(ApplicationObjectIdLookupStatus.NotFound, StatusCode: response.StatusCode);
        }

        if (value.GetArrayLength() > 1)
        {
            return new ApplicationObjectIdLookupResult(
                ApplicationObjectIdLookupStatus.LookupFailed,
                StatusCode: response.StatusCode,
                ErrorMessage: $"Multiple applications matched appId '{canonicalAppId}'.");
        }

        var rawObjectId = value[0].TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
            ? idEl.GetString()
            : null;
        if (!CommandArgumentGuard.TryCanonicalizeGuid(rawObjectId, out var canonicalObjectId))
        {
            return new ApplicationObjectIdLookupResult(
                ApplicationObjectIdLookupStatus.LookupFailed,
                StatusCode: response.StatusCode,
                ErrorMessage: $"Microsoft Graph returned a non-GUID application object ID for appId '{canonicalAppId}'.");
        }

        _resolvedAppObjectIds[MakeAppObjectIdCacheKey(tenantId, canonicalAppId)] = canonicalObjectId;
        RememberApplicationObjectId(tenantId, canonicalObjectId);
        return new ApplicationObjectIdLookupResult(ApplicationObjectIdLookupStatus.Found, canonicalObjectId, StatusCode: response.StatusCode);
    }

    /// <summary>
    /// Single-shot resolution of an Entra application's object ID (<c>id</c>) from its <c>appId</c>.
    /// Used by deletion and FIC cleanup paths that require the directory object ID rather than <c>appId</c>.
    /// </summary>
    public virtual async Task<string?> ResolveApplicationObjectIdByAppIdAsync(
        string tenantId,
        string appId,
        CancellationToken ct = default)
    {
        var result = await ResolveApplicationObjectIdByAppIdWithStatusAsync(tenantId, appId, ct);
        return result.Status == ApplicationObjectIdLookupStatus.Found ? result.ObjectId : null;
    }

    /// <summary>
    /// Finds a unique application by display name while preserving both object ID (<c>id</c>) and
    /// <c>appId</c>, and distinguishing HTTP/auth errors from empty search results and duplicate matches.
    /// </summary>
    public virtual async Task<UniqueApplicationLookupResult> FindApplicationByDisplayNameWithDetailsAsync(
        string tenantId, string displayName, CancellationToken ct = default)
    {
        if (!CommandArgumentGuard.TryValidateAndCanonicalizeDisplayName(
                displayName, out var canonicalName, out var validationError))
        {
            _logger.LogWarning("Rejected invalid application display name: {Error}", validationError);
            return new UniqueApplicationLookupResult(false, null, [], ErrorMessage: validationError);
        }

        // Request Application.Read.All only when CustomClientAppId is already resolved; retain ambient auth during initial discovery.
        IEnumerable<string>? lookupScopes = _tokenProvider != null && !string.IsNullOrWhiteSpace(CustomClientAppId)
            ? [AuthenticationConstants.ApplicationReadAllScope]
            : null;

        if (!await EnsureGraphHeadersAsync(tenantId, scopes: lookupScopes, ct: ct))
        {
            return new UniqueApplicationLookupResult(false, null, [], ErrorMessage: "Failed to acquire Microsoft Graph token.");
        }

        var encodedFilter = CommandArgumentGuard.BuildEncodedDisplayNameODataFilter(canonicalName);
        var url = GraphApiConstants.BuildUrl(_graphBaseUrl,
            $"/v1.0/applications?$filter={encodedFilter}&$select=id,appId&$count=true");

        var matches = new List<ApplicationIdentityMatch>();
        try
        {
            string? next = url;
            var visited = new HashSet<string>(StringComparer.Ordinal);

            // Paginate without $top=1 so duplicate display names are always detected.
            while (next is not null && visited.Add(next))
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, next);
                if (_httpClient.DefaultRequestHeaders.Authorization is { } auth)
                    request.Headers.Authorization = auth;
                request.Headers.TryAddWithoutValidation("ConsistencyLevel", "eventual");

                using var resp = await _httpClient.SendAsync(request, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    var statusCode = (int)resp.StatusCode;
                    _logger.LogDebug("FindApplicationByDisplayName {Name} failed {Code}", canonicalName, statusCode);
                    return new UniqueApplicationLookupResult(
                        false,
                        null,
                        [],
                        StatusCode: statusCode,
                        ErrorMessage: $"Microsoft Graph application lookup failed with HTTP {statusCode} {resp.ReasonPhrase}.");
                }

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array)
                    break;

                foreach (var app in value.EnumerateArray())
                {
                    var rawAppId = app.TryGetProperty("appId", out var appIdEl) && appIdEl.ValueKind == JsonValueKind.String
                        ? appIdEl.GetString()
                        : null;
                    if (!CommandArgumentGuard.TryCanonicalizeGuid(rawAppId, out var canonicalAppId))
                        continue;

                    var rawObjectId = app.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                        ? idEl.GetString()
                        : null;
                    var canonicalObjectId = CommandArgumentGuard.TryCanonicalizeGuid(rawObjectId, out var parsedOid)
                        ? parsedOid
                        : null;

                    matches.Add(new ApplicationIdentityMatch(canonicalObjectId, canonicalAppId));
                }

                next = doc.RootElement.TryGetProperty("@odata.nextLink", out var link) &&
                       link.ValueKind == JsonValueKind.String
                    ? link.GetString()
                    : null;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to find application by display name {Name}", canonicalName);
            return new UniqueApplicationLookupResult(false, null, [], ErrorMessage: ex.Message);
        }

        if (matches.Count == 0)
            return new UniqueApplicationLookupResult(true, null, []);

        if (matches.Count > 1)
        {
            var conflicts = matches.Select(m => m.ObjectId is not null
                ? $"{m.AppId} (objectId: {m.ObjectId})"
                : m.AppId);
            var conflictList = string.Join(", ", conflicts);
            var errorMessage = $"Multiple applications matched display name '{canonicalName}'. Conflicting IDs: {conflictList}.";
            _logger.LogError("{ErrorMessage}", errorMessage);
            return new UniqueApplicationLookupResult(false, null, matches, ErrorMessage: errorMessage);
        }

        var soleMatch = matches[0];
        if (!string.IsNullOrWhiteSpace(soleMatch.ObjectId))
        {
            _resolvedAppObjectIds[MakeAppObjectIdCacheKey(tenantId, soleMatch.AppId)] = soleMatch.ObjectId;
            RememberApplicationObjectId(tenantId, soleMatch.ObjectId);
        }

        return new UniqueApplicationLookupResult(true, soleMatch, []);
    }

    /// <summary>
    /// Finds a unique application's appId by its display name using a Graph advanced query.
    /// Throws <see cref="InvalidOperationException"/> listing all conflicting IDs if more than one
    /// application matches the display name.
    /// </summary>
    public virtual async Task<string?> FindApplicationByDisplayNameAsync(
        string tenantId, string displayName, CancellationToken ct = default)
    {
        var result = await FindApplicationByDisplayNameWithDetailsAsync(tenantId, displayName, ct);
        if (result.ConflictingMatches.Count > 1)
        {
            throw new InvalidOperationException(result.ErrorMessage);
        }

        return result.IsSuccess ? result.Match?.AppId : null;
    }

    /// <summary>
    /// Outcome of an application search by display name. Distinguishes a sign-in failure from an
    /// authorized-but-failed read so callers can report the right cause without acquiring a second
    /// token, which would prompt the user again after a cancelled sign-in (issue #500).
    /// </summary>
    /// <param name="AppIds">Matching appIds, or null when the read did not succeed.</param>
    /// <param name="SignInFailed">True when no token could be acquired for the tenant.</param>
    public sealed record ApplicationDisplayNameSearchResult(IReadOnlyList<string>? AppIds, bool SignInFailed);

    /// <summary>
    /// Finds every application whose display name matches exactly, following
    /// <c>@odata.nextLink</c> so no match is omitted. Display names are not unique in Entra, so
    /// callers that act on the result must decide what an ambiguous match means rather than
    /// silently taking the first. A null <c>AppIds</c> means the read itself failed (no token,
    /// 403, or a transport error), so callers can tell "no such application" apart from "we could
    /// not find out" instead of sending the user off to create an application that may already
    /// exist.
    /// </summary>
    public virtual Task<ApplicationDisplayNameSearchResult> TryFindApplicationAppIdsByDisplayNameAsync(
        string tenantId, string displayName, CancellationToken ct = default, bool useDeviceCode = false)
        => TryFindApplicationAppIdsByDisplayNameCoreAsync(
            tenantId, displayName, ct, useDeviceCode, GraphAuthenticationMode.ResolvedClientApp);

    /// <summary>
    /// Same as <see cref="TryFindApplicationAppIdsByDisplayNameAsync"/> but reads under the Graph
    /// Command Line Tools app, so the whole flow uses one identity and one sign-in.
    /// </summary>
    public virtual Task<ApplicationDisplayNameSearchResult> TryFindApplicationAppIdsByDisplayNameForAgentAccessAsync(
        string tenantId, string displayName, CancellationToken ct = default, bool useDeviceCode = false)
        => TryFindApplicationAppIdsByDisplayNameCoreAsync(
            tenantId, displayName, ct, useDeviceCode, GraphAuthenticationMode.McpAgentAccess);

    private async Task<ApplicationDisplayNameSearchResult> TryFindApplicationAppIdsByDisplayNameCoreAsync(
        string tenantId, string displayName, CancellationToken ct, bool useDeviceCode,
        GraphAuthenticationMode authenticationMode)
    {
        if (!CommandArgumentGuard.TryValidateAndCanonicalizeDisplayName(
                displayName, out var canonicalName, out var validationError))
        {
            _logger.LogWarning("Rejected invalid application display name: {Error}", validationError);
            return new ApplicationDisplayNameSearchResult(null, SignInFailed: false);
        }

        if (!await EnsureGraphHeadersAsync(tenantId, ct: ct, authenticationMode: authenticationMode, useDeviceCode: useDeviceCode))
            return new ApplicationDisplayNameSearchResult(null, SignInFailed: true);

        var encodedFilter = CommandArgumentGuard.BuildEncodedDisplayNameODataFilter(canonicalName);
        var url = GraphApiConstants.BuildUrl(_graphBaseUrl,
            $"/v1.0/applications?$filter={encodedFilter}&$select=appId&$count=true");

        try
        {
            var appIds = new List<string>();
            string? next = url;
            // Guards against a cycle if Graph ever echoes a nextLink back.
            var visited = new HashSet<string>(StringComparer.Ordinal);

            while (next is not null && visited.Add(next))
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, next);
                // Copy auth header set by EnsureGraphHeadersAsync onto the shared _httpClient
                if (_httpClient.DefaultRequestHeaders.Authorization is { } auth)
                    request.Headers.Authorization = auth;
                // Required for advanced query filters (displayName eq)
                request.Headers.TryAddWithoutValidation("ConsistencyLevel", "eventual");

                using var resp = await _httpClient.SendAsync(request, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogDebug("FindApplicationAppIdsByDisplayName {Name} failed {Code}", displayName, (int)resp.StatusCode);
                    return new ApplicationDisplayNameSearchResult(null, SignInFailed: false);
                }

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("value", out var value))
                    break;

                foreach (var app in value.EnumerateArray())
                {
                    if (app.TryGetProperty("appId", out var appId) && appId.GetString() is { Length: > 0 } id)
                    {
                        appIds.Add(id);
                    }
                }

                next = doc.RootElement.TryGetProperty("@odata.nextLink", out var link)
                    ? link.GetString()
                    : null;
            }

            return new ApplicationDisplayNameSearchResult(appIds, SignInFailed: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to find application by display name {Name}", displayName);
            return new ApplicationDisplayNameSearchResult(null, SignInFailed: false);
        }
    }

    /// <summary>
    /// Ensures a service principal exists for the given application ID.
    /// Creates the service principal if it doesn't already exist.
    /// Returns null if the SP could not be found or created (e.g. insufficient privileges).
    /// Virtual to allow mocking in unit tests using Moq.
    /// </summary>
    public virtual async Task<string?> EnsureServicePrincipalForAppIdAsync(
        string tenantId, string appId, CancellationToken ct = default, IEnumerable<string>? scopes = null,
        bool logWarningOnCreateFailure = true)
    {
        // Try existing
        var spId = await LookupServicePrincipalByAppIdAsync(tenantId, appId, ct, scopes);
        if (!string.IsNullOrWhiteSpace(spId)) return spId;

        // Create SP for this application (suppresses warning log when logWarningOnCreateFailure is false)
        var created = await GraphPostAsync(tenantId, "/v1.0/servicePrincipals", new { appId }, ct, scopes,
            logWarningOnFailure: logWarningOnCreateFailure);
        if (created == null || !created.RootElement.TryGetProperty("id", out var idProp))
            return null;

        return idProp.GetString();
    }

    /// <summary>
    /// Creates a new Entra app registration (public client) and its service principal for the CLI client app.
    /// Used by setup requirements when the well-known CLI client app is not found in a new tenant.
    /// Returns (appId, spObjectId), or (null, null) on failure.
    /// </summary>
    public virtual async Task<(string? appId, string? spId)> CreateCliClientAppAsync(
        string tenantId, string displayName, CancellationToken ct = default)
    {
        // 'wids' on accessToken is REQUIRED — without it, IsCurrentUserAdminAsync cannot detect
        // Global Administrator role and the orchestrator's AllPrincipals grant phase is silently
        // skipped. Set it at creation time so newly-provisioned apps don't hit the bug.
        var body = new
        {
            displayName,
            signInAudience = "AzureADMyOrg",
            isFallbackPublicClient = true,
            publicClient = new { redirectUris = AuthenticationConstants.RequiredRedirectUris },
            optionalClaims = new
            {
                accessToken = new[]
                {
                    new { name = "wids", essential = false, additionalProperties = Array.Empty<string>() }
                },
                idToken = Array.Empty<object>(),
                saml2Token = Array.Empty<object>()
            }
        };

        using var appDoc = await GraphPostAsync(tenantId, "/v1.0/applications", body, ct);
        if (appDoc == null
            || !appDoc.RootElement.TryGetProperty("appId", out var appIdProp)
            || !appDoc.RootElement.TryGetProperty("id", out var objIdProp))
        {
            _logger.LogError("Failed to create app registration in tenant {TenantId}.", tenantId);
            return (null, null);
        }

        var appId = appIdProp.GetString();
        var objectId = objIdProp.GetString();
        if (string.IsNullOrWhiteSpace(appId)) return (null, null);

        // Patch in the WAM broker redirect URI — requires the appId to be known first.
        if (!string.IsNullOrWhiteSpace(objectId))
        {
            var allUris = AuthenticationConstants.GetRequiredRedirectUris(appId);
            var redirectUrisPatched = await GraphPatchAsync(tenantId, $"/v1.0/applications/{objectId}",
                new { publicClient = new { redirectUris = allUris } }, ct);
            if (!redirectUrisPatched)
                _logger.LogError(
                    "App created ({AppId}) in tenant {TenantId}, but patching redirect URIs failed for application object {ObjectId}. " +
                    "The app registration may be missing required redirect URIs and authentication may fail until they are added.",
                    appId, tenantId, objectId);
        }

        var spId = await EnsureServicePrincipalForAppIdAsync(tenantId, appId, ct);
        if (string.IsNullOrWhiteSpace(spId))
            _logger.LogWarning("App created ({AppId}) but service principal creation failed — admin consent may fail until the SP exists.", appId);

        return (appId, spId);
    }

    public virtual async Task<bool> CreateOrUpdateOauth2PermissionGrantAsync(
        string tenantId,
        string clientSpObjectId,
        string resourceSpObjectId,
        IEnumerable<string> scopes,
        CancellationToken ct = default,
        IEnumerable<string>? permissionGrantScopes = null,
        bool requireMatchingConsentType = false,
        bool useDeviceCode = false,
        bool abortWhenLookupFails = false)
    {
        var (success, _, _) = await CreateOrUpdateOauth2PermissionGrantCoreAsync(
            tenantId,
            clientSpObjectId,
            resourceSpObjectId,
            principalId: null,
            consentType: "AllPrincipals",
            scopes,
            ct,
            permissionGrantScopes,
            requireMatchingConsentType,
            useDeviceCode,
            abortWhenLookupFails,
            GraphAuthenticationMode.ResolvedClientApp);
        return success;
    }

    /// <summary>
    /// Creates or updates the AllPrincipals grant for the grant-agents-access flow, under the Graph
    /// Command Line Tools app. The preflight read and the write must use the same identity, or the
    /// read alone 403s.
    /// </summary>
    public virtual async Task<bool> CreateOrUpdateOauth2PermissionGrantForAgentAccessAsync(
        string tenantId,
        string clientSpObjectId,
        string resourceSpObjectId,
        IEnumerable<string> scopes,
        CancellationToken ct = default,
        bool requireMatchingConsentType = false,
        bool useDeviceCode = false,
        bool abortWhenLookupFails = false)
    {
        var (success, _, _) = await CreateOrUpdateOauth2PermissionGrantCoreAsync(
            tenantId,
            clientSpObjectId,
            resourceSpObjectId,
            principalId: null,
            consentType: "AllPrincipals",
            scopes,
            ct,
            // The mode fixes the scope set, so caller scopes would only fragment the token cache.
            permissionGrantScopes: null,
            requireMatchingConsentType,
            useDeviceCode,
            abortWhenLookupFails,
            GraphAuthenticationMode.McpAgentAccess);
        return success;
    }

    /// <summary>
    /// Variant of <see cref="CreateOrUpdateOauth2PermissionGrantAsync"/> that exposes the last
    /// Graph HTTP status code and the parsed error code from the response body. Callers that
    /// need to branch on the failure reason (for example, to distinguish admin-consent-required
    /// 403 from other failures) should use this overload instead of relying on the substring
    /// content of the wrapping exception.
    /// </summary>
    public virtual async Task<(bool Success, int StatusCode, string? ErrorCode)> CreateOrUpdateOauth2PermissionGrantWithDetailsAsync(
        string tenantId,
        string clientSpObjectId,
        string resourceSpObjectId,
        IEnumerable<string> scopes,
        CancellationToken ct = default,
        IEnumerable<string>? permissionGrantScopes = null)
    {
        return await CreateOrUpdateOauth2PermissionGrantCoreAsync(
            tenantId,
            clientSpObjectId,
            resourceSpObjectId,
            principalId: null,
            consentType: "AllPrincipals",
            scopes,
            ct,
            permissionGrantScopes);
    }

    /// <summary>
    /// Creates or updates an oauth2PermissionGrant with consentType=Principal, scoped to a
    /// specific principal (service principal). This is used when admin consent has not been
    /// granted on the blueprint, so permissions must be granted directly to the agent identity.
    /// </summary>
    /// <param name="tenantId">Azure AD tenant ID</param>
    /// <param name="clientSpObjectId">Object ID of the client service principal (agent identity)</param>
    /// <param name="resourceSpObjectId">Object ID of the resource service principal (e.g. Microsoft Graph)</param>
    /// <param name="principalId">Object ID of the principal (the agent identity SP) to scope the grant to</param>
    /// <param name="scopes">Scopes to grant</param>
    /// <param name="ct">Cancellation token</param>
    /// <param name="permissionGrantScopes">Optional MSAL scopes for token acquisition</param>
    /// <returns>True on success</returns>
    public async Task<bool> CreatePrincipalOauth2PermissionGrantAsync(
        string tenantId,
        string clientSpObjectId,
        string resourceSpObjectId,
        string principalId,
        IEnumerable<string> scopes,
        CancellationToken ct = default,
        IEnumerable<string>? permissionGrantScopes = null)
    {
        var (success, _, _) = await CreateOrUpdateOauth2PermissionGrantCoreAsync(
            tenantId,
            clientSpObjectId,
            resourceSpObjectId,
            principalId,
            consentType: "Principal",
            scopes,
            ct,
            permissionGrantScopes);
        return success;
    }

    /// <summary>
    /// Shared implementation for creating or updating an oauth2PermissionGrant.
    /// Both AllPrincipals (tenant-wide) and Principal (scoped) consent types use the same
    /// query → create-or-merge flow. The only differences are the OData filter, the payload
    /// shape (Principal includes principalId), and the in-code matching for Principal grants.
    /// </summary>
    /// <param name="authenticationMode">
    /// Must match the identity the caller used to decide the grant is needed. A preflight read
    /// under one identity and a grant under another produces a 403 on the read path alone.
    /// </param>
    private async Task<(bool Success, int StatusCode, string? ErrorCode)> CreateOrUpdateOauth2PermissionGrantCoreAsync(
        string tenantId,
        string clientSpObjectId,
        string resourceSpObjectId,
        string? principalId,
        string consentType,
        IEnumerable<string> scopes,
        CancellationToken ct,
        IEnumerable<string>? permissionGrantScopes,
        bool requireMatchingConsentType = false,
        bool useDeviceCode = false,
        bool abortWhenLookupFails = false,
        GraphAuthenticationMode authenticationMode = GraphAuthenticationMode.ResolvedClientApp)
    {
        int lastStatusCode = 0;
        string? lastErrorCode = null;
        var desiredScopeString = string.Join(' ', scopes);
        var isPrincipal = string.Equals(consentType, "Principal", StringComparison.OrdinalIgnoreCase);

        // Read existing — extract string values immediately so JsonDocument can be disposed.
        // AllPrincipals grants can filter by clientId+resourceId server-side.
        // Principal grants must filter by clientId only, then match resourceId/consentType/principalId in code
        // because the Graph API oauth2PermissionGrants endpoint has limited $filter support.
        string? existingId = null;
        string existingScopes = "";

        var existingFilter = principalId is not null
            ? $"clientId eq '{clientSpObjectId}' and resourceId eq '{resourceSpObjectId}' and consentType eq 'Principal' and principalId eq '{principalId}'"
            : requireMatchingConsentType
                ? $"clientId eq '{clientSpObjectId}' and resourceId eq '{resourceSpObjectId}' and consentType eq 'AllPrincipals'"
                : $"clientId eq '{clientSpObjectId}' and resourceId eq '{resourceSpObjectId}'";

        using (var listDoc = await GraphGetAsync(
            tenantId,
            $"/v1.0/oauth2PermissionGrants?$filter={existingFilter}",
            ct,
            permissionGrantScopes,
            authenticationMode,
            useDeviceCode))
        {
            if (listDoc is null && abortWhenLookupFails)
            {
                // A failed read is not "no grant". Creating from unknown state can return
                // "Permission entry already exists", which the POST path below reports as
                // success even though the desired scope was never merged (issue #500).
                _logger.LogError(
                    "Could not read the existing permission grants for client {ClientSpId} on resource {ResourceSpId}. " +
                    "No grant was attempted because the current state is unknown.",
                    clientSpObjectId, resourceSpObjectId);
                return (false, 0, null);
            }

            if (listDoc?.RootElement.TryGetProperty("value", out var arr) == true)
            {
                if (isPrincipal)
                {
                    // Principal grants: match resourceId, consentType, and principalId in code.
                    foreach (var grant in arr.EnumerateArray())
                    {
                        var grantResourceId = grant.TryGetProperty("resourceId", out var rid) ? rid.GetString() : null;
                        var grantConsentType = grant.TryGetProperty("consentType", out var ctp) ? ctp.GetString() : null;
                        var grantPrincipalId = grant.TryGetProperty("principalId", out var pid) ? pid.GetString() : null;

                        if (string.Equals(grantResourceId, resourceSpObjectId, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(grantConsentType, "Principal", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(grantPrincipalId, principalId, StringComparison.OrdinalIgnoreCase))
                        {
                            existingId = grant.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                            existingScopes = grant.TryGetProperty("scope", out var scopeProp) ? scopeProp.GetString() ?? "" : "";
                            break;
                        }
                    }
                }
                else if (arr.GetArrayLength() > 0)
                {
                    // AllPrincipals grants: the server-side filter is precise enough.
                    foreach (var grant in arr.EnumerateArray())
                    {
                        // Opt-in re-check so a Principal row is never patched in place of the
                        // tenant-wide grant being requested (issue #500). Off by default because
                        // changing it for the setup path is a separate behavior change.
                        if (requireMatchingConsentType)
                        {
                            var grantConsentType = grant.TryGetProperty("consentType", out var ctp) ? ctp.GetString() : null;
                            if (!string.Equals(grantConsentType, "AllPrincipals", StringComparison.OrdinalIgnoreCase))
                                continue;
                        }

                        existingId = grant.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                        existingScopes = grant.TryGetProperty("scope", out var scopeProp) ? scopeProp.GetString() ?? "" : "";
                        break;
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(existingId))
        {
            // Principal grants can be created by the developer for their own account.
            // AllPrincipals (tenant-wide) grants require Global Administrator.
            object payload = principalId is not null
                ? new { clientId = clientSpObjectId, consentType = "Principal", principalId, resourceId = resourceSpObjectId, scope = desiredScopeString }
                : new { clientId = clientSpObjectId, consentType = "AllPrincipals", resourceId = resourceSpObjectId, scope = desiredScopeString };

            _logger.LogDebug("Graph POST /v1.0/oauth2PermissionGrants ({ConsentType}) body: {Body}", consentType, JsonSerializer.Serialize(payload));

            // A freshly-created service principal may not yet be visible to the
            // oauth2PermissionGrants replica (Directory_ObjectNotFound). Retry with
            // exponential back-off so the command is self-healing without user intervention.
            const int maxRetries = 8;
            const int baseDelaySeconds = 5;
            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                var grantResponse = await GraphPostWithResponseCoreAsync(tenantId, "/v1.0/oauth2PermissionGrants", payload, ct, permissionGrantScopes, forceRefresh: false, useDeviceCode, authenticationMode);
                // Dispose the error JSON immediately — only IsSuccess and Body are needed below.
                grantResponse.Json?.Dispose();
                lastStatusCode = grantResponse.StatusCode;
                lastErrorCode = TryExtractGraphErrorCode(grantResponse.Body);

                if (grantResponse.IsSuccess)
                    return (true, grantResponse.StatusCode, null);

                // "Permission entry already exists" means the grant is already in place — treat as success.
                if (grantResponse.Body.Contains("Permission entry already exists", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogDebug(
                        "OAuth2 permission grant already exists for resource {ResourceSpId} — treating as success (idempotent).",
                        resourceSpObjectId);
                    return (true, grantResponse.StatusCode, null);
                }

                if (!grantResponse.Body.Contains("Directory_ObjectNotFound", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning(
                        "OAuth2 permission grant failed (non-transient) for resource {ResourceSpId} with scopes [{Scopes}]. Graph response: {Body}",
                        resourceSpObjectId, desiredScopeString, grantResponse.Body);
                    return (false, grantResponse.StatusCode, lastErrorCode); // non-transient error, do not retry
                }

                if (attempt < maxRetries - 1)
                {
                    var delaySecs = (int)Math.Min(baseDelaySeconds * Math.Pow(2, attempt), 60);
                    _logger.LogDebug(
                        "Service principal not yet replicated to grants endpoint — retrying in {Delay}s (attempt {Attempt}/{Max})...",
                        delaySecs, attempt + 1, maxRetries);
                    await Task.Delay(TimeSpan.FromSeconds(delaySecs), ct);
                }
            }

            _logger.LogWarning(
                "OAuth2 permission grant ({ConsentType}) failed after {MaxRetries} retries — service principal may still be propagating. " +
                "Re-run the command to retry.",
                consentType, maxRetries);
            return (false, lastStatusCode, lastErrorCode);
        }

        // Merge scopes if needed
        var currentSet = new HashSet<string>(existingScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
        var desiredSet = new HashSet<string>(desiredScopeString.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

        if (desiredSet.IsSubsetOf(currentSet)) return (true, 0, null);

        currentSet.UnionWith(desiredSet);
        var merged = string.Join(' ', currentSet);

        var patchOk = await GraphPatchAsync(tenantId, $"/v1.0/oauth2PermissionGrants/{existingId}", new { scope = merged }, ct, permissionGrantScopes, authenticationMode, useDeviceCode);
        return (patchOk, 0, null);
    }

    /// <summary>
    /// Retrieves the oauth2PermissionGrants (admin consent) for a given service principal.
    /// Used to check whether admin consent has been granted on the blueprint.
    /// </summary>
    /// <param name="tenantId">Azure AD tenant ID</param>
    /// <param name="clientSpObjectId">Object ID of the service principal to check grants for</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>List of grants with their scope strings and consent types.</returns>
    /// <exception cref="InvalidOperationException">
    /// Microsoft Graph could not return a valid permission-grants response.
    /// </exception>
    public virtual async Task<List<(string resourceId, string scope, string consentType)>> GetOauth2PermissionGrantsAsync(
        string tenantId,
        string clientSpObjectId,
        CancellationToken ct = default)
        => await TryGetOauth2PermissionGrantsAsync(tenantId, clientSpObjectId, ct) ?? [];

    /// <summary>
    /// Same as <see cref="GetOauth2PermissionGrantsAsync"/> but returns null when the read itself
    /// failed, so callers that decide whether a permission is missing can tell "no grants" apart
    /// from "we could not find out".
    /// </summary>
    public virtual Task<List<(string resourceId, string scope, string consentType)>?> TryGetOauth2PermissionGrantsAsync(
        string tenantId,
        string clientSpObjectId,
        CancellationToken ct = default,
        bool useDeviceCode = false)
        => TryGetOauth2PermissionGrantsCoreAsync(tenantId, clientSpObjectId, ct, useDeviceCode, GraphAuthenticationMode.Ambient);

    /// <summary>
    /// Same as <see cref="TryGetOauth2PermissionGrantsAsync"/> but reads under the Graph Command
    /// Line Tools app, so the preflight read and the subsequent grant use one identity.
    /// </summary>
    public virtual Task<List<(string resourceId, string scope, string consentType)>?> TryGetOauth2PermissionGrantsForAgentAccessAsync(
        string tenantId,
        string clientSpObjectId,
        CancellationToken ct = default,
        bool useDeviceCode = false)
        => TryGetOauth2PermissionGrantsCoreAsync(tenantId, clientSpObjectId, ct, useDeviceCode, GraphAuthenticationMode.McpAgentAccess);

    private async Task<List<(string resourceId, string scope, string consentType)>?> TryGetOauth2PermissionGrantsCoreAsync(
        string tenantId,
        string clientSpObjectId,
        CancellationToken ct,
        bool useDeviceCode,
        GraphAuthenticationMode authenticationMode)
    {
        var grants = new List<(string resourceId, string scope, string consentType)>();

        var response = await GraphGetWithResponseAsync(
            tenantId,
            $"/v1.0/oauth2PermissionGrants?$filter=clientId eq '{clientSpObjectId}'",
            ct: ct,
            authenticationMode: authenticationMode,
            useDeviceCode: useDeviceCode);
        using var doc = response.Json;

        if (!response.IsSuccess)
        {
            var status = response.StatusCode > 0
                ? $"HTTP {response.StatusCode} {response.ReasonPhrase}".TrimEnd()
                : response.ReasonPhrase;
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(status)
                    ? $"Microsoft Graph could not read OAuth2 permission grants for service principal '{clientSpObjectId}'."
                    : $"Microsoft Graph could not read OAuth2 permission grants for service principal '{clientSpObjectId}': {status}.");
        }

        if (doc is null ||
            doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("value", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException(
                $"Microsoft Graph returned an invalid OAuth2 permission grants response for service principal '{clientSpObjectId}'.");
        }

        foreach (var grant in arr.EnumerateArray())
        {
            if (grant.ValueKind != JsonValueKind.Object ||
                !grant.TryGetProperty("resourceId", out var rid) ||
                rid.ValueKind != JsonValueKind.String ||
                !grant.TryGetProperty("scope", out var scopeElement) ||
                scopeElement.ValueKind != JsonValueKind.String ||
                !grant.TryGetProperty("consentType", out var consentTypeElement) ||
                consentTypeElement.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(consentTypeElement.GetString()))
            {
                throw new InvalidOperationException(
                    $"Microsoft Graph returned an invalid OAuth2 permission grant for service principal '{clientSpObjectId}'.");
            }

            var resourceId = rid.GetString()!;
            if (!Guid.TryParse(resourceId, out _))
            {
                throw new InvalidOperationException(
                    $"Microsoft Graph returned an invalid OAuth2 permission grant for service principal '{clientSpObjectId}'.");
            }

            var scope = scopeElement.GetString()!;
            var consentType = consentTypeElement.GetString()!;
            grants.Add((resourceId, scope, consentType));
        }

        return grants;
    }

    /// <summary>
    /// Checks if a user is an owner of an application (read-only validation).
    /// Does not attempt to add the user as owner, only verifies ownership.
    /// </summary>
    /// <param name="tenantId">The tenant ID</param>
    /// <param name="applicationObjectId">The application object ID (not the client/app ID)</param>
    /// <param name="userObjectId">The user's object ID to check. If null, uses the current authenticated user.</param>
    /// <param name="ct">Cancellation token</param>
    /// <param name="scopes">OAuth2 scopes for elevated permissions (e.g., Application.ReadWrite.All, Directory.ReadWrite.All)</param>
    /// <returns>true if confirmed owner, false if confirmed non-owner, null if indeterminate (token failure or Graph error)</returns>
    public virtual async Task<bool?> IsApplicationOwnerAsync(
        string tenantId,
        string applicationObjectId,
        string? userObjectId = null,
        CancellationToken ct = default,
        IEnumerable<string>? scopes = null)
    {
        try
        {
            // Get current user's object ID if not provided
            if (string.IsNullOrWhiteSpace(userObjectId))
            {
                if (!await EnsureGraphHeadersAsync(tenantId, scopes: scopes, ct: ct))
                {
                    _logger.LogWarning("Could not acquire Graph token to check application owner");
                    return null;
                }

                using var meRequest = new HttpRequestMessage(HttpMethod.Get,
                    $"{_graphBaseUrl}/v1.0/me?$select=id");
                meRequest.Headers.Authorization = _httpClient.DefaultRequestHeaders.Authorization;

                using var meResponse = await _httpClient.SendAsync(meRequest, ct);
                if (!meResponse.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Could not retrieve current user's ID: {Status}", meResponse.StatusCode);
                    return null;
                }

                var meJson = await meResponse.Content.ReadAsStringAsync(ct);
                using var meDoc = JsonDocument.Parse(meJson);

                if (!meDoc.RootElement.TryGetProperty("id", out var idElement))
                {
                    _logger.LogWarning("Could not extract user ID from Graph response");
                    return null;
                }

                userObjectId = idElement.GetString();
            }

            if (string.IsNullOrWhiteSpace(userObjectId))
            {
                _logger.LogWarning("User object ID is empty, cannot check owner");
                return null;
            }

            // Check if user is an owner
            if (!CommandArgumentGuard.TryNormalizeEncodedGuid(applicationObjectId, out var encodedObjectId))
            {
                _logger.LogWarning("Rejected non-GUID application objectId for ownership check: {AppObjectId}", applicationObjectId);
                return null;
            }

            _logger.LogDebug("Checking if user {UserId} is an owner of application {AppObjectId}", userObjectId, encodedObjectId);

            using var ownersDoc = await GraphGetAsync(tenantId, $"/v1.0/applications/{encodedObjectId}/owners?$select=id", ct, scopes);
            if (ownersDoc != null && ownersDoc.RootElement.TryGetProperty("value", out var ownersArray))
            {
                var isOwner = ownersArray.EnumerateArray()
                    .Where(owner => owner.TryGetProperty("id", out var ownerId))
                    .Any(owner => string.Equals(owner.GetProperty("id").GetString(), userObjectId, StringComparison.OrdinalIgnoreCase));

                return isOwner;
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error checking if user is owner of application: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Checks whether the currently signed-in user is an owner of the application identified by
    /// <paramref name="applicationAppId"/> (client/app ID). Returns true if confirmed owner,
    /// false if confirmed non-owner, or null if ownership could not be determined.
    /// </summary>
    public virtual async Task<bool?> IsApplicationOwnerByAppIdAsync(
        string tenantId,
        string applicationAppId,
        CancellationToken ct = default,
        IEnumerable<string>? scopes = null)
    {
        if (!CommandArgumentGuard.TryCanonicalizeGuid(applicationAppId, out var canonicalAppId))
        {
            _logger.LogWarning("Rejected non-GUID application appId for ownership check: {AppId}", applicationAppId);
            return null;
        }

        var effectiveScopes = scopes ?? (_tokenProvider != null && !string.IsNullOrWhiteSpace(CustomClientAppId)
            ? [AuthenticationConstants.ApplicationReadAllScope, AuthenticationConstants.UserReadScope]
            : null);

        using var appDoc = await GraphGetAsync(
            tenantId,
            $"/v1.0/applications?$filter=appId eq '{canonicalAppId}'&$select=id",
            ct,
            effectiveScopes);

        if (appDoc == null ||
            !appDoc.RootElement.TryGetProperty("value", out var value) ||
            value.ValueKind != JsonValueKind.Array ||
            value.GetArrayLength() == 0)
        {
            return null;
        }

        if (value.GetArrayLength() > 1)
        {
            _logger.LogWarning("Multiple applications returned for appId {AppId} during ownership check.", canonicalAppId);
            return null;
        }

        var objectId = value[0].TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
            ? idEl.GetString()
            : null;
        if (!CommandArgumentGuard.TryCanonicalizeGuid(objectId, out var canonicalObjectId))
            return null;

        return await IsApplicationOwnerAsync(tenantId, canonicalObjectId, userObjectId: null, ct: ct, scopes: effectiveScopes);
    }

    /// <summary>
    /// Checks whether the currently signed-in user holds the Global Administrator role,
    /// which is required to grant tenant-wide admin consent interactively.
    /// Role detection is performed by decoding the <c>wids</c> claim from the MSAL access token
    /// (see <see cref="CheckDirectoryRoleAsync"/>), so this does not call Graph and works without
    /// any directory-read scope. Returns <see cref="Models.RoleCheckResult.Unknown"/> (non-blocking)
    /// when the claim is absent or token acquisition fails.
    /// </summary>
    public virtual async Task<Models.RoleCheckResult> IsCurrentUserAdminAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        return await CheckDirectoryRoleAsync(tenantId, AuthenticationConstants.GlobalAdminRoleTemplateId, ct);
    }

    /// <summary>
    /// Checks whether the currently signed-in user holds the Agent ID Administrator role,
    /// which is required to create or update inheritable permissions on agent blueprints.
    /// Role detection is performed by decoding the <c>wids</c> claim from the MSAL access token
    /// (see <see cref="CheckDirectoryRoleAsync"/>), so this does not call Graph and works without
    /// any directory-read scope. Returns <see cref="Models.RoleCheckResult.Unknown"/> (non-blocking)
    /// when the claim is absent or token acquisition fails.
    /// </summary>
    public virtual async Task<Models.RoleCheckResult> IsCurrentUserAgentIdAdminAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        return await CheckDirectoryRoleAsync(tenantId, AuthenticationConstants.AgentIdAdminRoleTemplateId, ct);
    }

    /// <summary>
    /// Returns <see cref="Models.RoleCheckResult.HasRole"/> if the role is confirmed active,
    /// <see cref="Models.RoleCheckResult.DoesNotHaveRole"/> if confirmed absent, or
    /// <see cref="Models.RoleCheckResult.Unknown"/> if the check could not be completed — in
    /// which case the caller should attempt the operation anyway and let the API surface the
    /// real error.
    ///
    /// Implementation decodes the <c>wids</c> claim from the MSAL access token (no Graph call).
    /// <c>wids</c> is a JWT array of role template GUIDs for the directly-assigned directory roles
    /// the user holds. The optional claim must be configured on the app registration's access
    /// token; when absent we return <see cref="Models.RoleCheckResult.Unknown"/>.
    ///
    /// Limitations:
    ///   - Only directly-assigned roles appear in <c>wids</c>. Roles assigned via Entra
    ///     role-assignable groups are NOT reflected and will return DoesNotHaveRole.
    ///   - PIM-eligible-but-not-activated assignments are not active and are correctly excluded.
    ///     PIM-active assignments do appear in <c>wids</c>.
    /// </summary>
    private async Task<Models.RoleCheckResult> CheckDirectoryRoleAsync(string tenantId, string roleTemplateId, CancellationToken ct)
    {
        // Decode the wids claim from the MSAL access token instead of calling Graph.
        // wids contains role template GUIDs for directory roles the user directly holds.
        // Limitation: group-based role assignments are not reflected in wids.
        // If wids is absent (optional claim not configured on the app registration),
        // we return Unknown and the caller proceeds without role validation.
        try
        {
            // CRITICAL: token MUST be issued for the custom client app (CustomClientAppId),
            // not the PowerShell well-known clientId that GetGraphAccessTokenAsync would use.
            // The `wids` optional claim is configured per-app-registration on the access token —
            // the custom client app has it (see custom-client-app-registration.md, Step 5);
            // the PowerShell well-known app does not. A token from the PowerShell app would never
            // include `wids`, and this method would always return Unknown, which would in turn
            // cause BatchPermissionsOrchestrator to treat real Global Admins as non-admins.
            //
            // We request User.Read here purely to satisfy the token request — the scopes grant
            // is irrelevant for the role check; the claim set on the issued token is what matters.
            if (_tokenProvider == null)
            {
                _logger.LogDebug("Role check skipped — no token provider configured (cannot acquire a custom-app token that would carry wids).");
                return Models.RoleCheckResult.Unknown;
            }
            // We don't guard on CustomClientAppId being null here. Production callers
            // (BatchPermissionsOrchestrator, BlueprintSubcommand, SetupHelpers) all invoke role
            // checks AFTER the bootstrap phase has resolved CustomClientAppId. Tests pass the
            // token provider directly and don't always set CustomClientAppId — that's fine
            // because the mocked provider returns a hand-crafted JWT regardless of clientId.
            var loginHint = await ResolveLoginHintAsync();
            var token = await _tokenProvider.GetMgGraphAccessTokenAsync(
                tenantId,
                [AuthenticationConstants.UserReadScope],
                useDeviceCode: false,
                clientAppId: CustomClientAppId,
                ct: ct,
                loginHint: loginHint,
                forceRefresh: false, graphBaseUrl: GraphBaseUrlOverride, authorityHost: AuthorityHostOverride);
            if (string.IsNullOrWhiteSpace(token))
                return Models.RoleCheckResult.Unknown;

            var parts = token.Split('.');
            if (parts.Length < 2)
                return Models.RoleCheckResult.Unknown;

            var payload = parts[1];
            payload = payload.Replace('-', '+').Replace('_', '/');
            payload = (payload.Length % 4) switch
            {
                2 => payload + "==",
                3 => payload + "=",
                _ => payload
            };

            var json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload));
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("wids", out var wids))
            {
                _logger.LogDebug("wids claim absent from token — role check skipped (add wids as optional claim in Token Configuration on the app registration)");
                return Models.RoleCheckResult.Unknown;
            }

            return wids.EnumerateArray().Any(w =>
                string.Equals(w.GetString(), roleTemplateId, StringComparison.OrdinalIgnoreCase))
                ? Models.RoleCheckResult.HasRole
                : Models.RoleCheckResult.DoesNotHaveRole;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Role check for {TemplateId} failed — will attempt operation anyway: {Message}",
                roleTemplateId, ex.Message);
            return Models.RoleCheckResult.Unknown;
        }
    }

    /// <summary>
    /// Resolves the Azure CLI login hint once per instance from 'az account show'.
    /// The hint is passed to MSAL so that WAM and silent auth target the correct
    /// Azure CLI identity instead of the Windows default account.
    /// Returns null if az account show fails or the user field is absent.
    /// </summary>
    private async Task<string?> ResolveLoginHintAsync(bool useDeviceCode = false)
    {
        if (_loginHintResolved)
            return _loginHint;

        _loginHintResolved = true;
        _loginHint = await _loginHintResolver(GetEffectiveGraphClientId(useDeviceCode));
        return _loginHint;
    }

    /// <summary>
    /// Registers an agent instance in the Microsoft Agent Registry via
    /// POST /beta/agentRegistry/agentInstances.
    /// Requires the caller to hold the "Agent Registry Administrator" Entra role
    /// and have consented to the AgentInstance.ReadWrite.All delegated scope.
    /// Returns the new agent instance ID, or null on failure.
    /// </summary>
    public virtual async Task<string?> RegisterAgentInstanceAsync(
        string tenantId,
        string displayName,
        string? agentBlueprintId,
        CancellationToken ct = default)
    {
        // Resolve the current user's object ID so we can populate ownerIds (required field).
        using var meDoc = await GraphGetAsync(tenantId, "/v1.0/me?$select=id", ct);
        if (meDoc == null)
        {
            _logger.LogError("Failed to retrieve current user ID from Microsoft Graph.");
            return null;
        }

        if (!meDoc.RootElement.TryGetProperty("id", out var userIdProp))
        {
            _logger.LogError("Current user ID not found in Graph /me response.");
            return null;
        }

        var currentUserId = userIdProp.GetString();

        var payload = new Dictionary<string, object?>
        {
            ["ownerIds"] = new[] { currentUserId },
            ["displayName"] = displayName
        };

        if (!string.IsNullOrWhiteSpace(agentBlueprintId))
            payload["agentIdentityBlueprintId"] = agentBlueprintId;

        _logger.LogDebug("POST /beta/agentRegistry/agentInstances: ownerIds=[{UserId}], displayName={DisplayName}, agentIdentityBlueprintId={BlueprintId}",
            currentUserId, displayName, agentBlueprintId ?? "(none)");

        // AgentInstance.ReadWrite.All is a user-delegated scope (no admin consent required).
        // We must request it explicitly so EnsureGraphHeadersAsync uses the MSAL path with the
        // custom client app — that app already has AgentInstance.ReadWrite.All consented via
        // RequiredClientAppPermissions. Using the az CLI token (no scope) would require the
        // scope to be consented on the Azure CLI app instead, which is not the expected setup.
        IEnumerable<string>? registrationScopes = _tokenProvider != null
            ? [Constants.AuthenticationConstants.AgentInstanceReadWriteAllScope]
            : null;

        var firstResponse = await GraphPostWithResponseAsync(tenantId, "/beta/agentRegistry/agentInstances", payload, ct, registrationScopes);

        if (firstResponse.IsSuccess)
        {
            var instanceId = ExtractAgentInstanceId(firstResponse);
            firstResponse.Json?.Dispose();
            if (instanceId == null)
                _logger.LogError("Agent instance created but response did not contain an 'id' field.");
            return instanceId;
        }

        var firstStatusCode = firstResponse.StatusCode;
        var firstBody = firstResponse.Body;
        firstResponse.Json?.Dispose();

        // On auth failure (0 = token acquisition failed): no point retrying.
        if (firstStatusCode == 0)
        {
            _logger.LogError("Failed to acquire an access token for the agent registry request. Ensure 'az login' is completed.");
            return null;
        }

        // On non-403: log the status and body so the caller has something to act on.
        if (firstStatusCode != 403)
        {
            _logger.LogError("Agent registry POST failed with HTTP {StatusCode}. Body: {Body}", firstStatusCode, firstBody);
            return null;
        }

        // On 403: the 'Agent Registry Administrator' role may not have propagated yet.
        // Wait 30s before retrying — an immediate retry always returns another 403.
        _logger.LogInformation("403 from agent registry — 'Agent Registry Administrator' role may not have propagated yet. Waiting {Delay}s before retry...", (int)_agentRegistryRetryDelay.TotalSeconds);
        await Task.Delay(_agentRegistryRetryDelay, ct);

        var retryResponse = await GraphPostWithResponseAsync(tenantId, "/beta/agentRegistry/agentInstances", payload, ct, registrationScopes);

        if (retryResponse.IsSuccess)
        {
            _logger.LogInformation("Agent instance registration succeeded on retry.");
            var instanceId = ExtractAgentInstanceId(retryResponse);
            retryResponse.Json?.Dispose();
            if (instanceId == null)
                _logger.LogError("Agent instance created but retry response did not contain an 'id' field.");
            return instanceId;
        }

        var retryStatusCode = retryResponse.StatusCode;
        retryResponse.Json?.Dispose();

        if (retryStatusCode == 403)
        {
            _logger.LogError(
                "Still 403 after retry. Ensure the 'Agent Registry Administrator' role is " +
                "assigned in Entra ID for the account running the CLI. " +
                "If the role was recently assigned, wait 5-15 minutes for propagation and retry.");
        }
        else if (retryStatusCode == 0)
        {
            _logger.LogError("Token re-acquisition failed on retry. Ensure 'az login' is still valid.");
        }
        else
        {
            _logger.LogError("Agent registry POST failed on retry with HTTP {StatusCode}.", retryStatusCode);
        }

        return null;
    }

    /// <summary>
    /// Registers an agent instance via the Microsoft Graph copilot/agentRegistrations endpoint
    /// (POST <see cref="AgentRegistrationsPath"/>).
    /// Acquires a delegated Graph token with the explicit AgentRegistration.ReadWrite.All scope.
    /// Returns the new agent registration ID on success (200 OK), or null on failure.
    /// </summary>
    public virtual async Task<(string? Id, bool AlreadyExisted)> RegisterAgentInstanceAsyncV2(
        string tenantId,
        string displayName,
        string? description,
        string? blueprintId,
        string? agentIdentityId,
        string? clientAppId,
        CancellationToken ct = default)
    {
        // Resolve current user ID from Graph (needed for ownerIds and createdBy).
        var currentUserId = await GetCurrentUserObjectIdAsync(tenantId, ct);
        if (string.IsNullOrWhiteSpace(currentUserId))
        {
            _logger.LogError("Failed to retrieve current user ID — required for agent registration.");
            return (null, false);
        }

        // Request only the explicit AgentRegistration.ReadWrite.All scope rather than .default.
        IEnumerable<string>? registrationScopes = _tokenProvider != null
            ? AuthenticationConstants.AgentRegistrationScopes
            : null;

        var now = DateTimeOffset.UtcNow.ToString("o");
        var payload = new Dictionary<string, object?>
        {
            ["id"] = Guid.NewGuid().ToString(),
            ["displayName"] = displayName,
            ["ownerIds"] = new[] { currentUserId },
            ["createdBy"] = currentUserId,
            ["sourceCreatedDateTime"] = now,
            ["sourceLastModifiedDateTime"] = now,
        };

        if (!string.IsNullOrWhiteSpace(description))
            payload["description"] = description;
        if (!string.IsNullOrWhiteSpace(blueprintId))
            payload["agentIdentityBlueprintId"] = blueprintId;
        // sourceAgentId is required by the contract. Use agentIdentityId when available,
        // fall back to blueprintId as the stable external identifier.
        payload["sourceAgentId"] = !string.IsNullOrWhiteSpace(agentIdentityId) ? agentIdentityId : blueprintId ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(agentIdentityId))
            payload["agentIdentityId"] = agentIdentityId;
        // managedByAppId must be the AgentX service app ID, not the CLI client app ID.
        // Using the CLI client app ID causes 424 "You do not have permission to create
        // an agent registration managed by another AppId."
        payload["managedByAppId"] = Constants.AuthenticationConstants.AgentXAppId;

        _logger.LogDebug("POST {Url}", AgentRegistrationsPath);
        _logger.LogDebug("Body: {Body}", JsonSerializer.Serialize(payload));

        var isRetry = false;
        var response = await _retryHelper.ExecuteWithRetryAsync<GraphResponse>(
            token => GraphPostWithResponseAsync(tenantId, AgentRegistrationsPath, payload, token, registrationScopes, forceRefresh: isRetry),
            r =>
            {
                if (r.StatusCode is not (502 or 503 or 504)) return false;
                _logger.LogWarning(
                    "Agent registration request returned HTTP {StatusCode} (transient); retrying...",
                    r.StatusCode);
                r.Json?.Dispose();
                isRetry = true;
                return true;
            },
            maxRetries: 3,
            baseDelaySeconds: 2,
            cancellationToken: ct);

        // Log token claims so scope/audience issues are visible in -v output.
        var registrationToken = _httpClient.DefaultRequestHeaders.Authorization?.Parameter;
        if (!string.IsNullOrWhiteSpace(registrationToken))
            LogJwtClaims(registrationToken, "agent registration token");

        if (response.IsSuccess)
        {
            _logger.LogDebug("Agent registration response body: {Body}", response.Body);

            string? registrationId = null;
            if (response.Json != null && response.Json.RootElement.TryGetProperty("id", out var idProp))
                registrationId = idProp.GetString();
            registrationId ??= payload["id"]?.ToString();

            response.Json?.Dispose();
            return (registrationId, false);
        }

        // 409 Conflict means an agent with the same sourceAgentId already exists.
        // The contract guarantees sourceAgentId uniqueness, so this is an idempotent re-run.
        // Extract the existing registration ID from the response body and return it.
        if (response.StatusCode == 409)
        {
            _logger.LogDebug("Agent registration returned 409 Conflict (sourceAgentId already exists). Body: {Body}", response.Body);

            string? existingId = null;
            if (response.Json != null && response.Json.RootElement.TryGetProperty("id", out var existingIdProp))
                existingId = existingIdProp.GetString();

            response.Json?.Dispose();

            if (!string.IsNullOrWhiteSpace(existingId))
            {
                _logger.LogInformation("Agent already registered (existing ID: {RegistrationId}). Skipping.", existingId);
                return (existingId, true);
            }

            // 409 but no ID in the body — server did not return the existing resource.
            _logger.LogWarning(
                "Agent registration returned 409 Conflict but the response body did not include an 'id'. " +
                "Record the registration ID manually and add it to the generated config as 'agentRegistrationId'.");
            return (null, false);
        }

        if (response.StatusCode == 403)
            _logger.LogError(
                "Agent registration failed (403 Forbidden). " +
                "Ensure the signed-in user has the required Entra role (e.g., Agent Registry Administrator) " +
                "and the tenant is enrolled in the required preview program. Response: {Body}", response.Body);
        else
            _logger.LogError("Agent registration failed with HTTP {StatusCode}. Body: {Body}", response.StatusCode, response.Body);
        response.Json?.Dispose();
        return (null, false);
    }

    /// <summary>
    /// Deletes an agent registration via the Microsoft Graph copilot/agentRegistrations endpoint
    /// (DELETE <see cref="AgentRegistrationsPath"/>/{id}).
    /// Returns true on success or if the registration was already deleted (404).
    /// </summary>
    public virtual async Task<bool> DeleteAgentRegistrationAsync(
        string tenantId,
        string registrationId,
        CancellationToken ct = default)
    {
        // Registration IDs are opaque service-assigned IDs (GUID or tenant-prefixed "T_<guid>").
        if (!CommandArgumentGuard.TryNormalizeEncodedRegistrationId(registrationId, out var encodedRegistrationId))
        {
            _logger.LogError("Invalid agent registration ID '{RegistrationId}': must match [A-Za-z0-9_.:-] without '..'.", registrationId);
            return false;
        }

        // Request only the explicit AgentRegistration.ReadWrite.All scope rather than .default.
        var scopes = AuthenticationConstants.AgentRegistrationScopes;

        _logger.LogInformation("DELETE {GraphBaseUrl}{Path}/{RegistrationId}", _graphBaseUrl, AgentRegistrationsPath, encodedRegistrationId);

        return await GraphDeleteAsync(
            tenantId,
            $"{AgentRegistrationsPath}/{encodedRegistrationId}",
            ct,
            treatNotFoundAsSuccess: true,
            scopes: scopes);
    }

    /// <summary>
    /// Checks whether an existing agent registration is still present by fetching
    /// GET <see cref="AgentRegistrationsPath"/>/{registrationId}.
    /// Returns true (200 OK), false (404 Not Found), or null (auth/transient error — result unknown).
    /// Callers must not treat null as "not found"; they should preserve any stored registration ID
    /// rather than triggering re-registration on an inconclusive result.
    /// </summary>
    public virtual async Task<bool?> AgentRegistrationExistsAsync(
        string tenantId,
        string registrationId,
        CancellationToken ct = default)
    {
        if (!CommandArgumentGuard.TryNormalizeEncodedRegistrationId(registrationId, out var encodedRegistrationId))
        {
            _logger.LogWarning("Invalid agent registration ID '{RegistrationId}': rejecting lookup.", registrationId);
            return null;
        }

        // Request only the explicit AgentRegistration.ReadWrite.All scope rather than .default.
        IEnumerable<string>? scopes = _tokenProvider != null
            ? AuthenticationConstants.AgentRegistrationScopes
            : null;

        var path = $"{AgentRegistrationsPath}/{encodedRegistrationId}";
        _logger.LogDebug("GET {GraphBaseUrl}{Path}", _graphBaseUrl, path);

        try
        {
            var response = await GraphGetWithResponseAsync(tenantId, path, scopes: scopes, ct: ct);
            response.Json?.Dispose();
            if (response.IsSuccess) return true;
            if (response.StatusCode == 404) return false;
            _logger.LogDebug("Could not verify agent registration {RegistrationId} (HTTP {StatusCode}); treating as unknown.",
                registrationId, response.StatusCode);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not verify agent registration {RegistrationId} (non-fatal): {Message}",
                registrationId, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Deletes an agent instance from the Microsoft Agent Registry via
    /// DELETE /beta/agentRegistry/agentInstances/{instanceId}.
    /// Requires AgentInstance.ReadWrite.All delegated scope.
    /// Returns true on success or if the instance was already deleted (404).
    /// </summary>
    public virtual async Task<bool> DeleteAgentInstanceAsync(
        string tenantId,
        string instanceId,
        CancellationToken ct = default)
    {
        if (!CommandArgumentGuard.TryNormalizeEncodedGuid(instanceId, out var encodedInstanceId))
        {
            _logger.LogError("Invalid agent instance ID '{InstanceId}': must be a valid GUID.", instanceId);
            return false;
        }

        var scopes = AuthenticationConstants.AgentInstanceDeleteScopes;

        _logger.LogInformation("DELETE {GraphBaseUrl}/beta/agentRegistry/agentInstances/{InstanceId}", _graphBaseUrl, encodedInstanceId);

        return await GraphDeleteAsync(
            tenantId,
            $"/beta/agentRegistry/agentInstances/{encodedInstanceId}",
            ct,
            treatNotFoundAsSuccess: true,
            scopes: scopes);
    }

    /// <summary>
    /// Acquires an access token for the blueprint application using the OAuth 2.0 client credentials flow.
    /// Used by <see cref="CreateAgentIdentityAsync"/> to authenticate as the blueprint application itself.
    /// </summary>
    public virtual async Task<string?> GetBlueprintAccessTokenAsync(
        string tenantId,
        string clientId,
        string clientSecret,
        CancellationToken ct,
        string? correlationId = null)
    {
        var effectiveCorrelationId = string.IsNullOrWhiteSpace(correlationId)
            ? HttpClientFactory.GenerateCorrelationId()
            : correlationId;

        try
        {
            _logger.LogDebug("Acquiring blueprint access token via client credentials (CorrelationId: {Id})", effectiveCorrelationId);

            using var httpClient = HttpClientFactory.CreateAuthenticatedClient(correlationId: effectiveCorrelationId);
            var tokenEndpoint = ConfigConstants.BuildTokenEndpointUrl(_authorityHost, tenantId);

            const int maxRetries = 12;
            const int baseDelaySeconds = 5;

            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                // FormUrlEncodedContent is a one-shot stream — must be recreated per attempt.
                using var requestBody = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("client_id", clientId),
                    new KeyValuePair<string, string>("client_secret", clientSecret),
                    new KeyValuePair<string, string>("scope", $"{_graphBaseUrl}/.default"),
                    new KeyValuePair<string, string>("grant_type", "client_credentials"),
                });

                using var response = await httpClient.PostAsync(tokenEndpoint, requestBody, ct);

                if (response.IsSuccessStatusCode)
                {
                    var responseContent = await response.Content.ReadAsStringAsync(ct);
                    using var tokenDoc = JsonDocument.Parse(responseContent);
                    return tokenDoc.RootElement.GetProperty("access_token").GetString();
                }

                var errorContent = await response.Content.ReadAsStringAsync(ct);

                // AADSTS7000215: credential exists but not yet visible on this STS replica.
                // AADSTS700016: blueprint app itself not yet visible on this STS replica.
                // Both are eventual-consistency propagation lag — retry with backoff.
                // AADSTS700016 / AADSTS7000215 are returned as 400 or 401 depending on the STS replica.
                var isCredentialPropagationLag =
                    (errorContent.Contains("AADSTS7000215", StringComparison.OrdinalIgnoreCase)
                        || errorContent.Contains("AADSTS700016", StringComparison.OrdinalIgnoreCase));

                if (!isCredentialPropagationLag || attempt == maxRetries - 1)
                {
                    _logger.LogError("Failed to acquire blueprint access token: {Status} - {Error}",
                        response.StatusCode, errorContent);
                    if (errorContent.Contains("invalid_client", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogError("Invalid client credentials — verify the blueprint client secret in a365.generated.config.json is correct and not expired.");
                    }
                    return null;
                }

                var delaySecs = Math.Min(baseDelaySeconds * (int)Math.Pow(2, attempt), 60);
                _logger.LogDebug(
                    "Blueprint app or credentials not yet propagated (AADSTS7000215/AADSTS700016) — retrying in {Delay}s (attempt {Attempt} of {Max})...",
                    delaySecs, attempt + 1, maxRetries);
                await Task.Delay(TimeSpan.FromSeconds(delaySecs), ct);
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception acquiring blueprint access token: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Creates an Agent Identity in the tenant using the delegated flow.
    /// Authenticates as the calling user with <c>AgentIdentity.Create.All</c> scope and calls
    /// POST /beta/servicePrincipals/Microsoft.Graph.AgentIdentity with agentIdentityBlueprintId.
    /// Requires Agent ID Administrator, Agent ID Developer, or Global Administrator role.
    /// No blueprint client secret required — preferred over the client-credentials path when possible.
    /// </summary>
    /// <returns>The agent identity ID on success, null on failure.</returns>
    public virtual async Task<string?> CreateAgentIdentityDelegatedAsync(
        string tenantId,
        string blueprintId,
        string displayName,
        CancellationToken ct)
    {
        var correlationId = HttpClientFactory.GenerateCorrelationId();
        _logger.LogDebug("Creating agent identity via delegated flow (CorrelationId: {Id})", correlationId);

        string? currentUserId = null;
        try
        {
            currentUserId = await GetCurrentUserObjectIdAsync(tenantId, ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not resolve current user ID (non-fatal): {Message}", ex.Message);
        }

        var scopes = new[] { Constants.AuthenticationConstants.AgentIdentityCreateAllScope };

        // Log the token claims once here so it's easy to correlate with the 403 if it fails.
        if (_tokenProvider != null)
        {
            try
            {
                var loginHint = await ResolveLoginHintAsync();
                var previewToken = await _tokenProvider.GetMgGraphAccessTokenAsync(
                    tenantId, scopes, false, CustomClientAppId, ct, loginHint,
                    graphBaseUrl: GraphBaseUrlOverride, authorityHost: AuthorityHostOverride);
                if (!string.IsNullOrWhiteSpace(previewToken))
                {
                    var scp = TryDecodeTokenClaim(previewToken, "scp");
                    var upn = TryDecodeTokenClaim(previewToken, "upn") ?? TryDecodeTokenClaim(previewToken, "unique_name");
                    _logger.LogDebug("Agent identity token scp : {Scp}", scp ?? "(missing)");
                    _logger.LogDebug("Agent identity token upn : {Upn}", upn ?? "(missing)");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not preview token claims (non-fatal)");
            }
        }

        try
        {
            var body = new JsonObject
            {
                ["displayName"] = displayName,
                ["agentIdentityBlueprintId"] = blueprintId,
            };

            if (!string.IsNullOrWhiteSpace(currentUserId))
            {
                body["sponsors@odata.bind"] = new JsonArray
                {
                    $"{_graphBaseUrl}/v1.0/users/{currentUserId}"
                };
                body["owners@odata.bind"] = new JsonArray
                {
                    $"{_graphBaseUrl}/v1.0/users/{currentUserId}"
                };
            }

            _logger.LogDebug("POST {GraphBaseUrl}/beta/servicePrincipals/Microsoft.Graph.AgentIdentity (delegated)", _graphBaseUrl);
            _logger.LogDebug("Body: {Body}", body.ToJsonString());

            // Use GraphPostWithResponseAsync so we can log the full error body on failure.
            var postResult = await GraphPostWithResponseAsync(
                tenantId,
                "/beta/servicePrincipals/Microsoft.Graph.AgentIdentity",
                body,
                ct,
                scopes: scopes);

            if (!postResult.IsSuccess)
            {
                _logger.LogWarning("Graph POST /beta/servicePrincipals/Microsoft.Graph.AgentIdentity failed: HTTP {Status} {Reason}",
                    postResult.StatusCode, postResult.ReasonPhrase);
                _logger.LogInformation("Error response body: {Body}", postResult.Body);
                postResult.Json?.Dispose();
                return null;
            }

            if (postResult.Json == null)
            {
                _logger.LogDebug("Delegated agent identity creation returned null — will fall back to client credentials if available.");
                return null;
            }

            using var doc = postResult.Json;

            var id = doc.RootElement.GetProperty("id").GetString();
            _logger.LogDebug("Agent identity created via delegated flow (ID: {Id})", id);
            return id;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Delegated agent identity creation failed: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Creates an Agent Identity in the tenant by instantiating the blueprint.
    /// Authenticates as the blueprint application (client credentials), then calls
    /// POST /beta/serviceprincipals/Microsoft.Graph.AgentIdentity.
    /// Saves the returned identity ID as <c>AgenticAppId</c> in the config.
    /// </summary>
    /// <returns>The agent identity ID on success, null on failure.</returns>
    public virtual async Task<string?> CreateAgentIdentityAsync(
        string tenantId,
        string blueprintId,
        string blueprintClientSecret,
        string displayName,
        CancellationToken ct)
    {
        var correlationId = HttpClientFactory.GenerateCorrelationId();

        if (string.IsNullOrWhiteSpace(blueprintClientSecret))
        {
            _logger.LogError("Blueprint client secret is required to create agent identity. " +
                "Ensure blueprint setup completed successfully.");
            return null;
        }

        var appToken = await GetBlueprintAccessTokenAsync(
            tenantId, blueprintId, blueprintClientSecret, ct, correlationId);

        if (string.IsNullOrWhiteSpace(appToken))
        {
            _logger.LogError("Failed to acquire blueprint access token for agent identity creation.");
            return null;
        }

        // Optionally include the current user as sponsor.
        string? currentUserId = null;
        try
        {
            currentUserId = await GetCurrentUserObjectIdAsync(tenantId, ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not resolve current user ID for sponsor (non-fatal): {Message}", ex.Message);
        }

        try
        {
            _logger.LogDebug("Creating agent identity (CorrelationId: {Id})", correlationId);

            using var httpClient = HttpClientFactory.CreateAuthenticatedClient(appToken, correlationId: correlationId);

            var body = new JsonObject
            {
                ["displayName"] = displayName,
                ["agentAppId"] = blueprintId,
            };

            if (!string.IsNullOrWhiteSpace(currentUserId))
            {
                body["sponsors@odata.bind"] = new JsonArray
                {
                    $"{_graphBaseUrl}/v1.0/users/{currentUserId}"
                };
            }

            const int maxAttempts = 5;
            const int baseDelaySeconds = 5;
            var agentIdentityUrl = $"{_graphBaseUrl}/beta/serviceprincipals/Microsoft.Graph.AgentIdentity";

            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                // StringContent is a one-shot stream — must be recreated each attempt.
                using var content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
                using var response = await httpClient.PostAsync(agentIdentityUrl, content, ct);

                // Some tenants reject sponsor binding — remove and retry immediately.
                if (!response.IsSuccessStatusCode && response.StatusCode == System.Net.HttpStatusCode.BadRequest
                    && body.ContainsKey("sponsors@odata.bind"))
                {
                    _logger.LogDebug("Agent identity creation with sponsor failed (400); retrying without sponsor.");
                    body.Remove("sponsors@odata.bind");
                    continue;
                }

                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(json);
                    var id = doc.RootElement.GetProperty("id").GetString();
                    // Debug only — callers (setup orchestrator, create-instance runner) emit the
                    // user-facing "Agent identity created" line so it isn't logged twice.
                    _logger.LogDebug("Agent identity created (ID: {Id})", id);
                    return id;
                }

                var err = await response.Content.ReadAsStringAsync(ct);

                // Authorization_IdentityNotFound: blueprint SP not yet propagated to the agent identity
                // service — same eventual consistency window as SP replication. Retry with backoff.
                var isIdentityNotFound = response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                    && err.Contains("Authorization_IdentityNotFound", StringComparison.OrdinalIgnoreCase);

                if (!isIdentityNotFound || attempt == maxAttempts - 1)
                {
                    _logger.LogError("Failed to create agent identity: {Status} - {Error}", response.StatusCode, err);
                    if (err.Contains("Authorization_RequestDenied", StringComparison.OrdinalIgnoreCase) ||
                        err.Contains("calling identity type", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogError("Authorization denied. Ensure the blueprint application has the " +
                            "AgentIdentity.CreateAsManager app role (auto-granted to Blueprint apps). " +
                            "Re-run 'a365 setup blueprint' to recreate the blueprint if setup was incomplete.");
                    }
                    return null;
                }

                var delaySecs = Math.Min(baseDelaySeconds * (int)Math.Pow(2, attempt), 60);
                _logger.LogDebug(
                    "Blueprint identity not yet propagated (Authorization_IdentityNotFound) — retrying in {Delay}s (attempt {Attempt} of {Max})...",
                    delaySecs, attempt + 1, maxAttempts);
                await Task.Delay(TimeSpan.FromSeconds(delaySecs), ct);
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create agent identity: {Message}", ex.Message);
            return null;
        }
    }

    private static string? ExtractAgentInstanceId(GraphResponse response)
    {
        if (response.Json == null) return null;
        if (!response.Json.RootElement.TryGetProperty("id", out var idProp))
            return null;
        return idProp.GetString();
    }

    /// <summary>
    /// Decodes a JWT payload and returns the value of the specified claim.
    /// Used for debug logging only — never log the full token.
    /// Returns null if the token cannot be decoded or the claim is absent.
    /// </summary>
    private static string? TryDecodeTokenClaim(string token, string claimName)
        => JwtHelper.TryDecodeClaim(token, claimName);

    /// <summary>
    /// Attempts to extract a human-readable error message from a Graph API JSON error response body.
    /// Returns null if the body cannot be parsed or does not contain an error message.
    /// </summary>
    private static string? TryExtractGraphErrorMessage(string body)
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

    // Extracts the Graph error.code value (e.g. "Authorization_RequestDenied") so callers
    // can branch on a structured signal rather than substring-matching the message text.
    private static string? TryExtractGraphErrorCode(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error) &&
                error.TryGetProperty("code", out var code))
            {
                return code.GetString();
            }
        }
        catch { /* ignore parse errors */ }
        return null;
    }

    // Compresses a Graph error body to {code}: {message} for debug logs, so verbose
    // output stays scannable. Falls back to the raw body when the JSON shape is unexpected.
    private static string FormatGraphErrorBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error))
            {
                var code = error.TryGetProperty("code", out var c) ? c.GetString() : null;
                var message = error.TryGetProperty("message", out var m) ? m.GetString() : null;
                if (!string.IsNullOrWhiteSpace(code) || !string.IsNullOrWhiteSpace(message))
                    return $"{code ?? "(no code)"}: {message ?? "(no message)"}";
            }
        }
        catch { /* fall through to raw body */ }
        return body;
    }

    private void LogJwtClaims(string token, string label)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length < 2) return;
            var payload = parts[1];
            // Pad base64url to standard base64
            payload = payload.Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload));
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;

            string Get(string claim) =>
                root.TryGetProperty(claim, out var v) ? v.ToString() : "(absent)";

            string expReadable = "(absent)";
            if (root.TryGetProperty("exp", out var expEl) && expEl.TryGetInt64(out var expEpoch))
                expReadable = DateTimeOffset.FromUnixTimeSeconds(expEpoch).ToString("u");

            _logger.LogDebug(
                "{Label} claims — aud: {Aud} | scp: {Scp} | roles: {Roles} | tid: {Tid} | oid: {Oid} | upn: {Upn} | appid: {AppId} | exp: {Exp}",
                label,
                Get("aud"),
                Get("scp"),
                Get("roles"),
                Get("tid"),
                Get("oid"),
                Get("upn"),
                Get("appid"),
                expReadable);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Could not decode JWT claims for {Label}: {Message}", label, ex.Message);
        }
    }

    /// <summary>
    /// Looks up the GUID of an OAuth2 permission scope on a service principal by scope name.
    /// </summary>
    public virtual async Task<Guid?> GetOAuth2PermissionScopeIdAsync(
        string tenantId, string resourceAppId, string scopeName, CancellationToken ct = default)
    {
        if (!Guid.TryParse(resourceAppId, out var validGuid))
        {
            _logger.LogWarning("Invalid resourceAppId format: {AppId}", resourceAppId);
            return null;
        }

        using var doc = await GraphGetAsync(
            tenantId,
            $"/v1.0/servicePrincipals?$filter=appId eq '{validGuid:D}'&$select=oauth2PermissionScopes",
            ct);
        if (doc == null) return null;
        if (!doc.RootElement.TryGetProperty("value", out var value) || value.GetArrayLength() == 0) return null;

        var sp = value[0];
        if (!sp.TryGetProperty("oauth2PermissionScopes", out var scopes)) return null;

        foreach (var scope in scopes.EnumerateArray())
        {
            if (scope.TryGetProperty("value", out var v) &&
                string.Equals(v.GetString(), scopeName, StringComparison.OrdinalIgnoreCase) &&
                scope.TryGetProperty("id", out var id))
            {
                if (!Guid.TryParse(id.GetString(), out var scopeId))
                {
                    _logger.LogWarning("Scope '{ScopeName}' on resource {ResourceAppId} has invalid ID: {ScopeIdValue}", scopeName, resourceAppId, id.GetString());
                    return null;
                }

                _logger.LogDebug("Found scope '{ScopeName}' with ID {ScopeId} on resource {ResourceAppId}", scopeName, scopeId, resourceAppId);
                return scopeId;
            }
        }

        _logger.LogWarning("Scope '{ScopeName}' not found on resource {ResourceAppId}", scopeName, resourceAppId);
        return null;
    }

    /// <summary>
    /// Creates a new Entra application registration.
    /// </summary>
    public virtual async Task<(string ObjectId, string ClientId)?> CreateEntraAppAsync(
        string tenantId, string displayName, string? serviceTreeId = null, CancellationToken ct = default)
    {
        object payload;
        if (!string.IsNullOrWhiteSpace(serviceTreeId))
        {
            payload = new
            {
                displayName,
                signInAudience = "AzureADMyOrg",
                serviceManagementReference = serviceTreeId,
            };
        }
        else
        {
            payload = new
            {
                displayName,
                signInAudience = "AzureADMyOrg",
            };
        }

        using var doc = await GraphPostAsync(tenantId, "/v1.0/applications", payload, ct);
        if (doc == null)
        {
            _logger.LogError("Failed to create Entra application {DisplayName}", displayName);
            return null;
        }

        if (!doc.RootElement.TryGetProperty("id", out var objectIdElement) ||
            !doc.RootElement.TryGetProperty("appId", out var clientIdElement))
        {
            _logger.LogError("Graph response for application {DisplayName} missing required fields (id or appId)", displayName);
            return null;
        }

        var objectId = objectIdElement.GetString();
        var clientId = clientIdElement.GetString();
        if (string.IsNullOrEmpty(objectId) || string.IsNullOrEmpty(clientId))
        {
            _logger.LogError("Graph response for application {DisplayName} returned empty id or appId", displayName);
            return null;
        }

        _logger.LogDebug("Created Entra application {DisplayName}: objectId={ObjectId}, clientId={ClientId}", displayName, objectId, clientId);
        return (objectId, clientId);
    }

    /// <summary>
    /// Adds a password (client secret) to an Entra application.
    /// When <paramref name="lifetimeMonths"/> is null, Graph applies its default lifetime (~2 years).
    /// When provided, an explicit endDateTime computed via <see cref="DateTimeOffset.AddMonths(int)"/>
    /// is sent so callers can fit within tenant appManagementPolicies caps. Calendar-aware: e.g.
    /// Jan 31 + 1 month resolves to Feb 28/29 rather than overflowing.
    /// </summary>
    public virtual async Task<string?> AddAppPasswordAsync(
        string tenantId, string applicationObjectId, string displayName = "CLI-generated secret", int? lifetimeMonths = null, CancellationToken ct = default)
    {
        object payload;
        if (lifetimeMonths is { } months)
        {
            payload = new
            {
                passwordCredential = new
                {
                    displayName,
                    endDateTime = DateTimeOffset.UtcNow.AddMonths(months).ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                },
            };
        }
        else
        {
            payload = new { passwordCredential = new { displayName } };
        }

        var response = await GraphPostWithResponseAsync(tenantId, $"/v1.0/applications/{applicationObjectId}/addPassword", payload, ct);

        if (!response.IsSuccess)
        {
            using var _ = response.Json;
            var errorMessage = TryExtractGraphErrorMessage(response.Body);
            if (IsTenantSecretLifetimePolicyRejection(response.StatusCode, errorMessage))
            {
                var attempted = lifetimeMonths is { } m
                    ? $"the requested {m}-month lifetime"
                    : "the Graph default (~2 years)";
                _logger.LogError(
                    "Tenant Entra ID policy rejected {Attempted} for the client secret on application {ObjectId}. Pass --secret-lifetime-months N with a smaller value (e.g. --secret-lifetime-months 3) that fits inside your tenant's appManagementPolicies cap. Graph response: {Error}",
                    attempted,
                    applicationObjectId,
                    errorMessage ?? $"HTTP {response.StatusCode} {response.ReasonPhrase}");
            }
            else
            {
                _logger.LogError(
                    "Failed to add password to application {ObjectId}: {Error}",
                    applicationObjectId,
                    errorMessage ?? $"HTTP {response.StatusCode} {response.ReasonPhrase}");
            }

            return null;
        }

        using var doc = response.Json;
        if (doc == null || !doc.RootElement.TryGetProperty("secretText", out var secretTextElement))
        {
            _logger.LogError("Graph response for application {ObjectId} did not contain secretText", applicationObjectId);
            return null;
        }

        var secretText = secretTextElement.GetString();
        _logger.LogDebug("Added password to application {ObjectId}", applicationObjectId);
        return secretText;
    }

    // Detects the Microsoft Graph error returned when a tenant's appManagementPolicies
    // restrict the maximum lifetime of a client secret to a value shorter than the one requested.
    // Graph returns HTTP 400/403 with no stable machine-readable code, so we match on tokens
    // that are specific to the lifetime case: "lifetime", "appManagementPolic" (matches both
    // "appManagementPolicy" and "appManagementPolicies"), or "endDateTime" (the field we send
    // to specify the desired expiry). A broader "policy + password" match was intentionally
    // dropped because it also fires for password-strength / complexity rejections, which would
    // wrongly steer users toward --secret-lifetime-months. If Graph reword changes break this
    // matcher, update both the token list here and the GraphApiServiceAddAppPasswordTests
    // Theory cases that pin it.
    internal static bool IsTenantSecretLifetimePolicyRejection(int statusCode, string? errorMessage)
    {
        if (statusCode != 400 && statusCode != 403) return false;
        if (string.IsNullOrWhiteSpace(errorMessage)) return false;
        var msg = errorMessage;
        return msg.Contains("lifetime", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("appManagementPolic", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("endDateTime", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Updates the redirect URIs (web platform) on an Entra application.
    /// </summary>
    public virtual async Task<bool> UpdateAppRedirectUrisAsync(
        string tenantId, string applicationObjectId, IEnumerable<string> redirectUris, CancellationToken ct = default)
    {
        var payload = new
        {
            web = new
            {
                redirectUris,
            },
        };

        var result = await GraphPatchAsync(tenantId, $"/v1.0/applications/{applicationObjectId}", payload, ct);
        if (result)
        {
            _logger.LogDebug("Updated redirect URIs for application {ObjectId}", applicationObjectId);
        }
        else
        {
            _logger.LogError("Failed to update redirect URIs for application {ObjectId}", applicationObjectId);
        }

        return result;
    }

    /// <summary>
    /// Updates the publicClient redirect URIs on an Entra application registration.
    /// </summary>
    public virtual async Task<bool> UpdateAppPublicClientRedirectUrisAsync(
        string tenantId, string applicationObjectId, IEnumerable<string> redirectUris, CancellationToken ct = default)
    {
        var payload = new
        {
            publicClient = new
            {
                redirectUris,
            },
        };

        var result = await GraphPatchAsync(tenantId, $"/v1.0/applications/{applicationObjectId}", payload, ct);
        if (result)
        {
            _logger.LogDebug("Updated publicClient redirect URIs for application {ObjectId}", applicationObjectId);
        }
        else
        {
            _logger.LogError("Failed to update publicClient redirect URIs for application {ObjectId}", applicationObjectId);
        }

        return result;
    }

    /// <summary>
    /// Looks up an application by its appId (clientId) and returns the object ID.
    /// Retries up to 6 times with a 10-second delay to handle replication lag for newly created apps.
    /// </summary>
    public virtual async Task<string?> GetAppObjectIdByClientIdAsync(
        string tenantId, string clientId, CancellationToken ct = default)
    {
        const int maxAttempts = 6;
        const int delayMs = 10_000;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var response = await GraphGetWithResponseAsync(tenantId, $"/v1.0/applications?$filter=appId eq '{clientId}'&$select=id", ct: ct);
            if (response.IsSuccess && response.Json != null)
            {
                var values = response.Json.RootElement.GetProperty("value");
                if (values.GetArrayLength() > 0)
                {
                    return values[0].GetProperty("id").GetString();
                }
            }
            else
            {
                _logger.LogDebug("App {ClientId} query failed: {Code} {Reason} (attempt {Attempt}/{Max})", clientId, response.StatusCode, response.ReasonPhrase, attempt + 1, maxAttempts);
            }

            if (attempt < maxAttempts - 1)
            {
                _logger.LogDebug("App {ClientId} not found yet, retrying in {Delay}s (attempt {Attempt}/{Max})...", clientId, delayMs / 1000, attempt + 1, maxAttempts);
                await Task.Delay(delayMs, ct);
            }
        }

        return null;
    }

    /// <summary>
    /// Finds a unique application's object ID by its display name.
    /// </summary>
    public virtual async Task<string?> GetAppObjectIdByDisplayNameAsync(
        string tenantId, string displayName, CancellationToken ct = default)
    {
        if (!CommandArgumentGuard.TryValidateAndCanonicalizeDisplayName(
                displayName, out var canonicalName, out var validationError))
        {
            _logger.LogWarning("Rejected invalid application display name: {Error}", validationError);
            return null;
        }

        var encodedFilter = CommandArgumentGuard.BuildEncodedDisplayNameODataFilter(canonicalName);
        var response = await GraphGetWithResponseAsync(
            tenantId,
            $"/v1.0/applications?$filter={encodedFilter}&$select=id",
            ct: ct);

        using var doc = response.Json;
        if (response.IsSuccess && doc != null &&
            doc.RootElement.TryGetProperty("value", out var values) &&
            values.ValueKind == JsonValueKind.Array &&
            values.GetArrayLength() > 0)
        {
            if (values.GetArrayLength() > 1)
            {
                var ids = values.EnumerateArray()
                    .Select(v => v.TryGetProperty("id", out var idEl) ? idEl.GetString() : null)
                    .Where(id => !string.IsNullOrWhiteSpace(id));
                _logger.LogError(
                    "Multiple applications matched display name '{DisplayName}'. Conflicting object IDs: {Ids}.",
                    canonicalName, string.Join(", ", ids));
                return null;
            }

            var rawId = values[0].TryGetProperty("id", out var singleId) ? singleId.GetString() : null;
            return CommandArgumentGuard.TryCanonicalizeGuid(rawId, out var canonicalId) ? canonicalId : null;
        }

        return null;
    }

    /// <summary>
    /// Deletes an Entra application by its object ID using explicit ambient authentication
    /// (matching CreateEntraAppAsync) even when CustomClientAppId is configured.
    /// </summary>
    public virtual async Task<bool> DeleteEntraAppAsync(
        string tenantId, string applicationObjectId, CancellationToken ct = default)
    {
        if (!CommandArgumentGuard.TryNormalizeEncodedGuid(applicationObjectId, out var encodedObjectId))
        {
            _logger.LogError("Invalid Entra application object ID '{ObjectId}': must be a valid GUID.", applicationObjectId);
            return false;
        }

        _logger.LogDebug("Deleting Entra application {ObjectId}", encodedObjectId);
        return await GraphDeleteAsync(
            tenantId,
            $"/v1.0/applications/{encodedObjectId}",
            ct,
            authenticationMode: GraphAuthenticationMode.Ambient);
    }

    /// <summary>
    /// Sets the identifierUris on an application.
    /// </summary>
    public virtual async Task<bool> SetIdentifierUriAsync(
        string tenantId, string applicationObjectId, string identifierUri, CancellationToken ct = default)
    {
        var payload = new { identifierUris = new[] { identifierUri } };
        var result = await GraphPatchAsync(tenantId, $"/v1.0/applications/{applicationObjectId}", payload, ct);
        if (result)
        {
            _logger.LogDebug("Set identifierUri on application {ObjectId}: {Uri}", applicationObjectId, identifierUri);
        }
        else
        {
            _logger.LogError("Failed to set identifierUri on application {ObjectId}", applicationObjectId);
        }
        return result;
    }

    /// <summary>
    /// Adds an oauth2PermissionScope to an application's api section.
    /// </summary>
    public virtual async Task<Guid?> AddOAuth2PermissionScopeAsync(
        string tenantId, string applicationObjectId, string scopeName, string scopeDescription, CancellationToken ct = default)
    {
        using var doc = await GraphGetAsync(tenantId, $"/v1.0/applications/{applicationObjectId}?$select=api", ct);
        if (doc == null)
        {
            _logger.LogError("Failed to read application {ObjectId} for adding scope", applicationObjectId);
            return null;
        }

        var existingScopes = new List<object>();
        if (doc.RootElement.TryGetProperty("api", out var api) &&
            api.TryGetProperty("oauth2PermissionScopes", out var scopes))
        {
            foreach (var scope in scopes.EnumerateArray())
            {
                existingScopes.Add(JsonSerializer.Deserialize<object>(scope.GetRawText())!);
            }
        }

        var newScopeId = Guid.NewGuid();
        existingScopes.Add(new
        {
            id = newScopeId,
            adminConsentDescription = scopeDescription,
            adminConsentDisplayName = scopeName,
            isEnabled = true,
            type = "Admin",
            value = scopeName,
        });

        var payload = new
        {
            api = new
            {
                oauth2PermissionScopes = existingScopes,
            },
        };

        var result = await GraphPatchAsync(tenantId, $"/v1.0/applications/{applicationObjectId}", payload, ct);
        if (result)
        {
            _logger.LogDebug("Added scope '{ScopeName}' (ID: {ScopeId}) to application {ObjectId}", scopeName, newScopeId, applicationObjectId);
            return newScopeId;
        }

        _logger.LogError("Failed to add scope '{ScopeName}' to application {ObjectId}", scopeName, applicationObjectId);
        return null;
    }

    /// <summary>
    /// Adds a required resource access entry (API permission) to an application for a single scope.
    /// </summary>
    public virtual async Task<bool> AddRequiredResourceAccessAsync(
        string tenantId, string applicationObjectId, string resourceAppId, Guid scopeId, CancellationToken ct = default)
    {
        return await AddRequiredResourceAccessAsync(tenantId, applicationObjectId, resourceAppId, new[] { scopeId }, ct);
    }

    /// <summary>
    /// Adds a required resource access entry (API permission) to an application for one or more scopes.
    /// </summary>
    public virtual async Task<bool> AddRequiredResourceAccessAsync(
        string tenantId, string applicationObjectId, string resourceAppId, IEnumerable<Guid> scopeIds, CancellationToken ct = default)
    {
        using var doc = await GraphGetAsync(tenantId, $"/v1.0/applications/{applicationObjectId}?$select=requiredResourceAccess", ct);
        if (doc == null)
        {
            _logger.LogError("Failed to read application {ObjectId} for adding API permission", applicationObjectId);
            return false;
        }

        var existingAccess = new System.Text.Json.Nodes.JsonArray();
        bool merged = false;
        if (doc.RootElement.TryGetProperty("requiredResourceAccess", out var rra))
        {
            foreach (var entry in rra.EnumerateArray())
            {
                var entryNode = System.Text.Json.Nodes.JsonNode.Parse(entry.GetRawText()) as System.Text.Json.Nodes.JsonObject;
                if (entryNode != null &&
                    entryNode["resourceAppId"]?.GetValue<string>() == resourceAppId)
                {
                    var existingScopes = entryNode["resourceAccess"] as System.Text.Json.Nodes.JsonArray ?? new System.Text.Json.Nodes.JsonArray();
                    var existingScopeIds = new HashSet<string>();
                    foreach (var scope in existingScopes)
                    {
                        var id = scope?["id"]?.GetValue<string>();
                        if (id != null) existingScopeIds.Add(id);
                    }

                    foreach (var scopeId in scopeIds)
                    {
                        if (!existingScopeIds.Contains(scopeId.ToString()))
                        {
                            existingScopes.Add(System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(new { id = scopeId, type = "Scope" })));
                        }
                    }

                    entryNode["resourceAccess"] = existingScopes;
                    existingAccess.Add(entryNode);
                    merged = true;
                }
                else
                {
                    existingAccess.Add(entryNode);
                }
            }
        }

        if (!merged)
        {
            existingAccess.Add(System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(new
            {
                resourceAppId,
                resourceAccess = scopeIds.Select(id => new { id, type = "Scope" }).ToArray(),
            })));
        }

        var payload = new
        {
            requiredResourceAccess = existingAccess,
        };

        var result = await GraphPatchAsync(tenantId, $"/v1.0/applications/{applicationObjectId}", payload, ct);
        if (result)
        {
            _logger.LogDebug("Added API permissions for resource {ResourceAppId} on application {ObjectId}", resourceAppId, applicationObjectId);
        }
        else
        {
            _logger.LogError("Failed to add API permissions for resource {ResourceAppId} on application {ObjectId}", resourceAppId, applicationObjectId);
        }

        return result;
    }
}
