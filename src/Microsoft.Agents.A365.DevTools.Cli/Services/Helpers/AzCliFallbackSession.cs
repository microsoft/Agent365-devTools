// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Services.Internal;
using Microsoft.Extensions.Logging;

namespace Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;

/// <summary>
/// Result of an in-process Graph HTTP request executed inside an <see cref="AzCliFallbackSession"/>.
/// </summary>
internal sealed record FallbackHttpResult(bool Success, int StatusCode, string Body, string Error);

/// <summary>
/// Ephemeral, session-bound Azure CLI fallback context that validates tenant, audience, and
/// expiration claims on the acquired bearer token and sends fallback Graph HTTP calls directly
/// in-process using that exact validated token (preventing cross-process az session replay).
/// </summary>
internal sealed class AzCliFallbackSession : IDisposable
{
    /// <summary>
    /// Set to "true" or "1" to run fallback <c>az</c> commands inside a dedicated, ephemeral
    /// per-session <c>AZURE_CONFIG_DIR</c> so unrelated local processes cannot share or replay the session.
    /// </summary>
    internal const string IsolatedSessionEnvVar = "A365_ISOLATED_AZ_SESSION";

    // AsyncLocal test seam so orchestrator unit tests can intercept in-process HttpClient traffic safely in parallel.
    private static readonly AsyncLocal<HttpMessageHandler?> TestHandlerOverride = new();

    internal static HttpMessageHandler? HttpMessageHandlerOverrideForTests
    {
        get => TestHandlerOverride.Value;
        set => TestHandlerOverride.Value = value;
    }

    private readonly CommandExecutor _executor;
    private readonly ILogger _logger;
    private readonly HttpMessageHandler? _injectedHandler;
    private HttpClient? _httpClient;
    private bool _disposed;

    public string SessionId { get; }
    public string SessionDirectory { get; }
    public string ExpectedTenantId { get; }
    public string ExpectedResource { get; }
    public bool IsIsolatedConfigDir { get; }
    public IReadOnlyDictionary<string, string?>? EnvironmentOverrides { get; }
    public DateTimeOffset TokenExpiresOnUtc { get; private set; }
    public string? AccountUpn { get; private set; }

