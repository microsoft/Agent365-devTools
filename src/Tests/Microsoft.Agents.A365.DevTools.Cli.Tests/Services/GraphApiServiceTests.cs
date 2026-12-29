// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using System.Net.Http;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Services;

public class GraphApiServiceTests
{
    private readonly ILogger<GraphApiService> _mockLogger;
    private readonly CommandExecutor _mockExecutor;
    private readonly IMicrosoftGraphTokenProvider _mockTokenProvider;

    public GraphApiServiceTests()
    {
        _mockLogger = Substitute.For<ILogger<GraphApiService>>();
        var mockExecutorLogger = Substitute.For<ILogger<CommandExecutor>>();
        _mockExecutor = Substitute.ForPartsOf<CommandExecutor>(mockExecutorLogger);
        _mockTokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
    }

    [Fact]
    public async Task ClearTokenCacheAsync_ClearsProviderAndAuthenticationCaches()
    {
        // Arrange
        var authService = FakeAuth();
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            authService,
            tokenProvider: _mockTokenProvider);

        // Act
        await service.ClearTokenCacheAsync();

        // Assert
        _mockTokenProvider.Received(1).ClearTokenCache();
        await authService.Received(1).ClearTokenCacheAsync();
    }


    [Fact]
    public async Task GetClientAppAccessTokenAsync_PassesExplicitClientIdAndScopesToTokenProvider()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string clientAppId = "f54280f4-395e-4ea8-9e48-bf2d4952aa14";
        const string graphBaseUrl = "https://graph.microsoft.us";
        const string authorityHost = "https://login.microsoftonline.us";
        var expectedScopes = new[] { "User.Read", "Application.Read.All" };
        string? capturedClientAppId = null;
        string[]? capturedScopes = null;

        _mockTokenProvider.GetMgGraphAccessTokenAsync(
                tenantId,
                Arg.Do<IEnumerable<string>>(scopes => capturedScopes = scopes.ToArray()),
                useDeviceCode: false,
                clientAppId: Arg.Do<string?>(id => capturedClientAppId = id),
                ct: Arg.Any<CancellationToken>(),
                loginHint: null,
                forceRefresh: false,
                graphBaseUrl: graphBaseUrl,
                authorityHost: authorityHost)
            .Returns("first-party-token");
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            FakeAuth(),
            tokenProvider: _mockTokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            graphBaseUrl: graphBaseUrl)
        {
            AuthorityHost = authorityHost
        };

        var token = await service.GetClientAppAccessTokenAsync(
            tenantId, clientAppId, expectedScopes);

        token.Should().Be("first-party-token");
        capturedClientAppId.Should().Be(clientAppId,
            because: "the token scp claim is authoritative only when the token was issued to the first-party client being validated");
        capturedScopes.Should().BeEquivalentTo(expectedScopes,
            because: "authorization validation must request the exact delegated scopes that will be checked in the token scp claim");
    }

    [Fact]
    public async Task GraphPostWithResponseAsync_Returns_Success_And_ParsesJson()
    {
        // Arrange
        var handler = new TestHttpMessageHandler();
        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());

        executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var cmd = callInfo.ArgAt<string>(0);
                var args = callInfo.ArgAt<string>(1);
                if (cmd == "az" && args != null && args.StartsWith("account show", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "{}", StandardError = string.Empty });
                if (cmd == "az" && args != null && args.Contains("get-access-token", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "fake-token", StandardError = string.Empty });
                return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = string.Empty, StandardError = string.Empty });
            });

        var service = new GraphApiService(logger, executor, FakeAuth(), handler, loginHintResolver: () => Task.FromResult<string?>(null));

        // Queue successful POST with JSON body
        var bodyObj = new { result = "ok" };
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(bodyObj))
        });

        // Act
        var resp = await service.GraphPostWithResponseAsync("tid", "/v1.0/some/path", new { a = 1 });

        // Assert
        resp.IsSuccess.Should().BeTrue();
        resp.StatusCode.Should().Be((int)HttpStatusCode.OK);
        resp.Body.Should().NotBeNullOrWhiteSpace();
        resp.Json.Should().NotBeNull();
        resp.Json!.RootElement.GetProperty("result").GetString().Should().Be("ok");
    }


    [Fact]
    public async Task GraphPostWithResponseAsync_Returns_Failure_With_Body()
    {
        // Arrange
        var handler = new TestHttpMessageHandler();
        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());

        executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var cmd = callInfo.ArgAt<string>(0);
                var args = callInfo.ArgAt<string>(1);
                if (cmd == "az" && args != null && args.StartsWith("account show", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "{}", StandardError = string.Empty });
                if (cmd == "az" && args != null && args.Contains("get-access-token", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "fake-token", StandardError = string.Empty });
                return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = string.Empty, StandardError = string.Empty });
            });

        var service = new GraphApiService(logger, executor, FakeAuth(), handler, loginHintResolver: () => Task.FromResult<string?>(null));

        // Queue failing POST with JSON error body
        var errorBody = new { error = new { code = "Authorization_RequestDenied", message = "Insufficient privileges" } };
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent(JsonSerializer.Serialize(errorBody))
        });

        // Act
        var resp = await service.GraphPostWithResponseAsync("tid", "/v1.0/some/path", new { a = 1 });

        // Assert
        resp.IsSuccess.Should().BeFalse();
        resp.StatusCode.Should().Be((int)HttpStatusCode.Forbidden);
        resp.Body.Should().Contain("Insufficient privileges");
        resp.Json.Should().NotBeNull();
        resp.Json!.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("Authorization_RequestDenied");
    }

    [Fact]
    public async Task LookupServicePrincipalAsync_DoesNotIncludeConsistencyLevelHeader()
    {
        // This test verifies that the ConsistencyLevel header is NOT sent during service principal lookup.
        // Per Graph docs, servicePrincipal $filter=appId eq is "Default+Advanced" — it works without
        // ConsistencyLevel. Adding it caused HTTP 400 "One or more headers are invalid" in some scenarios.
        // Regression test for issue discovered on 2025-12-19.

        // Arrange
        HttpRequestMessage? capturedRequest = null;
        var handler = new CapturingHttpMessageHandler((req) => capturedRequest = req);
        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());

        // Mock az CLI token acquisition to return a valid token
        executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var cmd = callInfo.ArgAt<string>(0);
                var args = callInfo.ArgAt<string>(1);
                
                // Simulate az account show - logged in
                if (cmd == "az" && args != null && args.StartsWith("account show", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new CommandResult 
                    { 
                        ExitCode = 0, 
                        StandardOutput = JsonSerializer.Serialize(new { tenantId = "tenant-123" }), 
                        StandardError = string.Empty 
                    });
                }
                
                // Simulate az account get-access-token -> return token
                if (cmd == "az" && args != null && args.Contains("get-access-token", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new CommandResult 
                    { 
                        ExitCode = 0, 
                        StandardOutput = "fake-graph-token-12345", 
                        StandardError = string.Empty 
                    });
                }
                
                // Default: success
                return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = string.Empty, StandardError = string.Empty });
            });

        // Create GraphApiService with our capturing handler
        var service = new GraphApiService(logger, executor, FakeAuth(), handler, loginHintResolver: () => Task.FromResult<string?>(null));

        // Queue response for service principal lookup
        const string appId = "11111111-1111-1111-1111-111111111111";
        var spResponse = new { value = new[] { new { id = "sp-object-id-123", appId } } };
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(spResponse))
        });

        // Act - Call a public method that internally uses LookupServicePrincipalAsync
        var result = await service.LookupServicePrincipalByAppIdAsync("tenant-123", appId);

        // Assert
        result.Should().NotBeNull("service principal lookup should succeed");
        capturedRequest.Should().NotBeNull("should have captured the HTTP request");
        
        // Verify this is indeed a service principal lookup request
        capturedRequest!.Method.Should().Be(HttpMethod.Get);
        capturedRequest.RequestUri.Should().NotBeNull();
        capturedRequest.RequestUri!.AbsolutePath.Should().Contain("servicePrincipals");
        capturedRequest.RequestUri.Query.Should().Contain("$filter");
        
        // Verify the ConsistencyLevel header is NOT present on the service principal lookup request
        capturedRequest.Headers.Contains("ConsistencyLevel").Should().BeFalse(
            "ConsistencyLevel header should NOT be present for simple service principal lookup queries. " +
            "Per Graph docs, appId eq is Default+Advanced and does not require this header.");
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task LookupServicePrincipalByAppIdWithResponseAsync_WhenGraphFails_PreservesOperationalFailure(
        HttpStatusCode statusCode)
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(
                """{"error":{"code":"RequestFailed","message":"lookup failed"}}""")
        });

        string[]? requestedScopes = null;
        string? requestedClientAppId = null;
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(),
                Arg.Do<IEnumerable<string>>(scopes => requestedScopes = scopes.ToArray()),
                Arg.Any<bool>(),
                Arg.Do<string?>(clientAppId => requestedClientAppId = clientAppId),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>(),
                Arg.Any<bool>())
            .Returns("fake-token");
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            FakeAuth(),
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0))
        {
            CustomClientAppId = AuthenticationConstants.WellKnownClientAppId
        };

        var result = await service.LookupServicePrincipalByAppIdWithResponseAsync(
            "tenant-123", AuthenticationConstants.WellKnownClientAppId);

        result.IsSuccess.Should().BeFalse(
            because: "an HTTP failure must not be represented as a successful empty service-principal query");
        result.StatusCode.Should().Be((int)statusCode,
            because: "the original Graph status must be preserved for authorization and retry diagnostics");
        result.FailureReason.Should().Contain($"HTTP {(int)statusCode}",
            because: "operators need the Graph status to distinguish authorization failures from transient failures");
        requestedScopes.Should().BeNull(
            because: "presence discovery must not request a scoped token from the app being probed — that app may not exist, so its token could never be acquired");
        requestedClientAppId.Should().BeNull(
            because: "presence discovery must authenticate ambiently, never as the client app whose existence is in question");
    }

    [Fact]
    public async Task GraphGetAsync_AmbientMode_IgnoresResolvedClientAppAndRequestedScopes()
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"value":[]}""")
        });

        string? requestedClientAppId = null;
        string[]? requestedScopes = null;
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(),
                Arg.Do<IEnumerable<string>>(scopes => requestedScopes = scopes.ToArray()),
                Arg.Any<bool>(),
                Arg.Do<string?>(clientAppId => requestedClientAppId = clientAppId),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>(),
                Arg.Any<bool>())
            .Returns("custom-app-token");
        var authService = FakeAuth();
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            authService,
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0))
        {
            CustomClientAppId = "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6"
        };

        using var result = await service.GraphGetAsync(
            "tenant-123",
            "/v1.0/applications?$select=id",
            CancellationToken.None,
            [AuthenticationConstants.ApplicationReadAllScope],
            GraphAuthenticationMode.Ambient);

        result.Should().NotBeNull(
            because: "the ambient bootstrap identity must be able to diagnose an underconfigured custom app");
        requestedClientAppId.Should().BeNull(
            because: "ambient metadata reads must never request a token from the app being diagnosed");
        requestedScopes.Should().BeNull(
            because: "Application.Read.All must not be requested through the underconfigured custom app");
        await authService.ReceivedWithAnyArgs(1).GetAccessTokenAsync(
            default!, default, default, default, default, default, default, default);
    }

    [Fact]
    public async Task GetOauth2PermissionGrantsAsync_WhenGraphReturnsForbidden_UsesAmbientAuthAndThrowsWithStatus()
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent(
                """{"error":{"code":"Authorization_RequestDenied","message":"Insufficient privileges"}}""")
        });
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        var authService = FakeAuth();
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            authService,
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0))
        {
            CustomClientAppId = AuthenticationConstants.WellKnownClientAppId
        };

        Func<Task> act = async () => await service.GetOauth2PermissionGrantsAsync(
            "tenant-123",
            "blueprint-sp-object-id");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*HTTP 403 Forbidden*",
                because: "a denied administrative read must remain distinguishable from a successful empty grants response");
        await tokenProvider.DidNotReceiveWithAnyArgs().GetMgGraphAccessTokenAsync(
            default!, default!, default, default, default, default, default);
        await authService.ReceivedWithAnyArgs(1).GetAccessTokenAsync(
            default!, default, default, default, default, default, default, default);
    }

    [Fact]
    public async Task GetOauth2PermissionGrantsAsync_WhenTransportFails_ThrowsWithFailureReason()
    {
        using var handler = new ExceptionThrowingHttpMessageHandler(
            () => new HttpRequestException("connection reset"));
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            FakeAuth(),
            handler,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0));

        Func<Task> act = async () => await service.GetOauth2PermissionGrantsAsync(
            "tenant-123",
            "blueprint-sp-object-id");

        var exception = await act.Should().ThrowAsync<InvalidOperationException>(
            because: "a transport failure must remain distinguishable from a successful empty grants response");
        exception.Which.Message.Should().Contain("connection reset",
            because: "the status-zero Graph response reason is the only actionable transport diagnostic available to the operator");
        exception.Which.Message.Should().NotContain("HTTP 0",
            because: "status zero means no HTTP response was received and must not be rendered as a real protocol status");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"value\":{}}")]
    public async Task GetOauth2PermissionGrantsAsync_WhenTopLevelPayloadIsMalformed_Throws(string responseBody)
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseBody)
        });
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            FakeAuth(),
            handler,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0));

        Func<Task> act = async () => await service.GetOauth2PermissionGrantsAsync(
            "tenant-123",
            "blueprint-sp-object-id");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*invalid OAuth2 permission grants response*",
                because: "a successful response without an array-valued 'value' member is not authoritative evidence of zero grants");
    }

    [Fact]
    public async Task GetOauth2PermissionGrantsAsync_WhenGraphReturnsEmptyValue_UsesAmbientAuthAndReturnsEmptyList()
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"value":[]}""")
        });
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        var authService = FakeAuth();
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            authService,
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0))
        {
            CustomClientAppId = AuthenticationConstants.WellKnownClientAppId
        };

        var grants = await service.GetOauth2PermissionGrantsAsync(
            "tenant-123",
            "blueprint-sp-object-id");

        grants.Should().BeEmpty(
            because: "a successful Graph response with an empty value array is authoritative evidence that no grants exist");
        await tokenProvider.DidNotReceiveWithAnyArgs().GetMgGraphAccessTokenAsync(
            default!, default!, default, default, default, default, default);
        await authService.ReceivedWithAnyArgs(1).GetAccessTokenAsync(
            default!, default, default, default, default, default, default, default);
    }

    [Fact]
    public void GetOauth2PermissionGrantsAsync_PreservesOriginalPublicVirtualSignature()
    {
        var method = typeof(GraphApiService).GetMethod(
            nameof(GraphApiService.GetOauth2PermissionGrantsAsync),
            [typeof(string), typeof(string), typeof(CancellationToken)]);

        method.Should().NotBeNull(
            because: "existing callers and NSubstitute setups depend on the original three-parameter CLR signature");
        method!.IsPublic.Should().BeTrue();
        method.IsVirtual.Should().BeTrue(
            because: "tests and downstream integrations substitute this administrative read API");
    }

    [Fact]
    public async Task GetOauth2PermissionGrantsAsync_WhenGraphReturnsMalformedGrant_Throws()
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"value":[{"resourceId":"11111111-1111-1111-1111-111111111111","scope":"User.Read"}]}""")
        });
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            FakeAuth(),
            handler,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0));

        Func<Task> act = async () => await service.GetOauth2PermissionGrantsAsync(
            "tenant-123",
            "blueprint-sp-object-id");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*invalid OAuth2 permission grant*",
                because: "a malformed grant row must not be silently converted into a partial permissions result");
    }

    [Fact]
    public async Task GetOauth2PermissionGrantsAsync_WhenResourceIdIsNotGuid_Throws()
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"value":[{"resourceId":"not-a-guid","scope":"User.Read","consentType":"AllPrincipals"}]}""")
        });
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            FakeAuth(),
            handler,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0));

        Func<Task> act = async () => await service.GetOauth2PermissionGrantsAsync(
            "tenant-123",
            "blueprint-sp-object-id");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*invalid OAuth2 permission grant*",
                because: "Graph resource identifiers must be GUIDs rather than arbitrary non-empty strings");
    }

    [Fact]
    public async Task GraphPatchAsync_AmbientMode_IgnoresResolvedClientAppAndRequestedScopes()
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NoContent));

        string? requestedClientAppId = null;
        string[]? requestedScopes = null;
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(),
                Arg.Do<IEnumerable<string>>(scopes => requestedScopes = scopes.ToArray()),
                Arg.Any<bool>(),
                Arg.Do<string?>(clientAppId => requestedClientAppId = clientAppId),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>(),
                Arg.Any<bool>())
            .Returns("custom-app-token");
        var authService = FakeAuth();
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            authService,
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0))
        {
            CustomClientAppId = "a1b2c3d4-e5f6-a7b8-c9d0-e1f2a3b4c5d6"
        };

        var result = await service.GraphPatchAsync(
            "tenant-123",
            "/v1.0/applications/application-object-id",
            new { isFallbackPublicClient = true },
            CancellationToken.None,
            [AuthenticationConstants.ApplicationReadAllScope],
            GraphAuthenticationMode.Ambient);

        result.Should().BeTrue(
            because: "repair mutations must use the ambient identity rather than depend on the app being repaired");
        requestedClientAppId.Should().BeNull(
            because: "ambient repairs must never acquire a token from the underconfigured custom app");
        requestedScopes.Should().BeNull(
            because: "requested custom-app scopes are intentionally ignored for ambient repairs");
        await authService.ReceivedWithAnyArgs(1).GetAccessTokenAsync(
            default!, default, default, default, default, default, default, default);
    }

    [Fact]
    public async Task LookupServicePrincipalByAppIdWithResponseAsync_UsesAmbientAuthEvenWhenProbingTheResolvedClientApp()
    {
        // Regression guard: authenticating as the app being probed makes an absent app report
        // NoAuth instead of a conclusive "not present", blocking the custom-app fallback.
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"value":[]}""")
        });
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        var authService = FakeAuth();
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            authService,
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0))
        {
            CustomClientAppId = AuthenticationConstants.WellKnownClientAppId
        };

        var result = await service.LookupServicePrincipalByAppIdWithResponseAsync(
            "tenant-123", AuthenticationConstants.WellKnownClientAppId);

        result.IsSuccess.Should().BeTrue(
            because: "the ambient identity can complete the query and report the app as conclusively absent");
        result.ServicePrincipalId.Should().BeNull();
        await tokenProvider.DidNotReceiveWithAnyArgs().GetMgGraphAccessTokenAsync(
            default!, default!, default, default, default, default, default);
        await authService.ReceivedWithAnyArgs(1).GetAccessTokenAsync(
            default!, default, default, default, default, default, default, default);
    }

    [Fact]
    public async Task LookupServicePrincipalByAppIdWithResponseAsync_WhenValidatingResolvedApp_UsesItsScopedToken()
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"value":[{"id":"first-party-sp-object-id"}]}""")
        });
        string[]? requestedScopes = null;
        string? requestedClientAppId = null;
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(),
                Arg.Do<IEnumerable<string>>(scopes => requestedScopes = scopes.ToArray()),
                Arg.Any<bool>(),
                Arg.Do<string?>(clientAppId => requestedClientAppId = clientAppId),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>(),
                Arg.Any<bool>())
            .Returns("first-party-token");
        var authService = FakeAuth();
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            authService,
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0))
        {
            CustomClientAppId = AuthenticationConstants.WellKnownClientAppId
        };

        var result = await service.LookupServicePrincipalByAppIdWithResponseAsync(
            "tenant-123",
            AuthenticationConstants.WellKnownClientAppId,
            authenticationMode: GraphAuthenticationMode.ResolvedClientApp);

        result.ServicePrincipalId.Should().Be(
            "first-party-sp-object-id",
            because: "validation must still query the resolved first-party service principal");
        requestedClientAppId.Should().Be(
            AuthenticationConstants.WellKnownClientAppId,
            because: "post-resolution validation must not depend on the ambient Graph PowerShell application");
        requestedScopes.Should().ContainSingle(
            because: "service-principal validation requires one delegated scope")
            .Which.Should().Be(
                AuthenticationConstants.ApplicationReadAllScope,
                because: "the resolved client token needs Application.Read.All for the service-principal query");
        await authService.DidNotReceiveWithAnyArgs().GetAccessTokenAsync(
            default!, default, default, default, default, default, default, default);
    }

    [Fact]
    public async Task LookupServicePrincipalByAppIdWithResponseAsync_WhenAmbientTokenUnavailable_ReportsNoAuth()
    {
        using var handler = new TestHttpMessageHandler();
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            FakeAuthReturning(null),
            handler,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0));

        var result = await service.LookupServicePrincipalByAppIdWithResponseAsync(
            "tenant-123", AuthenticationConstants.WellKnownClientAppId);

        result.IsSuccess.Should().BeFalse(
            because: "without an ambient token the presence query never ran and cannot prove absence");
        result.StatusCode.Should().Be(
            0,
            because: "no HTTP response exists when token acquisition fails before the request");
        result.FailureReason.Should().Contain(
            "NoAuth",
            because: "callers need to distinguish authentication failure from a successful empty lookup");
        handler.RequestCount.Should().Be(
            0,
            because: "Graph must not be called without an access token");
    }

    [Fact]
    public async Task LookupServicePrincipalByAppIdWithResponseAsync_WhenGraphReturnsEmptyArray_ReportsSuccessfulAbsence()
    {
        HttpRequestMessage? capturedRequest = null;
        using var handler = new CapturingHttpMessageHandler(request => capturedRequest = request);
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"value":[]}""")
        });
        var service = CreateServiceWithTokenProvider(handler);

        var result = await service.LookupServicePrincipalByAppIdWithResponseAsync(
            "tenant-123", AuthenticationConstants.WellKnownClientAppId);

        result.IsSuccess.Should().BeTrue(
            because: "only a successful Graph response with an empty value array proves that the service principal is absent");
        result.ServicePrincipalId.Should().BeNull(
            because: "an empty successful Graph result proves that no matching service principal exists");
        result.StatusCode.Should().Be((int)HttpStatusCode.OK,
            because: "absence is conclusive only when Graph successfully processed the lookup");
        capturedRequest.Should().NotBeNull(
            because: "the test must inspect the actual Graph request used for first-party resolution");
        capturedRequest!.RequestUri!.AbsolutePath.Should().EndWith(
            "/v1.0/servicePrincipals",
            because: "customer tenants may contain only the manager-created service principal and no tenant-local application object");
        capturedRequest.RequestUri.AbsolutePath.Should().NotContain(
            "/applications",
            because: "the first-party identity must never be resolved through tenant-local application registrations");
        Uri.UnescapeDataString(capturedRequest.RequestUri.Query).Should().Be(
            $"?$filter=appId eq '{AuthenticationConstants.WellKnownClientAppId}'&$select=id",
            because: "the service-principal query must target the exact well-known application ID and request only its object ID");
    }

    [Fact]
    public async Task LookupServicePrincipalByAppIdWithResponseAsync_WhenServicePrincipalExists_ReturnsObjectId()
    {
        HttpRequestMessage? capturedRequest = null;
        using var handler = new CapturingHttpMessageHandler(request => capturedRequest = request);
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"value":[{"id":"first-party-sp-object-id"}]}""")
        });
        var service = CreateServiceWithTokenProvider(handler);

        var result = await service.LookupServicePrincipalByAppIdWithResponseAsync(
            "tenant-123", AuthenticationConstants.WellKnownClientAppId);

        result.IsSuccess.Should().BeTrue(
            because: "a valid Graph response containing the service principal proves the first-party enterprise application is present");
        result.ServicePrincipalId.Should().Be("first-party-sp-object-id",
            because: "callers need the tenant service-principal object ID rather than a tenant-local application object");
        Uri.UnescapeDataString(capturedRequest!.RequestUri!.Query).Should().Be(
            $"?$filter=appId eq '{AuthenticationConstants.WellKnownClientAppId}'&$select=id",
            because: "the lookup must query the exact first-party appId through servicePrincipals");
    }

    [Fact]
    public async Task LookupServicePrincipalByAppIdWithResponseAsync_WhenResponseIsMalformed_ReportsFailure()
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"unexpected":[]}""")
        });
        var service = CreateServiceWithTokenProvider(handler);

        var result = await service.LookupServicePrincipalByAppIdWithResponseAsync(
            "tenant-123", AuthenticationConstants.WellKnownClientAppId);

        result.IsSuccess.Should().BeFalse(
            because: "an HTTP 200 without a value array cannot prove either service-principal presence or absence");
        result.FailureReason.Should().Contain("invalid service-principal lookup response",
            because: "malformed Graph data must remain distinguishable from a successful empty lookup");
    }

    [Fact]
    public async Task LookupServicePrincipalByAppIdWithResponseAsync_WhenAppIdIsInvalid_DoesNotSendRequest()
    {
        var requestSent = false;
        using var handler = new CapturingHttpMessageHandler(_ => requestSent = true);
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            FakeAuth(),
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null));

        var result = await service.LookupServicePrincipalByAppIdWithResponseAsync(
            "tenant-123", "not-a-guid");

        result.IsSuccess.Should().BeFalse(
            because: "user-controlled app IDs must be rejected before OData query construction");
        requestSent.Should().BeFalse(
            because: "invalid app IDs must never reach Microsoft Graph");
        await tokenProvider.DidNotReceiveWithAnyArgs().GetMgGraphAccessTokenAsync(
            default!, default!, default, default, default, default, default);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task LookupApplicationByAppIdWithResponseAsync_WhenGraphFails_PreservesOperationalFailure(
        HttpStatusCode statusCode)
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(
                """{"error":{"code":"RequestFailed","message":"lookup failed"}}""")
        });
        var service = CreateServiceWithTokenProvider(handler);

        var result = await service.LookupApplicationByAppIdWithResponseAsync(
            "tenant-123", "11111111-1111-1111-1111-111111111111");

        result.IsSuccess.Should().BeFalse(
            because: "a failed Graph request cannot prove that a configured custom application is absent");
        result.StatusCode.Should().Be((int)statusCode,
            because: "configuration resolution needs the original status to preserve custom IDs on inconclusive lookups");
        result.FailureReason.Should().Contain($"HTTP {(int)statusCode}",
            because: "operators need the Graph status to diagnose authorization and transient failures");
    }

    [Fact]
    public async Task LookupApplicationByAppIdWithResponseAsync_WhenGraphReturnsEmptyArray_ReportsSuccessfulAbsence()
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"value":[]}""")
        });
        var service = CreateServiceWithTokenProvider(handler);

        var result = await service.LookupApplicationByAppIdWithResponseAsync(
            "tenant-123", "11111111-1111-1111-1111-111111111111");

        result.IsSuccess.Should().BeTrue(
            because: "only a successful empty applications response proves that the configured custom app is absent");
        result.ApplicationId.Should().BeNull(
            because: "an empty applications result contains no matching custom application");
    }

    [Fact]
    public async Task GraphGetWithResponseAsync_WhenHttpClientTimesOut_ReturnsFailureInsteadOfThrowing()
    {
        // HttpClient surfaces its own timeout as TaskCanceledException with no cancellation
        // requested; treating it as a cancel would abort the command instead of reporting a
        // recoverable lookup failure.
        using var handler = new ExceptionThrowingHttpMessageHandler(
            () => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"));
        var service = CreateServiceWithTokenProvider(handler);

        var result = await service.GraphGetWithResponseAsync("tenant-123", "/v1.0/servicePrincipals");

        result.IsSuccess.Should().BeFalse(
            because: "a timed-out lookup is a failure result, not a caller cancellation");
        result.StatusCode.Should().Be(0,
            because: "no HTTP response was received, so no status can be reported");
    }

    [Fact]
    public async Task GraphGetWithResponseAsync_WhenCallerCancels_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        using var handler = new ExceptionThrowingHttpMessageHandler(() =>
        {
            cts.Cancel();
            return new TaskCanceledException("cancelled by caller", null, cts.Token);
        });
        var authService = Substitute.For<IAuthenticationService>();
        authService.GetAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("fake-token"));
        var service = new GraphApiService(
            _mockLogger,
            _mockExecutor,
            authService,
            handler,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0));

        var act = async () => await service.GraphGetWithResponseAsync(
            "tenant-123", "/v1.0/servicePrincipals", ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>(
            because: "Ctrl+C must abort the command rather than being converted into a misleading lookup failure");
    }

    [Theory]
    [InlineData("token-with-trailing-newline\n")]
    [InlineData("token-with-trailing-crlf\r\n")]
    [InlineData("token\nwith\nembedded\nnewlines")]
    [InlineData("token\r\nwith\r\nembedded\r\ncrlf")]
    [InlineData("token\rwith\rcarriage\rreturns")]
    [InlineData("\nleading-newline-token")]
    [InlineData("\r\nleading-crlf-token")]
    [InlineData("  token-with-whitespace  \n")]
    public async Task GraphGetAsync_SanitizesTokenWithNewlineCharacters(string tokenWithNewlines)
    {
        // This test verifies that tokens containing newline characters (\r, \n, \r\n)
        // are properly sanitized before being used in HTTP Authorization headers.
        // Without this fix, System.FormatException is thrown:
        // "New-line characters are not allowed in header values."
        // Regression test for newline character issue in token handling.

        // Arrange
        HttpRequestMessage? capturedRequest = null;
        var handler = new CapturingHttpMessageHandler((req) => capturedRequest = req);
        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());

        // Mock az CLI to return a token WITH newline characters (simulating real-world issue)
        executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var cmd = callInfo.ArgAt<string>(0);
                var args = callInfo.ArgAt<string>(1);

                if (cmd == "az" && args != null && args.StartsWith("account show", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new CommandResult
                    {
                        ExitCode = 0,
                        StandardOutput = "{}",
                        StandardError = string.Empty
                    });
                }

                if (cmd == "az" && args != null && args.Contains("get-access-token", StringComparison.OrdinalIgnoreCase))
                {
                    // Return token WITH newline characters - this simulates the real-world issue
                    return Task.FromResult(new CommandResult
                    {
                        ExitCode = 0,
                        StandardOutput = tokenWithNewlines,
                        StandardError = string.Empty
                    });
                }

                return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = string.Empty, StandardError = string.Empty });
            });

        var service = new GraphApiService(logger, executor, FakeAuth(), handler, loginHintResolver: () => Task.FromResult<string?>(null));

        // Queue a successful response
        using var queuedResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"value\":[]}")
        };
        handler.QueueResponse(queuedResponse);

        // Act - This should NOT throw FormatException even with newlines in token
        var result = await service.GraphGetAsync("tenant-123", "/v1.0/me");

        // Assert
        capturedRequest.Should().NotBeNull("HTTP request should have been sent");
        capturedRequest!.Headers.Authorization.Should().NotBeNull("Authorization header should be set");
        capturedRequest.Headers.Authorization!.Scheme.Should().Be("Bearer");

        // The token in the header should NOT contain any newline characters
        var actualToken = capturedRequest.Headers.Authorization.Parameter;
        actualToken.Should().NotBeNull();
        actualToken.Should().NotContain("\r", "Token should not contain carriage return characters");
        actualToken.Should().NotContain("\n", "Token should not contain newline characters");
        actualToken.Should().NotStartWith(" ", "Token should not have leading whitespace");
        actualToken.Should().NotEndWith(" ", "Token should not have trailing whitespace");
    }

    [Fact]
    public async Task GraphGetAsync_TokenFromTokenProvider_SanitizesNewlines()
    {
        // This test verifies that tokens from IMicrosoftGraphTokenProvider are also sanitized.
        // The token provider path uses a different code branch in EnsureGraphHeadersAsync.

        // Arrange
        HttpRequestMessage? capturedRequest = null;
        var handler = new CapturingHttpMessageHandler((req) => capturedRequest = req);
        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();

        // Mock token provider to return a token WITH embedded newlines
        tokenProvider.GetMgGraphAccessTokenAsync(
            Arg.Any<string>(),
            Arg.Any<IEnumerable<string>>(),
            Arg.Any<bool>(),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<string?>())
            .Returns("token-from-provider\r\nwith-embedded-newlines\n");

        var service = new GraphApiService(logger, executor, FakeAuth(), handler, tokenProvider, loginHintResolver: () => Task.FromResult<string?>(null));

        // Queue a successful response
        using var queuedResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"value\":[]}")
        };
        handler.QueueResponse(queuedResponse);

        // Act - Call with scopes to trigger token provider path
        var result = await service.GraphGetAsync("tenant-123", "/v1.0/me", default, new[] { "User.Read" });

        // Assert
        capturedRequest.Should().NotBeNull("HTTP request should have been sent");
        capturedRequest!.Headers.Authorization.Should().NotBeNull("Authorization header should be set");

        var actualToken = capturedRequest.Headers.Authorization!.Parameter;
        actualToken.Should().NotBeNull();
        actualToken.Should().NotContain("\r", "Token should not contain carriage return characters");
        actualToken.Should().NotContain("\n", "Token should not contain newline characters");
    }


    #region GetServicePrincipalDisplayNameAsync Tests

    [Fact]
    public async Task GetServicePrincipalDisplayNameAsync_SuccessfulLookup_ReturnsDisplayName()
    {
        // Arrange
        using var handler = new TestHttpMessageHandler();
        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());

        // Mock az CLI token acquisition
        executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var cmd = callInfo.ArgAt<string>(0);
                var args = callInfo.ArgAt<string>(1);
                if (cmd == "az" && args != null && args.StartsWith("account show", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "{}", StandardError = string.Empty });
                if (cmd == "az" && args != null && args.Contains("get-access-token", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "fake-token", StandardError = string.Empty });
                return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = string.Empty, StandardError = string.Empty });
            });

        var service = new GraphApiService(logger, executor, FakeAuth(), handler, loginHintResolver: () => Task.FromResult<string?>(null));

        // Queue successful response with Microsoft Graph service principal
        var spResponse = new { value = new[] { new { displayName = "Microsoft Graph" } } };
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(spResponse))
        });

        // Act
        var displayName = await service.GetServicePrincipalDisplayNameAsync("tenant-123", "00000003-0000-0000-c000-000000000000");

        // Assert
        displayName.Should().Be("Microsoft Graph");
    }

    [Fact]
    public async Task GetServicePrincipalDisplayNameAsync_ServicePrincipalNotFound_ReturnsNull()
    {
        // Arrange
        using var handler = new TestHttpMessageHandler();
        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());

        executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var cmd = callInfo.ArgAt<string>(0);
                var args = callInfo.ArgAt<string>(1);
                if (cmd == "az" && args != null && args.StartsWith("account show", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "{}", StandardError = string.Empty });
                if (cmd == "az" && args != null && args.Contains("get-access-token", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "fake-token", StandardError = string.Empty });
                return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = string.Empty, StandardError = string.Empty });
            });

        var service = new GraphApiService(logger, executor, FakeAuth(), handler, loginHintResolver: () => Task.FromResult<string?>(null));

        // Queue response with empty array (service principal not found)
        var spResponse = new { value = Array.Empty<object>() };
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(spResponse))
        });

        // Act
        var displayName = await service.GetServicePrincipalDisplayNameAsync("tenant-123", "12345678-1234-1234-1234-123456789012");

        // Assert
        displayName.Should().BeNull("service principal with unknown appId should not be found");
    }

    [Fact]
    public async Task GetServicePrincipalDisplayNameAsync_NullResponse_ReturnsNull()
    {
        // Arrange
        using var handler = new TestHttpMessageHandler();
        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());

        executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var cmd = callInfo.ArgAt<string>(0);
                var args = callInfo.ArgAt<string>(1);
                if (cmd == "az" && args != null && args.StartsWith("account show", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "{}", StandardError = string.Empty });
                if (cmd == "az" && args != null && args.Contains("get-access-token", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "fake-token", StandardError = string.Empty });
                return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = string.Empty, StandardError = string.Empty });
            });

        var service = new GraphApiService(logger, executor, FakeAuth(), handler, loginHintResolver: () => Task.FromResult<string?>(null));

        // Queue error response (simulating network error or Graph API error)
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("Internal Server Error")
        });

        // Act
        var displayName = await service.GetServicePrincipalDisplayNameAsync("tenant-123", "00000003-0000-0000-c000-000000000000");

        // Assert
        displayName.Should().BeNull("failed Graph API call should return null");
    }

    [Fact]
    public async Task GetServicePrincipalDisplayNameAsync_MissingDisplayNameProperty_ReturnsNull()
    {
        // Arrange
        using var handler = new TestHttpMessageHandler();
        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());

        executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var cmd = callInfo.ArgAt<string>(0);
                var args = callInfo.ArgAt<string>(1);
                if (cmd == "az" && args != null && args.StartsWith("account show", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "{}", StandardError = string.Empty });
                if (cmd == "az" && args != null && args.Contains("get-access-token", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "fake-token", StandardError = string.Empty });
                return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = string.Empty, StandardError = string.Empty });
            });

        var service = new GraphApiService(logger, executor, FakeAuth(), handler, loginHintResolver: () => Task.FromResult<string?>(null));

        // Queue response with malformed object (missing displayName)
        var spResponse = new { value = new[] { new { id = "sp-id-123", appId = "00000003-0000-0000-c000-000000000000" } } };
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(spResponse))
        });

        // Act
        var displayName = await service.GetServicePrincipalDisplayNameAsync("tenant-123", "00000003-0000-0000-c000-000000000000");

        // Assert
        displayName.Should().BeNull("malformed response missing displayName should return null");
    }

    #endregion

    #region IsCurrentUserAdminAsync

    // Role checks now decode the wids claim from the MSAL access token instead of calling Graph.
    // Tests provide a fake JWT with the appropriate wids array via FakeAuthReturning().

    private static string BuildJwtWithWids(params string[] wids)
    {
        var payloadJson = System.Text.Json.JsonSerializer.Serialize(new { wids });
        var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(payloadJson))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"eyJhbGciOiJub25lIn0.{b64}.";
    }

    private static IAuthenticationService FakeAuthReturning(string? token)
    {
        var mock = Substitute.For<IAuthenticationService>();
        mock.GetAccessTokenAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
            Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>())
            .Returns(Task.FromResult<string>(token!));
        return mock;
    }

    private static GraphApiService CreateServiceWithWids(TestHttpMessageHandler handler, params string[] roleWids)
    {
        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        var jwt = BuildJwtWithWids(roleWids);
        // CheckDirectoryRoleAsync now requires the token to come from _tokenProvider (the path
        // that uses the custom client app's clientId — the only app with the `wids` optional
        // claim configured). The previous AuthenticationService-based mock would not be hit by
        // the production code path.
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<bool>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(jwt);
        return new GraphApiService(logger, executor, FakeAuthReturning(jwt), handler, tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0));
    }

    private static GraphApiService CreateServiceWithNullAuth(TestHttpMessageHandler handler)
    {
        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        // Simulate token acquisition failure on the token-provider path (the path
        // CheckDirectoryRoleAsync now uses).
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<bool>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns((string?)null);
        return new GraphApiService(logger, executor, FakeAuthReturning(null), handler, tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0));
    }

    [Fact]
    public async Task GetGraphAccessTokenAsync_WithDeviceCodeAndTokenProvider_RoutesThroughTheProviderSoTheCacheIsReadFirst()
    {
        using var handler = new TestHttpMessageHandler();
        var auth = Substitute.For<IAuthenticationService>();
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<bool>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<bool>())
            .Returns(Task.FromResult<string?>("fake-token"));

        var service = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            auth, handler, tokenProvider, loginHintResolver: () => Task.FromResult<string?>(null));

        var token = await service.GetGraphAccessTokenAsync("tenant-123", useDeviceCode: true);

        token.Should().Be("fake-token");
        await tokenProvider.Received(1).GetMgGraphAccessTokenAsync(
            "tenant-123", Arg.Any<IEnumerable<string>>(), true, null,
            Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<bool>());
        await auth.DidNotReceiveWithAnyArgs().GetAccessTokenAsync(
            default!, default, default, default, default, default, default, default);
    }

    [Fact]
    public async Task GetGraphAccessTokenAsync_WithoutDeviceCode_StillUsesTheAuthenticationServiceEvenWhenAProviderExists()
    {
        // Every pre-existing caller uses the default useDeviceCode: false. This pins that the
        // device-code routing cannot divert them onto the token-provider path.
        using var handler = new TestHttpMessageHandler();
        var auth = Substitute.For<IAuthenticationService>();
        auth.GetAccessTokenAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
            Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("fake-token"));
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();

        var service = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            auth, handler, tokenProvider, loginHintResolver: () => Task.FromResult<string?>(null));

        await service.GetGraphAccessTokenAsync("tenant-123");

        await auth.Received(1).GetAccessTokenAsync(
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), null,
            Arg.Any<IEnumerable<string>?>(), true, Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await tokenProvider.DidNotReceiveWithAnyArgs().GetMgGraphAccessTokenAsync(
            default!, default!, default, default, default, default, default);
    }

    [Fact]
    public async Task GetGraphAccessTokenAsync_WithDeviceCode_UsesTheGraphCommandLineToolsClient()
    {
        // The Azure PowerShell client is not preauthorized for Graph delegated scopes, so requesting
        // a Graph token under it fails with AADSTS65002. The device-code path must request the
        // Graph Command Line Tools client instead.
        using var handler = new TestHttpMessageHandler();
        var auth = Substitute.For<IAuthenticationService>();
        auth.GetAccessTokenAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
            Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("fake-token"));

        var service = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            auth, handler, loginHintResolver: () => Task.FromResult<string?>(null));

        await service.GetGraphAccessTokenAsync("tenant-123", useDeviceCode: true);

        await auth.Received(1).GetAccessTokenAsync(
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(),
            AuthenticationConstants.GraphPowershellClientId,
            Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetGraphAccessTokenAsync_WithoutDeviceCode_LeavesTheClientIdAtItsDefault()
    {
        using var handler = new TestHttpMessageHandler();
        var auth = Substitute.For<IAuthenticationService>();
        auth.GetAccessTokenAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
            Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("fake-token"));

        var service = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            auth, handler, loginHintResolver: () => Task.FromResult<string?>(null));

        await service.GetGraphAccessTokenAsync("tenant-123");

        await auth.Received(1).GetAccessTokenAsync(
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(),
            null,
            Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TryFindApplicationAppIdsByDisplayNameAsync_MultipleMatches_ReturnsEveryAppId()
    {
        // The duplicate-name safety check in McpServerPermissionService refuses to grant when more
        // than one application shares a name. That guard is only as good as this parser: if it kept
        // just the first entry, the check would silently pass and grant against an arbitrary app.
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"value\":[{\"appId\":\"app-id-1\"},{\"appId\":\"app-id-2\"}]}")
        });

        var service = CreateServiceWithToken(handler);

        var appIds = (await service.TryFindApplicationAppIdsByDisplayNameAsync("tenant-123", "Foo - BYO")).AppIds;

        appIds.Should().BeEquivalentTo(["app-id-1", "app-id-2"],
            because: "every match must be returned so callers can detect an ambiguous display name rather than granting against whichever app Graph happened to list first");
    }

    [Fact]
    public async Task TryFindApplicationAppIdsByDisplayNameAsync_WhenTheReadFails_ReturnsNull()
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{}") });

        var service = CreateServiceWithToken(handler);

        var appIds = (await service.TryFindApplicationAppIdsByDisplayNameAsync("tenant-123", "Foo - BYO")).AppIds;

        appIds.Should().BeNull(
            because: "a failed read is not an absent application - conflating them tells the user to create an app that may already exist");
    }

    [Fact]
    public async Task TryFindApplicationAppIdsByDisplayNameAsync_WhenNothingMatches_ReturnsEmptyNotNull()
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"value\":[]}") });

        var service = CreateServiceWithToken(handler);

        var appIds = (await service.TryFindApplicationAppIdsByDisplayNameAsync("tenant-123", "Foo - BYO")).AppIds;

        appIds.Should().NotBeNull(
            because: "a successful read that found nothing is a conclusive answer and must be distinguishable from a failed read");
        appIds.Should().BeEmpty();
    }

    [Fact]
    public async Task TryFindApplicationAppIdsByDisplayNameAsync_FollowsNextLink_SoNoMatchIsOmitted()
    {
        // The caller lists every match for the user to choose from, so a truncated result would
        // hide the application they meant and let them grant against the wrong MCP server.
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"value\":[{\"appId\":\"app-1\"},{\"appId\":\"app-2\"}],\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/applications?$skiptoken=page2\"}")
        });
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"value\":[{\"appId\":\"app-3\"}]}")
        });

        var service = CreateServiceWithToken(handler);

        var appIds = (await service.TryFindApplicationAppIdsByDisplayNameAsync("tenant-123", "Foo - BYO")).AppIds;

        appIds.Should().BeEquivalentTo(["app-1", "app-2", "app-3"],
            because: "every page of matches must be returned so the user can choose between duplicates");
        handler.RequestUris.Should().HaveCount(2);
        handler.RequestUris[0].Query.Should().NotContain(
            "$top",
            because: "capping the query would silently drop matches the user needs to choose from");
    }

    [Fact]
    public async Task TryFindApplicationAppIdsByDisplayNameAsync_StopsWhenNextLinkRepeats()
    {
        // A nextLink echoing itself back would otherwise page forever.
        using var handler = new TestHttpMessageHandler();
        var selfReferencing = "{\"value\":[{\"appId\":\"app-1\"}],\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/applications?$skiptoken=loop\"}";
        for (int i = 0; i < 5; i++)
        {
            handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(selfReferencing) });
        }

        var service = CreateServiceWithToken(handler);

        var appIds = (await service.TryFindApplicationAppIdsByDisplayNameAsync("tenant-123", "Foo - BYO")).AppIds;

        appIds.Should().HaveCount(2, because: "the seed page and the repeated page are each read once before the cycle is detected");
        handler.RequestUris.Should().HaveCount(2, because: "a repeated nextLink must terminate paging rather than loop");
    }

    private static GraphApiService CreateServiceWithToken(HttpMessageHandler handler)
    {
        var auth = Substitute.For<IAuthenticationService>();
        auth.GetAccessTokenAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
            Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("fake-token"));

        return new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            auth, handler, loginHintResolver: () => Task.FromResult<string?>(null));
    }

    [Fact]
    public async Task CreateOrUpdateOauth2PermissionGrantAsync_WhenConsentTypeIsRequired_DoesNotPatchAPrincipalScopedGrant()
    {
        // A Principal-scoped grant for the same client and resource is what 'setup --authmode obo'
        // creates. Patching it would report success while the requested tenant-wide grant never
        // exists, so callers that opt in constrain the lookup to AllPrincipals and POST a new grant.
        var requests = new List<(string Method, string Uri)>();
        using var handler = new CapturingHttpMessageHandler(r => requests.Add((r.Method.Method, r.RequestUri!.ToString())));

        // Graph returns a Principal row even though AllPrincipals was requested.
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"value\":[{\"id\":\"principal-grant-id\",\"consentType\":\"Principal\",\"scope\":\"User.Read\"}]}")
        });
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{}") });

        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        var service = new GraphApiService(logger, executor, FakeAuthReturning("fake-token"), handler,
            loginHintResolver: () => Task.FromResult<string?>(null));

        var result = await service.CreateOrUpdateOauth2PermissionGrantAsync(
            "tenant-123", "client-sp", "resource-sp", ["Tools.ListInvoke.All"],
            requireMatchingConsentType: true);

        result.Should().BeTrue();
        requests[0].Uri.Should().Contain(
            "consentType eq 'AllPrincipals'",
            because: "the lookup must not match a Principal-scoped grant for the same client and resource");
        requests[1].Method.Should().Be(
            "POST",
            because: "an unrelated Principal grant must not be patched in place of creating the tenant-wide grant");
    }

    [Fact]
    public async Task CreateOrUpdateOauth2PermissionGrantAsync_ByDefault_StillPatchesAnExistingGrant()
    {
        // setup and create-instance rely on the historical behaviour of patching whatever grant row
        // exists for the client/resource pair. That must stay untouched: only callers that opt in
        // to requireMatchingConsentType get the stricter AllPrincipals lookup.
        var requests = new List<(string Method, string Uri)>();
        using var handler = new CapturingHttpMessageHandler(r => requests.Add((r.Method.Method, r.RequestUri!.ToString())));

        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"value\":[{\"id\":\"principal-grant-id\",\"consentType\":\"Principal\",\"scope\":\"User.Read\"}]}")
        });
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NoContent));

        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        var service = new GraphApiService(logger, executor, FakeAuthReturning("fake-token"), handler,
            loginHintResolver: () => Task.FromResult<string?>(null));

        var result = await service.CreateOrUpdateOauth2PermissionGrantAsync(
            "tenant-123", "client-sp", "resource-sp", ["Tools.ListInvoke.All"]);

        result.Should().BeTrue();
        requests[0].Uri.Should().NotContain(
            "consentType",
            because: "the default lookup must keep its original filter so existing setup flows are unaffected");
        requests[1].Method.Should().Be(
            "PATCH",
            because: "existing callers must keep patching the grant row they find rather than creating a second one");
    }

    [Fact]
    public async Task CreateOrUpdateOauth2PermissionGrantAsync_WhenAbortWhenLookupFails_DoesNotPostAfterAFailedRead()
    {
        // A failed read is not "no grant". Posting from unknown state can return
        // "Permission entry already exists", which the POST path reports as success even though
        // the desired scope was never merged (issue #500).
        var requests = new List<(string Method, string Uri)>();
        using var handler = new CapturingHttpMessageHandler(r => requests.Add((r.Method.Method, r.RequestUri!.ToString())));

        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("{\"error\":{\"code\":\"Authorization_RequestDenied\"}}")
        });

        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        var service = new GraphApiService(logger, executor, FakeAuthReturning("fake-token"), handler,
            loginHintResolver: () => Task.FromResult<string?>(null));

        var result = await service.CreateOrUpdateOauth2PermissionGrantAsync(
            "tenant-123", "client-sp", "resource-sp", ["Tools.ListInvoke.All"],
            abortWhenLookupFails: true);

        result.Should().BeFalse(
            because: "an unreadable grant state must be reported as a failure, not silently treated as success");
        requests.Should().ContainSingle(
            because: "no grant may be attempted when the current state is unknown");
    }

    [Fact]
    public async Task CreateOrUpdateOauth2PermissionGrantAsync_ByDefault_StillPostsAfterAFailedRead()
    {
        // setup and create-instance must keep their historical create-on-empty-read behaviour:
        // only callers that opt in to abortWhenLookupFails get the stricter handling.
        var requests = new List<(string Method, string Uri)>();
        using var handler = new CapturingHttpMessageHandler(r => requests.Add((r.Method.Method, r.RequestUri!.ToString())));

        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("{\"error\":{\"code\":\"Authorization_RequestDenied\"}}")
        });
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent("{\"id\":\"new-grant\"}")
        });

        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        var service = new GraphApiService(logger, executor, FakeAuthReturning("fake-token"), handler,
            loginHintResolver: () => Task.FromResult<string?>(null));

        var result = await service.CreateOrUpdateOauth2PermissionGrantAsync(
            "tenant-123", "client-sp", "resource-sp", ["Tools.ListInvoke.All"]);

        result.Should().BeTrue();
        requests[1].Method.Should().Be(
            "POST",
            because: "existing setup flows must keep creating the grant when the read returns nothing");
    }

    [Fact]
    public async Task IsCurrentUserAdminAsync_UserWithGlobalAdminRole_ReturnsHasRole()
    {
        // Arrange — MSAL token contains wids claim with Global Administrator template ID
        using var handler = new TestHttpMessageHandler();
        var service = CreateServiceWithWids(handler, "62e90394-69f5-4237-9190-012177145e10");

        // Act
        var result = await service.IsCurrentUserAdminAsync("tenant-123");

        // Assert
        result.Should().Be(RoleCheckResult.HasRole, "a user holding the Global Administrator role should pass the admin check");
    }

    [Fact]
    public async Task IsCurrentUserAdminAsync_UserWithNoAdminRole_ReturnsDoesNotHaveRole()
    {
        // Arrange — MSAL token contains wids claim with no matching role GUIDs
        using var handler = new TestHttpMessageHandler();
        var service = CreateServiceWithWids(handler);  // empty wids

        // Act
        var result = await service.IsCurrentUserAdminAsync("tenant-123");

        // Assert
        result.Should().Be(RoleCheckResult.DoesNotHaveRole, "a user with no admin role should not pass the Global Administrator check");
    }

    [Fact]
    public async Task IsCurrentUserAdminAsync_TokenAcquisitionFails_ReturnsUnknown()
    {
        // Arrange — token acquisition returns null (auth failure). The role check now decodes
        // wids from the access token, so a failed acquisition (rather than a Graph 500) is the
        // realistic failure mode.
        using var handler = new TestHttpMessageHandler();
        var service = CreateServiceWithNullAuth(handler);

        // Act
        var result = await service.IsCurrentUserAdminAsync("tenant-123");

        // Assert
        result.Should().Be(RoleCheckResult.Unknown, "a failed token acquisition should return Unknown, not DoesNotHaveRole");
    }

    #endregion

    #region FindApplicationByDisplayNameAsync

    [Fact]
    public async Task FindApplicationByDisplayNameAsync_WhenAppFound_ReturnsAppId()
    {
        using var handler = new TestHttpMessageHandler();
        var service = CreateServiceWithHandler(handler);

        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"value\":[{\"appId\":\"f2d098d5-09d2-40e1-a7b0-d9fff1ace230\"}]}")
        });

        var result = await service.FindApplicationByDisplayNameAsync("tenant-id", "Agent 365 CLI");

        result.Should().Be("f2d098d5-09d2-40e1-a7b0-d9fff1ace230",
            because: "the first matching app's appId should be returned when Graph returns a non-empty value array");
    }

    [Fact]
    public async Task FindApplicationByDisplayNameAsync_WhenNotFound_ReturnsNull()
    {
        using var handler = new TestHttpMessageHandler();
        var service = CreateServiceWithHandler(handler);

        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"value\":[]}")
        });

        var result = await service.FindApplicationByDisplayNameAsync("tenant-id", "Unknown App");

        result.Should().BeNull(
            because: "an empty value array means no app with that display name exists in the tenant");
    }

    [Fact]
    public async Task FindApplicationByDisplayNameAsync_WhenApiFails_ReturnsNull()
    {
        using var handler = new TestHttpMessageHandler();
        var service = CreateServiceWithHandler(handler);

        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("{\"error\":{\"code\":\"Authorization_RequestDenied\"}}")
        });

        var result = await service.FindApplicationByDisplayNameAsync("tenant-id", "Agent 365 CLI");

        result.Should().BeNull(
            because: "a non-success HTTP response should be treated as app-not-found to allow the caller to surface a clear error");
    }

    [Fact]
    public async Task FindApplicationByDisplayNameAsync_SendsConsistencyLevelHeader()
    {
        // Graph requires 'ConsistencyLevel: eventual' for advanced filter queries (displayName eq).
        // Missing this header causes HTTP 400 in some tenants.
        HttpRequestMessage? capturedRequest = null;
        using var handler = new CapturingHttpMessageHandler(req => capturedRequest = req);
        var service = CreateServiceWithHandler(handler);

        var result = await service.FindApplicationByDisplayNameAsync("tenant-id", "Agent 365 CLI");

        capturedRequest.Should().NotBeNull();
        capturedRequest!.Headers.Contains("ConsistencyLevel").Should().BeTrue(
            because: "Graph advanced query filters (displayName eq) require 'ConsistencyLevel: eventual'");
        capturedRequest.Headers.GetValues("ConsistencyLevel").Should().Contain("eventual",
            because: "the exact value 'eventual' is required by the Graph API spec for advanced queries");
    }

    [Fact]
    public async Task FindApplicationByDisplayNameAsync_EscapesSingleQuotesInDisplayName()
    {
        // OData string literal escaping: ' must be doubled to ''
        // Without this, a name like "O'Brien" would break the filter URL.
        HttpRequestMessage? capturedRequest = null;
        using var handler = new CapturingHttpMessageHandler(req => capturedRequest = req);
        var service = CreateServiceWithHandler(handler);

        await service.FindApplicationByDisplayNameAsync("tenant-id", "O'Brien's App");

        capturedRequest.Should().NotBeNull();
        // The URI may URL-encode spaces (%20) but must preserve '' as the OData escape for '
        var decodedQuery = Uri.UnescapeDataString(capturedRequest!.RequestUri!.Query);
        decodedQuery.Should().Contain("O''Brien''s App",
            because: "OData requires single quotes in string literals to be escaped by doubling: ' → ''");
    }

    [Fact]
    public async Task FindApplicationByDisplayNameAsync_UrlEncodesQueryDelimitersInFilter()
    {
        HttpRequestMessage? capturedRequest = null;
        using var handler = new CapturingHttpMessageHandler(req => capturedRequest = req);
        var service = CreateServiceWithHandler(handler);

        await service.FindApplicationByDisplayNameAsync("tenant-id", "Agent & Co #1");

        capturedRequest.Should().NotBeNull();
        var rawQuery = capturedRequest!.RequestUri!.Query;
        rawQuery.Should().NotContain("$top=1",
            because: "all matching applications must be enumerated to detect duplicate display names rather than silently taking the first");
        rawQuery.Should().Contain("%26",
            because: "'&' inside displayName must be URL-encoded so it cannot inject extra Graph query parameters");
        rawQuery.Should().Contain("%23",
            because: "'#' inside displayName must be URL-encoded so it cannot truncate the Graph query string");
    }

    [Fact]
    public async Task FindApplicationByDisplayNameAsync_WhenMultipleApplicationsMatch_ThrowsListingConflictingIds()
    {
        const string appId1 = "11111111-1111-1111-1111-111111111111";
        const string appId2 = "22222222-2222-2222-2222-222222222222";
        using var handler = new TestHttpMessageHandler();
        var service = CreateServiceWithHandler(handler);

        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""
            {
              "value": [
                { "id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "appId": "{{appId1}}" },
                { "id": "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", "appId": "{{appId2}}" }
              ]
            }
            """)
        });

        var act = () => service.FindApplicationByDisplayNameAsync("tenant-id", "Dup Blueprint");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{appId1}*{appId2}*",
                because: "lookup must never blindly select the first match when multiple applications share a display name");
    }

    [Fact]
    public async Task DeleteAgentRegistrationAsync_AcceptsTenantPrefixedOpaqueId_AndRequestsExplicitMinimalScope()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string regId = "T_AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE";
        IEnumerable<string>? capturedScopes = null;
        HttpRequestMessage? capturedRequest = null;

        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                tenantId,
                Arg.Do<IEnumerable<string>>(s => capturedScopes = s.ToArray()),
                Arg.Any<bool>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>(),
                Arg.Any<bool>(),
                Arg.Any<string?>(),
                Arg.Any<string?>())
            .Returns("scoped-token");

        using var handler = new CapturingHttpMessageHandler(req => capturedRequest = req);
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NoContent));

        var service = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            FakeAuth(),
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null));

        var deleted = await service.DeleteAgentRegistrationAsync(tenantId, regId);

        deleted.Should().BeTrue();
        capturedScopes.Should().Equal([AuthenticationConstants.AgentRegistrationReadWriteAllScope],
            because: "DeleteAgentRegistrationAsync must request only AgentRegistration.ReadWrite.All instead of .default");
        capturedRequest!.RequestUri!.AbsolutePath.Should().EndWith($"/beta/copilot/agentRegistrations/{regId}",
            because: "opaque tenant-prefixed registration IDs (T_<guid>) must be preserved verbatim and URL-encoded");
    }

    [Theory]
    [InlineData("../other")]
    [InlineData("T_11111111-1111-1111-1111-111111111111?foo=bar")]
    [InlineData("T_11111111 with space")]
    public async Task GraphDeleteAndLookupHelpers_RejectUnsafeIds_WithoutSendingHttpRequests(string invalidId)
    {
        var requestSent = false;
        using var handler = new CapturingHttpMessageHandler(_ => requestSent = true);
        var service = CreateServiceWithTokenProvider(handler);
        const string tenantId = "12345678-1234-1234-1234-123456789012";

        (await service.DeleteAgentRegistrationAsync(tenantId, invalidId)).Should().BeFalse(
            because: "path, query, and whitespace characters in registrationId must be rejected before Graph DELETE");
        (await service.AgentRegistrationExistsAsync(tenantId, invalidId)).Should().BeNull(
            because: "AgentRegistrationExistsAsync must enforce the same opaque registration ID allowlist as DeleteAgentRegistrationAsync");
        (await service.DeleteAgentInstanceAsync(tenantId, invalidId)).Should().BeFalse(
            because: "instanceId must be validated as a GUID before Graph DELETE");
        (await service.DeleteEntraAppAsync(tenantId, invalidId)).Should().BeFalse(
            because: "applicationObjectId must be validated as a GUID before Graph DELETE");
        requestSent.Should().BeFalse(
            because: "malformed IDs must never produce outbound Graph HTTP requests");
    }

    [Fact]
    public async Task RegisterAgentInstanceAsyncV2_AndExists_RequestExplicitAgentRegistrationScope_NeverDefault()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string regId = "T_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        var capturedScopeCalls = new List<string[]>();

        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                tenantId,
                Arg.Do<IEnumerable<string>>(s => capturedScopeCalls.Add(s.ToArray())),
                Arg.Any<bool>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>(),
                Arg.Any<bool>(),
                Arg.Any<string?>(),
                Arg.Any<string?>())
            .Returns("scoped-token");

        using var handler = new TestHttpMessageHandler();
        // 1. GET /v1.0/me for RegisterAgentInstanceAsyncV2
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"id":"99999999-9999-9999-9999-999999999999"}""")
        });
        // 2. POST /beta/copilot/agentRegistrations
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent($$"""{"id":"{{regId}}"}""")
        });
        // 3. GET /beta/copilot/agentRegistrations/{regId}
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"id":"{{regId}}"}""")
        });

        var service = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            FakeAuth(),
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null))
        {
            CustomClientAppId = "f54280f4-395e-4ea8-9e48-bf2d4952aa14"
        };

        var (createdId, _) = await service.RegisterAgentInstanceAsyncV2(
            tenantId,
            "Test Agent",
            "desc",
            "11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222",
            null);
        var exists = await service.AgentRegistrationExistsAsync(tenantId, regId);

        createdId.Should().Be(regId);
        exists.Should().BeTrue();
        capturedScopeCalls.Should().NotContain(call => call.Any(s => s.Contains(".default", StringComparison.OrdinalIgnoreCase)),
            because: "agent registration Graph calls must request explicit minimal scopes rather than .default");
        capturedScopeCalls.Count(call => call.SequenceEqual([AuthenticationConstants.AgentRegistrationReadWriteAllScope])).Should().Be(2,
            because: "both RegisterAgentInstanceAsyncV2 POST and AgentRegistrationExistsAsync GET must explicitly request AgentRegistration.ReadWrite.All");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(AuthenticationConstants.WellKnownClientAppId)]
    public async Task DeleteEntraAppAsync_AlwaysUsesExplicitAmbientAuth_EvenWhenCustomClientAppIdConfigured(string? customClientAppId)
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string appObjectId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        var authService = FakeAuth();

        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NoContent));

        var service = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            authService,
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null))
        {
            CustomClientAppId = customClientAppId
        };

        var deleted = await service.DeleteEntraAppAsync(tenantId, appObjectId);

        deleted.Should().BeTrue();
        await tokenProvider.DidNotReceive().GetMgGraphAccessTokenAsync(
            Arg.Any<string>(),
            Arg.Any<IEnumerable<string>>(),
            Arg.Any<bool>(),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<string?>(),
            Arg.Any<bool>(),
            Arg.Any<string?>(),
            Arg.Any<string?>());
        await authService.Received(1).GetAccessTokenAsync(
            Arg.Any<string>(),
            tenantId,
            Arg.Any<bool>(),
            Arg.Any<string?>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<bool>(),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<string?>());
    }

    [Fact]
    public async Task FindApplicationByDisplayNameWithDetailsAsync_WhenCustomClientAppIdIsNull_UsesAmbientAuthDuringDiscovery()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string objectId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string appId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";

        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        var authService = FakeAuth();

        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"value":[{"id":"{{objectId}}","appId":"{{appId}}"}]}""")
        });

        var service = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            authService,
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null));

        var result = await service.FindApplicationByDisplayNameWithDetailsAsync(tenantId, "Agent 365 CLI");

        result.IsSuccess.Should().BeTrue();
        result.Match.Should().NotBeNull();
        result.Match!.AppId.Should().Be(appId);
        result.Match.ObjectId.Should().Be(objectId);
        await tokenProvider.DidNotReceive().GetMgGraphAccessTokenAsync(
            Arg.Any<string>(),
            Arg.Any<IEnumerable<string>>(),
            Arg.Any<bool>(),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<string?>(),
            Arg.Any<bool>(),
            Arg.Any<string?>(),
            Arg.Any<string?>());
        await authService.Received(1).GetAccessTokenAsync(
            Arg.Any<string>(),
            tenantId,
            Arg.Any<bool>(),
            Arg.Any<string?>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<bool>(),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<string?>());
    }

    [Fact]
    public async Task ResolveApplicationObjectIdByAppIdWithStatusAsync_GuardsScopesOnCustomClientAppId_AndDistinguishesOutcomes()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string appIdAmbient = "11111111-1111-1111-1111-111111111111";
        const string appIdCustom = "22222222-2222-2222-2222-222222222222";
        const string appIdNotFound = "33333333-3333-3333-3333-333333333333";
        const string appIdForbidden = "44444444-4444-4444-4444-444444444444";
        const string appIdUnavailable = "55555555-5555-5555-5555-555555555555";
        const string objectId1 = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string objectId2 = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        IEnumerable<string>? capturedScopes = null;

        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                tenantId,
                Arg.Do<IEnumerable<string>>(s => capturedScopes = s.ToArray()),
                Arg.Any<bool>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>(),
                Arg.Any<bool>(),
                Arg.Any<string?>(),
                Arg.Any<string?>())
            .Returns("scoped-token");
        var authService = FakeAuth();

        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"value":[{"id":"{{objectId1}}"}]}""") });
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"value":[{"id":"{{objectId2}}"}]}""") });
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"value":[]}""") });
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"error":{"code":"Authorization_RequestDenied"}}""") });
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("""{"error":{"code":"Service_Unavailable"}}""") });

        var service = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            authService,
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0));

        // 1. CustomClientAppId == null -> ambient auth, no tokenProvider call.
        var ambientFound = await service.ResolveApplicationObjectIdByAppIdWithStatusAsync(tenantId, appIdAmbient);
        ambientFound.Status.Should().Be(GraphApiService.ApplicationObjectIdLookupStatus.Found);
        ambientFound.ObjectId.Should().Be(objectId1);
        capturedScopes.Should().BeNull(
            because: "initial discovery with null CustomClientAppId must retain ambient auth rather than invoking the token provider");

        // 2. CustomClientAppId != null -> requests Application.Read.All.
        service.CustomClientAppId = AuthenticationConstants.WellKnownClientAppId;
        var customFound = await service.ResolveApplicationObjectIdByAppIdWithStatusAsync(tenantId, appIdCustom);
        customFound.Status.Should().Be(GraphApiService.ApplicationObjectIdLookupStatus.Found);
        customFound.ObjectId.Should().Be(objectId2);
        capturedScopes.Should().Equal([AuthenticationConstants.ApplicationReadAllScope],
            because: "when CustomClientAppId is configured, object-ID lookup must explicitly request Application.Read.All");

        // 3. Empty collection -> NotFound.
        var notFound = await service.ResolveApplicationObjectIdByAppIdWithStatusAsync(tenantId, appIdNotFound);
        notFound.Status.Should().Be(GraphApiService.ApplicationObjectIdLookupStatus.NotFound);

        // 4. HTTP 403 and HTTP 503 -> LookupFailed (never collapsed to NotFound).
        var forbidden = await service.ResolveApplicationObjectIdByAppIdWithStatusAsync(tenantId, appIdForbidden);
        forbidden.Status.Should().Be(GraphApiService.ApplicationObjectIdLookupStatus.LookupFailed);
        forbidden.StatusCode.Should().Be(403);

        var unavailable = await service.ResolveApplicationObjectIdByAppIdWithStatusAsync(tenantId, appIdUnavailable);
        unavailable.Status.Should().Be(GraphApiService.ApplicationObjectIdLookupStatus.LookupFailed);
        unavailable.StatusCode.Should().Be(503);
    }

    [Fact]
    public async Task FindApplicationByDisplayNameWithDetailsAsync_PreservesObjectIdRequestsApplicationReadAllAndDistinguishesHttpErrors()
    {
        const string tenantId = "12345678-1234-1234-1234-123456789012";
        const string objectId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string appId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        IEnumerable<string>? capturedScopes = null;

        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                tenantId,
                Arg.Do<IEnumerable<string>>(s => capturedScopes = s.ToArray()),
                Arg.Any<bool>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>(),
                Arg.Any<bool>(),
                Arg.Any<string?>(),
                Arg.Any<string?>())
            .Returns("app-read-token");

        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"value":[{"id":"{{objectId}}","appId":"{{appId}}"}]}""")
        });
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("""{"error":{"code":"Authorization_RequestDenied"}}""")
        });

        var service = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            FakeAuth(),
            handler,
            tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null))
        {
            CustomClientAppId = AuthenticationConstants.WellKnownClientAppId
        };

        var found = await service.FindApplicationByDisplayNameWithDetailsAsync(tenantId, "My Blueprint");
        found.IsSuccess.Should().BeTrue();
        found.Match.Should().NotBeNull();
        found.Match!.AppId.Should().Be(appId);
        found.Match.ObjectId.Should().Be(objectId,
            because: "blueprint deletion and FIC routes require directory object ID (id), not appId");
        service.TryGetCachedApplicationObjectId(tenantId, appId, out var cachedOid).Should().BeTrue();
        cachedOid.Should().Be(objectId);
        capturedScopes.Should().Equal([AuthenticationConstants.ApplicationReadAllScope],
            because: "display-name lookup must request Application.Read.All instead of falling back to User.Read");

        var errorResult = await service.FindApplicationByDisplayNameWithDetailsAsync(tenantId, "My Blueprint");
        errorResult.IsSuccess.Should().BeFalse(
            because: "HTTP 403 must be distinguished from a successful empty search result");
        errorResult.StatusCode.Should().Be(403);
    }

    private static GraphApiService CreateServiceWithHandler(HttpMessageHandler handler)
    {
        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var args = callInfo.ArgAt<string>(1);
                if (args != null && args.StartsWith("account show", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "{}", StandardError = string.Empty });
                if (args != null && args.Contains("get-access-token", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "fake-token", StandardError = string.Empty });
                return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = string.Empty, StandardError = string.Empty });
            });
        return new GraphApiService(logger, executor, FakeAuth(), handler, loginHintResolver: () => Task.FromResult<string?>(null));
    }

    #endregion

    #region IsCurrentUserAgentIdAdminAsync

    private static IAuthenticationService FakeAuth()
    {
        var mock = Substitute.For<IAuthenticationService>();
        mock.GetAccessTokenAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
            Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>())
            .Returns(Task.FromResult("fake-token"));
        return mock;
    }

    private static GraphApiService CreateServiceWithTokenProvider(HttpMessageHandler handler)
    {
        var logger = Substitute.For<ILogger<GraphApiService>>();
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<bool>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns("fake-token");
        return new GraphApiService(logger, executor, FakeAuth(), handler, tokenProvider, loginHintResolver: () => Task.FromResult<string?>(null), retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0));
    }

    [Fact]
    public async Task IsCurrentUserAgentIdAdminAsync_UserWithNoRelevantRole_ReturnsDoesNotHaveRole()
    {
        // Arrange — MSAL token contains wids with no Agent ID Administrator GUID
        using var handler = new TestHttpMessageHandler();
        var service = CreateServiceWithWids(handler);  // empty wids

        // Act
        var result = await service.IsCurrentUserAgentIdAdminAsync("tenant-123");

        // Assert
        result.Should().Be(RoleCheckResult.DoesNotHaveRole, "a developer with no admin roles should not pass the Agent ID Administrator check");
    }

    [Fact]
    public async Task IsCurrentUserAgentIdAdminAsync_UserWithAgentIdAdminRole_ReturnsHasRole()
    {
        // Arrange — MSAL token contains wids with Agent ID Administrator template ID
        using var handler = new TestHttpMessageHandler();
        var service = CreateServiceWithWids(handler, "db506228-d27e-4b7d-95e5-295956d6615f");

        // Act
        var result = await service.IsCurrentUserAgentIdAdminAsync("tenant-123");

        // Assert
        result.Should().Be(RoleCheckResult.HasRole, "a user holding the Agent ID Administrator role should pass the check");
    }

    [Fact]
    public async Task IsCurrentUserAgentIdAdminAsync_UserWithGlobalAdminRoleOnly_ReturnsDoesNotHaveRole()
    {
        // Arrange — MSAL token has Global Administrator GUID but not Agent ID Administrator GUID
        using var handler = new TestHttpMessageHandler();
        var service = CreateServiceWithWids(handler, "62e90394-69f5-4237-9190-012177145e10");

        // Act
        var result = await service.IsCurrentUserAgentIdAdminAsync("tenant-123");

        // Assert
        result.Should().Be(RoleCheckResult.DoesNotHaveRole, "Global Administrator alone does not satisfy the Agent ID Administrator role requirement");
    }

    [Fact]
    public async Task IsCurrentUserAgentIdAdminAsync_TokenAcquisitionFails_ReturnsUnknown()
    {
        // Arrange — token acquisition returns null (auth failure). The role check now decodes
        // wids from the access token, so a failed acquisition (rather than a Graph 500) is the
        // realistic failure mode.
        using var handler = new TestHttpMessageHandler();
        var service = CreateServiceWithNullAuth(handler);

        // Act
        var result = await service.IsCurrentUserAgentIdAdminAsync("tenant-123");

        // Assert
        result.Should().Be(RoleCheckResult.Unknown, "a failed token acquisition should return Unknown, not DoesNotHaveRole");
    }

    #endregion

    #region GetCurrentUserObjectIdAsync

    [Fact]
    public async Task GetCurrentUserObjectIdAsync_WhenGraphReturnsId_ReturnsObjectId()
    {
        using var handler = new TestHttpMessageHandler();
        var service = CreateServiceWithTokenProvider(handler);
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\":\"user-obj-id-123\"}")
        });

        var result = await service.GetCurrentUserObjectIdAsync("tenant-123");

        result.Should().Be("user-obj-id-123",
            because: "the object ID is read from the 'id' property of the /me response");
    }

    [Fact]
    public async Task GetCurrentUserObjectIdAsync_WhenGraphFails_ReturnsNull()
    {
        using var handler = new TestHttpMessageHandler();
        var service = CreateServiceWithTokenProvider(handler);
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(string.Empty)
        });

        var result = await service.GetCurrentUserObjectIdAsync("tenant-123");

        result.Should().BeNull(because: "a failed Graph call should return null so the caller can fall back to az CLI");
    }

    #endregion

    #region ServicePrincipalExistsAsync

    [Fact]
    public async Task ServicePrincipalExistsAsync_WhenSpFound_ReturnsTrue()
    {
        using var handler = new TestHttpMessageHandler();
        var service = CreateServiceWithTokenProvider(handler);
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\":\"sp-obj-id\"}")
        });

        var result = await service.ServicePrincipalExistsAsync("tenant-123", "sp-obj-id");

        result.Should().BeTrue(because: "a 200 response means the service principal is visible in the tenant");
    }

    [Fact]
    public async Task ServicePrincipalExistsAsync_WhenSpNotFound_ReturnsFalse()
    {
        // MSI propagation polling: SP is not yet visible immediately after creation.
        using var handler = new TestHttpMessageHandler();
        var service = CreateServiceWithTokenProvider(handler);
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent(string.Empty)
        });

        var result = await service.ServicePrincipalExistsAsync("tenant-123", "sp-obj-id");

        result.Should().BeFalse(
            because: "a 404 means the service principal has not yet propagated — the retry loop should keep polling");
    }

    #endregion

    #region CreateCliClientAppAsync

    [Fact]
    public async Task CreateCliClientAppAsync_OnSuccess_ReturnsAppIdAndSpId()
    {
        // Arrange — substitute the virtual GraphPostAsync and EnsureServicePrincipalForAppIdAsync
        // so we don't need to wire up an HTTP handler. ForPartsOf returns a real instance with
        // virtual members substitutable.
        var graph = Substitute.ForPartsOf<GraphApiService>();

        const string expectedAppId = "11111111-2222-3333-4444-555555555555";
        const string expectedSpId = "sp-object-id-123";

        var appResponseJson = JsonDocument.Parse($"{{\"id\":\"app-object-id\",\"appId\":\"{expectedAppId}\"}}");

        graph.GraphPostAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p == "/v1.0/applications"),
            Arg.Any<object>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<bool>())
            .Returns(Task.FromResult<JsonDocument?>(appResponseJson));

        // Stub GraphPatchAsync — called to add the WAM broker redirect URI after creation.
        // Without this stub the real implementation spawns 'az account get-access-token'.
        graph.GraphPatchAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p.Contains("/v1.0/applications/")),
            Arg.Any<object>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>())
            .Returns(Task.FromResult(true));

        graph.EnsureServicePrincipalForAppIdAsync(
            Arg.Any<string>(),
            Arg.Is<string>(id => id == expectedAppId),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<bool>())
            .Returns(Task.FromResult<string?>(expectedSpId));

        // Act
        var (appId, spId) = await graph.CreateCliClientAppAsync(
            "tenant-123", "Test CLI App", CancellationToken.None);

        // Assert
        appId.Should().Be(expectedAppId,
            because: "the appId returned by Graph POST /v1.0/applications must be surfaced to the caller");
        spId.Should().Be(expectedSpId,
            because: "EnsureServicePrincipalForAppIdAsync result must be returned as the spId");
    }

    [Fact]
    public async Task CreateCliClientAppAsync_WhenPostFails_ReturnsNullNull()
    {
        // Arrange — POST /v1.0/applications returns null (e.g. 4xx/5xx with logged failure)
        var graph = Substitute.ForPartsOf<GraphApiService>();

        graph.GraphPostAsync(
            Arg.Any<string>(),
            Arg.Is<string>(p => p == "/v1.0/applications"),
            Arg.Any<object>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<bool>())
            .Returns(Task.FromResult<JsonDocument?>(null));

        // Act
        var (appId, spId) = await graph.CreateCliClientAppAsync(
            "tenant-123", "Test CLI App", CancellationToken.None);

        // Assert
        appId.Should().BeNull(
            because: "a failed app creation must surface (null, null) so the caller does not proceed");
        spId.Should().BeNull(
            because: "spId is meaningless when the app itself was not created");

        // SP creation must NOT be attempted when the app POST failed.
        await graph.DidNotReceive().EnsureServicePrincipalForAppIdAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>());
    }

    #endregion
}

/// <summary>
/// Login-hint fallback wiring. A separate class so it can join the AzCliHelper collection: the az
/// resolver and its cache are process-wide static state that must not be mutated concurrently.
/// </summary>
[Collection("AzCliHelperTests")]
public class GraphApiServiceLoginHintTests : IDisposable
{
    public GraphApiServiceLoginHintTests()
    {
        // Force the az branch to miss so the MSAL-cache fallback is the path under test.
        AzCliHelper.LoginHintResolverOverride = () => Task.FromResult<string?>(null);
        AzCliHelper.ResetLoginHintCacheForTesting();
    }

    public void Dispose()
    {
        AzCliHelper.LoginHintResolverOverride = null;
        AzCliHelper.ResetLoginHintCacheForTesting();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task GetGraphAccessTokenAsync_DeviceCodeWithoutAzCli_ReadsTheCacheForTheGraphClient()
    {
        using var handler = new TestHttpMessageHandler();
        var auth = CreateAuth();

        var service = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            auth, handler);

        await service.GetGraphAccessTokenAsync("tenant-123", useDeviceCode: true);

        await auth.Received(1).ResolveLoginHintFromCacheAsync(AuthenticationConstants.GraphPowershellClientId);
    }

    [Fact]
    public async Task GetGraphAccessTokenAsync_WithoutDeviceCode_ReadsTheCacheForTheDefaultClient()
    {
        using var handler = new TestHttpMessageHandler();
        var auth = CreateAuth();

        var service = new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>()),
            auth, handler);

        await service.GetGraphAccessTokenAsync("tenant-123");

        await auth.Received(1).ResolveLoginHintFromCacheAsync(null);
    }

    private static IAuthenticationService CreateAuth()
    {
        var auth = Substitute.For<IAuthenticationService>();
        auth.GetAccessTokenAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
            Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("fake-token"));
        auth.ResolveLoginHintFromCacheAsync(Arg.Any<string?>())
            .Returns(Task.FromResult<string?>("user@contoso.com"));
        return auth;
    }
}

// Handler that throws the supplied exception instead of sending a request.
internal class ExceptionThrowingHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<Exception> _exceptionFactory;

    public ExceptionThrowingHttpMessageHandler(Func<Exception> exceptionFactory) => _exceptionFactory = exceptionFactory;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => throw _exceptionFactory();
}

// Simple test handler that returns queued responses sequentially
internal class TestHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _responses = new();

    public int RequestCount { get; private set; }

    /// <summary>Request URIs seen, so tests can assert on the query string the service built.</summary>
    public List<Uri> RequestUris { get; } = [];

    public void QueueResponse(HttpResponseMessage resp) => _responses.Enqueue(resp);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestCount++;
        if (request.RequestUri is { } uri)
            RequestUris.Add(uri);
        if (_responses.Count == 0)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") });

        var resp = _responses.Dequeue();
        return Task.FromResult(resp);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            while (_responses.Count > 0)
            {
                _responses.Dequeue().Dispose();
            }
        }
        base.Dispose(disposing);
    }
}

// Capturing handler that captures requests AFTER headers are applied
internal class CapturingHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _responses = new();
    private readonly Action<HttpRequestMessage> _captureAction;

    public CapturingHttpMessageHandler(Action<HttpRequestMessage> captureAction)
    {
        _captureAction = captureAction;
    }

    public void QueueResponse(HttpResponseMessage resp) => _responses.Enqueue(resp);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Important: Capture AFTER HttpClient has applied DefaultRequestHeaders
        // At this point, request.Headers contains both request-specific and default headers
        _captureAction(request);

        if (_responses.Count == 0)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") });

        var resp = _responses.Dequeue();
        return Task.FromResult(resp);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            while (_responses.Count > 0)
            {
                _responses.Dequeue().Dispose();
            }
        }
        base.Dispose(disposing);
    }
}
