// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Services;

/// <summary>
/// Tests for GraphApiService.GetAgentRegistrationAsync and UpdateAgentRegistrationSourceAgentIdAsync.
/// </summary>
public class GraphApiServiceAgentRegistrationUpdateTests
{
    private static CommandExecutor BuildMockExecutor()
    {
        var executor = Substitute.For<CommandExecutor>(Substitute.For<ILogger<CommandExecutor>>());
        executor.ExecuteAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var args = callInfo.ArgAt<string>(1);
                if (args != null && args.StartsWith("account show", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "{}", StandardError = string.Empty });
                if (args != null && args.Contains("get-access-token", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = "fake-token", StandardError = string.Empty });
                return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = string.Empty, StandardError = string.Empty });
            });
        return executor;
    }

    private static GraphApiService BuildService(HttpMessageHandler handler)
    {
        var authService = Substitute.For<IAuthenticationService>();
        authService.GetAccessTokenAsync(
            Arg.Any<string>(),
            Arg.Any<string?>(),
            Arg.Any<bool>(),
            Arg.Any<string?>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<bool>(),
            Arg.Any<string?>())
            .Returns(Task.FromResult("fake-graph-token"));
        return new GraphApiService(
            Substitute.For<ILogger<GraphApiService>>(),
            BuildMockExecutor(),
            authService,
            handler,
            tokenProvider: null,
            loginHintResolver: () => Task.FromResult<string?>(null),
            agentRegistryRetryDelay: TimeSpan.Zero);
    }

    [Fact]
    public async Task Get_ReturnsJson()
    {
        HttpRequestMessage? capturedRequest = null;
        using var handler = new CapturingHttpMessageHandler(req => capturedRequest = req);
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { id = "reg-id-123", sourceAgentId = "old-source" }))
        });

        var service = BuildService(handler);
        using var result = await service.GetAgentRegistrationAsync("tenant-id", "reg-id-123");

        result.Should().NotBeNull();
        result!.RootElement.GetProperty("id").GetString().Should().Be("reg-id-123");
        result.RootElement.GetProperty("sourceAgentId").GetString().Should().Be("old-source");
        capturedRequest.Should().NotBeNull();
        capturedRequest!.Method.Should().Be(HttpMethod.Get);
        capturedRequest.RequestUri!.AbsolutePath.Should().Be("/beta/copilot/agentRegistrations/reg-id-123");
    }

    [Fact]
    public async Task Get_404_Null()
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("{\"error\":{\"message\":\"Not found\"}}")
        });

        var service = BuildService(handler);
        var result = await service.GetAgentRegistrationAsync("tenant-id", "reg-id-missing");

        result.Should().BeNull(because: "a 404 means the registration does not exist");
    }

    [Fact]
    public async Task Update_SendsPatchWithOnlySourceAgentId()
    {
        HttpMethod? capturedMethod = null;
        string? capturedPath = null;
        string? capturedBody = null;
        using var handler = new CapturingHttpMessageHandler(req =>
        {
            capturedMethod = req.Method;
            capturedPath = req.RequestUri!.AbsolutePath;
            capturedBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
        });
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NoContent));

        var service = BuildService(handler);
        var result = await service.UpdateAgentRegistrationSourceAgentIdAsync("tenant-id", "reg/id 1", "new-source-id");

        result.Should().BeTrue();
        capturedMethod.Should().Be(HttpMethod.Patch);
        capturedPath.Should().Be("/beta/copilot/agentRegistrations/reg%2Fid%201",
            because: "the registration ID must be escaped as a single path segment");
        capturedBody.Should().NotBeNull();
        using var doc = JsonDocument.Parse(capturedBody!);
        var properties = doc.RootElement.EnumerateObject().ToList();
        properties.Should().ContainSingle(
            because: "the PATCH must change only sourceAgentId; other fields such as originatingStore are rejected by Graph");
        properties[0].Name.Should().Be("sourceAgentId");
        properties[0].Value.GetString().Should().Be("new-source-id");
    }

    [Fact]
    public async Task Update_Non2xx_False()
    {
        using var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("{\"error\":{\"message\":\"Forbidden\"}}")
        });

        var service = BuildService(handler);
        var result = await service.UpdateAgentRegistrationSourceAgentIdAsync("tenant-id", "reg-id-123", "new-source-id");

        result.Should().BeFalse();
    }
}