    private AzCliFallbackSession(
        CommandExecutor executor,
        ILogger logger,
        string sessionId,
        string sessionDirectory,
        string expectedTenantId,
        string expectedResource,
        bool isIsolatedConfigDir,
        HttpMessageHandler? httpMessageHandler)
    {
        _executor = executor;
        _logger = logger;
        _injectedHandler = httpMessageHandler;
        SessionId = sessionId;
        SessionDirectory = sessionDirectory;
        ExpectedTenantId = expectedTenantId;
        ExpectedResource = expectedResource;
        IsIsolatedConfigDir = isIsolatedConfigDir;
        EnvironmentOverrides = isIsolatedConfigDir
            ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["AZURE_CONFIG_DIR"] = sessionDirectory
            }
            : null;
    }

    /// <summary>
    /// Returns true when the environment explicitly requests an isolated per-session AZURE_CONFIG_DIR.
    /// </summary>
    internal static bool IsIsolatedSessionRequested()
    {
        var value = Environment.GetEnvironmentVariable(IsolatedSessionEnvVar);
        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "1", StringComparison.Ordinal);
    }

    /// <summary>
    /// Creates an ephemeral session directory, verifies the active Azure CLI account tenant matches
    /// <paramref name="expectedTenantId"/>, acquires a tenant- and resource-scoped token, validates
    /// its JWT <c>tid</c>, <c>aud</c>, and <c>exp</c> claims, and binds an in-process <see cref="HttpClient"/>
    /// to that exact validated token. Returns null (after cleaning up) on any failure.
    /// </summary>
    public static async Task<AzCliFallbackSession?> CreateAndValidateAsync(
        CommandExecutor executor,
        string? expectedTenantId,
        string expectedResource,
        ILogger logger,
        CancellationToken ct,
        bool? forceIsolatedConfigDir = null,
        DateTimeOffset? utcNow = null,
        HttpMessageHandler? httpMessageHandler = null)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(logger);

        if (!CommandArgumentGuard.TryCanonicalizeGuid(expectedTenantId, out var canonicalTenantId))
        {
            logger.LogWarning("Azure CLI fallback aborted: expected tenant ID is missing or not a valid GUID.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(expectedResource))
        {
            logger.LogWarning("Azure CLI fallback aborted: expected target resource is empty.");
            return null;
        }

        var normalizedResource = expectedResource.Trim().TrimEnd('/');
        var useIsolatedConfigDir = forceIsolatedConfigDir ?? IsIsolatedSessionRequested();
        var sessionId = Guid.NewGuid().ToString("N");
        var sessionDir = CreateOwnerOnlySessionDirectory(sessionId);

        var session = new AzCliFallbackSession(
            executor,
            logger,
            sessionId,
            sessionDir,
            canonicalTenantId,
            normalizedResource,
            useIsolatedConfigDir,
            httpMessageHandler ?? HttpMessageHandlerOverrideForTests);

        try
        {
            if (!await session.VerifyAndBindSessionAsync(ct, utcNow))
            {
                session.Dispose();
                return null;
            }

            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Verifies that the active Azure CLI account's tenant matches <paramref name="expectedTenantId"/>.
    /// Lightweight check for read-only <c>az rest</c> polling helpers.
    /// </summary>
    internal static async Task<(bool Matches, string? AccountUpn)> VerifyActiveAccountTenantAsync(
        CommandExecutor executor,
        string expectedTenantId,
        ILogger logger,
        CancellationToken ct,
        IReadOnlyDictionary<string, string?>? environmentOverrides = null)
    {
        var (matches, accountUpn, _) = await VerifyActiveAccountDetailsAsync(
            executor, expectedTenantId, logger, ct, environmentOverrides);
        return (matches, accountUpn);
    }

    private static async Task<(bool Matches, string? AccountUpn, string? AccountOid)> VerifyActiveAccountDetailsAsync(
        CommandExecutor executor,
        string expectedTenantId,
        ILogger logger,
        CancellationToken ct,
        IReadOnlyDictionary<string, string?>? environmentOverrides = null)
    {
        if (!CommandArgumentGuard.TryCanonicalizeGuid(expectedTenantId, out var canonicalTenantId))
        {
            logger.LogWarning("Azure CLI tenant check failed: expected tenant ID is not a valid GUID.");
            return (false, null, null);
        }

        var accountResult = await ExecuteAzCommandAsync(
            executor,
            "account show --output json",
            environmentOverrides,
            ct);

        if (accountResult is null || !accountResult.Success)
        {
            logger.LogWarning(
                "Azure CLI account verification failed (exit {ExitCode}): {Stderr}",
                accountResult?.ExitCode ?? -1,
                (accountResult?.StandardError ?? string.Empty).Trim());
            return (false, null, null);
        }

        if (!TryParseAccountInfo(accountResult.StandardOutput, out var actualTenantId, out var accountUpn, out var accountOid))
        {
            logger.LogWarning("Azure CLI 'az account show' returned unreadable or missing tenantId.");
            return (false, null, null);
        }

        if (!string.Equals(actualTenantId, canonicalTenantId, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning(
                "Azure CLI active tenant '{ActualTenant}' does not match expected setup tenant '{ExpectedTenant}'. " +
                "Run 'az login --tenant {ExpectedTenant}' or set {EnvVar}=true for an isolated session.",
                actualTenantId,
                canonicalTenantId,
                canonicalTenantId,
                IsolatedSessionEnvVar);
            return (false, accountUpn, accountOid);
        }

        return (true, accountUpn, accountOid);
    }

    /// <summary>
    /// Executes an in-process Graph GET request using the exact validated bearer token bound to this session.
    /// </summary>
    public async Task<FallbackHttpResult> ExecuteGraphGetAsync(string url, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureTokenNotExpired();
        EnsureUrlMatchesBoundResource(url);

        if (_httpClient is null)
            throw new InvalidOperationException("Fallback HTTP client is not initialized.");

        try
        {
            using var response = await _httpClient.GetAsync(url, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            var statusCode = (int)response.StatusCode;
            var error = response.IsSuccessStatusCode
                ? string.Empty
                : string.IsNullOrWhiteSpace(body)
                    ? $"HTTP {statusCode} {response.ReasonPhrase}".TrimEnd()
                    : body;

            return new FallbackHttpResult(response.IsSuccessStatusCode, statusCode, body, error);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            // HttpClient timeout throws TaskCanceledException when ct was not cancelled; report failure rather than user cancellation.
            _logger.LogWarning("Fallback Graph GET {Url} timed out: {Message}", url, ex.Message);
            return new FallbackHttpResult(false, 0, string.Empty, $"Request timed out: {ex.Message}");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Fallback Graph GET {Url} failed with transport error: {Message}", url, ex.Message);
            return new FallbackHttpResult(false, 0, string.Empty, ex.Message);
        }
    }

    /// <summary>
    /// Executes an in-process Graph POST/PATCH request using the exact validated bearer token bound to this session.
    /// </summary>
    public async Task<bool> ExecuteGraphWithBodyAsync(
        string method,
        string url,
        string bodyJson,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureTokenNotExpired();
        EnsureUrlMatchesBoundResource(url);

        if (_httpClient is null)
            throw new InvalidOperationException("Fallback HTTP client is not initialized.");

        try
        {
            using var content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
            using var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = content };
            using var response = await _httpClient.SendAsync(request, ct);

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                _logger.LogWarning(
                    "Fallback Graph {Method} {Url} failed (HTTP {StatusCode}): {Error}",
                    method, url, (int)response.StatusCode, body.Trim());
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning("Fallback Graph {Method} {Url} timed out: {Message}", method, url, ex.Message);
            return false;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Fallback Graph {Method} {Url} failed with transport error: {Message}", method, url, ex.Message);
            return false;
        }
    }

    private async Task<bool> VerifyAndBindSessionAsync(CancellationToken ct, DateTimeOffset? utcNow)
    {
        // Step 1: Verify active az account tenant (initiating isolated login if configured with an empty session dir).
        var (tenantMatches, accountUpn, accountOid) = await VerifyActiveAccountDetailsAsync(
            _executor, ExpectedTenantId, _logger, ct, EnvironmentOverrides);

        if (!tenantMatches && IsIsolatedConfigDir)
        {
            var azureCloudName = ResolveAzureCloudName(ExpectedResource);
            if (!string.Equals(azureCloudName, "AzureCloud", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation(
                    "Setting isolated Azure CLI session cloud to {CloudName} for resource {Resource}...",
                    azureCloudName,
                    ExpectedResource);
                var cloudSetResult = await ExecuteAzCommandAsync(
                    _executor,
                    $"cloud set --name {azureCloudName}",
                    EnvironmentOverrides,
                    ct);

                if (cloudSetResult is null || !cloudSetResult.Success)
                {
                    _logger.LogWarning(
                        "Failed to set isolated Azure CLI cloud to {CloudName} (exit {ExitCode}).",
                        azureCloudName,
                        cloudSetResult?.ExitCode ?? -1);
                    return false;
                }
            }

            _logger.LogInformation(
                "Initializing isolated Azure CLI fallback session for tenant {TenantId}...",
                ExpectedTenantId);
            // --allow-no-subscriptions lets Entra admins without Azure subscriptions sign into the isolated session.
            var loginResult = await ExecuteAzCommandAsync(
                _executor,
                $"login --tenant {ExpectedTenantId} --allow-no-subscriptions",
                EnvironmentOverrides,
                ct);

            if (loginResult is null || !loginResult.Success)
            {
                _logger.LogWarning(
                    "Isolated Azure CLI login failed for tenant {TenantId} (exit {ExitCode}).",
                    ExpectedTenantId, loginResult?.ExitCode ?? -1);
                return false;
            }

            (tenantMatches, accountUpn, accountOid) = await VerifyActiveAccountDetailsAsync(
                _executor, ExpectedTenantId, _logger, ct, EnvironmentOverrides);
        }

        if (!tenantMatches)
            return false;

        // Step 2: Acquire a tenant- and resource-bound token and validate its JWT claims without logging the token.
        var tokenResult = await ExecuteAzCommandAsync(
            _executor,
            $"account get-access-token --tenant {ExpectedTenantId} --resource {ExpectedResource} --query accessToken -o tsv",
            EnvironmentOverrides,
            ct);

        if (tokenResult is null || !tokenResult.Success || string.IsNullOrWhiteSpace(tokenResult.StandardOutput))
        {
            _logger.LogWarning(
                "Failed to acquire tenant-bound Azure CLI access token for tenant {TenantId} and resource {Resource} (exit {ExitCode}).",
                ExpectedTenantId, ExpectedResource, tokenResult?.ExitCode ?? -1);
            return false;
        }

        var rawToken = tokenResult.StandardOutput.ReplaceLineEndings(string.Empty).Trim();
        var validation = AzCliTokenValidator.ValidateToken(
            rawToken,
            ExpectedTenantId,
            ExpectedResource,
            utcNow: utcNow,
            expectedAccountUpn: accountUpn,
            expectedAccountOid: accountOid);

        if (!validation.IsValid)
        {
            _logger.LogWarning("Azure CLI fallback token validation failed: {Reason}", validation.ErrorMessage);
            return false;
        }

        TokenExpiresOnUtc = validation.ExpiresOnUtc!.Value;
        AccountUpn = validation.UserPrincipalName ?? accountUpn;

        // Step 3: Bind an in-process HttpClient directly to the validated token so no TOCTOU replay via az rest exists.
        _httpClient = CreateBoundHttpClient(rawToken);

        _logger.LogDebug(
            "Validated Azure CLI fallback session {SessionId} (tenant: {TenantId}, aud: {Audience}, isolated: {Isolated}, exp: {Expires:u})",
            SessionId,
            validation.TenantId,
            validation.Audience,
            IsIsolatedConfigDir,
            TokenExpiresOnUtc);

        return true;
    }

    internal static string ResolveAzureCloudName(string expectedResource)
    {
        if (Uri.TryCreate(expectedResource.Trim(), UriKind.Absolute, out var uri) &&
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(uri.Host, "graph.microsoft.us", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Host, "dod-graph.microsoft.us", StringComparison.OrdinalIgnoreCase))
            {
                return "AzureUSGovernment";
            }

            if (string.Equals(uri.Host, "microsoftgraph.chinacloudapi.cn", StringComparison.OrdinalIgnoreCase))
            {
                return "AzureChinaCloud";
            }
        }

        return "AzureCloud";
    }

    private HttpClient CreateBoundHttpClient(string validatedToken)
    {
        if (_injectedHandler is not null)
        {
            // Keep caller-owned test handler alive so tests can inspect requests after session disposal.
            var testClient = new HttpClient(_injectedHandler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(2) };
            testClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", validatedToken);
            testClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return testClient;
        }

        return HttpClientFactory.CreateAuthenticatedClient(validatedToken, correlationId: SessionId);
    }

    private void EnsureTokenNotExpired()
    {
        if (TokenExpiresOnUtc != default && TokenExpiresOnUtc <= DateTimeOffset.UtcNow)
        {
            throw new InvalidOperationException(
                $"Azure CLI fallback session token expired at {TokenExpiresOnUtc:u}. Re-authenticate and retry.");
        }
    }

    private void EnsureUrlMatchesBoundResource(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var targetUri) ||
            !Uri.TryCreate(ExpectedResource, UriKind.Absolute, out var resourceUri) ||
            !string.Equals(targetUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(targetUri.GetLeftPart(UriPartial.Authority), resourceUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Refusing to send session-bound bearer token to unexpected target URL '{url}'.");
        }
    }

    private static Task<CommandResult> ExecuteAzCommandAsync(
        CommandExecutor executor,
        string arguments,
        IReadOnlyDictionary<string, string?>? environmentOverrides,
        CancellationToken ct)
    {
        // Preserve 6-arg ExecuteAsync dispatch when no env overrides are needed so existing mocks stay intact.
        return environmentOverrides is { Count: > 0 }
            ? executor.ExecuteAsync(
                "az",
                arguments,
                workingDirectory: null,
                captureOutput: true,
                suppressErrorLogging: true,
                cancellationToken: ct,
                environmentOverrides: environmentOverrides)
            : executor.ExecuteAsync(
                "az",
                arguments,
                workingDirectory: null,
                captureOutput: true,
                suppressErrorLogging: true,
                cancellationToken: ct);
    }

    private static bool TryParseAccountInfo(
        string? stdout,
        out string canonicalTenantId,
        out string? accountUpn,
        out string? accountOid)
    {
        canonicalTenantId = string.Empty;
        accountUpn = null;
        accountOid = null;

        if (string.IsNullOrWhiteSpace(stdout))
            return false;

        try
        {
            var cleaned = JsonDeserializationHelper.CleanAzureCliJsonOutput(stdout);
            if (string.IsNullOrWhiteSpace(cleaned))
                return false;

            using var doc = JsonDocument.Parse(cleaned);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (!doc.RootElement.TryGetProperty("tenantId", out var tenantEl) ||
                tenantEl.ValueKind != JsonValueKind.String ||
                !CommandArgumentGuard.TryCanonicalizeGuid(tenantEl.GetString(), out canonicalTenantId))
            {
                return false;
            }

            if (doc.RootElement.TryGetProperty("user", out var userEl) &&
                userEl.ValueKind == JsonValueKind.Object)
            {
                var isServicePrincipal =
                    userEl.TryGetProperty("type", out var typeEl) &&
                    typeEl.ValueKind == JsonValueKind.String &&
                    string.Equals(typeEl.GetString(), "servicePrincipal", StringComparison.OrdinalIgnoreCase);

                if (!isServicePrincipal &&
                    userEl.TryGetProperty("name", out var nameEl) &&
                    nameEl.ValueKind == JsonValueKind.String)
                {
                    accountUpn = nameEl.GetString();
                }

                // Extract optional directory object ID when present in account metadata without extra subprocesses.
                foreach (var oidProperty in new[] { "oid", "objectId", "id" })
                {
                    if (userEl.TryGetProperty(oidProperty, out var oidEl) &&
                        oidEl.ValueKind == JsonValueKind.String &&
                        CommandArgumentGuard.TryCanonicalizeGuid(oidEl.GetString(), out var canonicalOid))
                    {
                        accountOid = canonicalOid;
                        break;
                    }
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string CreateOwnerOnlySessionDirectory(string sessionId)
    {
        var path = Path.Combine(Path.GetTempPath(), $"a365-az-session-{sessionId}");
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        else
        {
            Directory.CreateDirectory(path);
        }

        return path;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _httpClient?.Dispose();
        _httpClient = null;

        try
        {
            if (Directory.Exists(SessionDirectory))
            {
                Directory.Delete(SessionDirectory, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Best-effort cleanup of fallback session directory {Dir} failed.", SessionDirectory);
        }
    }
}
