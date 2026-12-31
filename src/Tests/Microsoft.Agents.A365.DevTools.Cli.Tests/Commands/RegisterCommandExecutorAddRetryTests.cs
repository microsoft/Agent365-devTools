// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Commands;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Commands;

/// <summary>
/// Covers the add-server retry and Entra app rollback in <see cref="RegisterCommandExecutor"/> (issue #544).
/// </summary>
[Collection("ConsoleOutput")]
public sealed class RegisterCommandExecutorAddRetryTests : IDisposable
{
    private const string TenantId = "00000000-0000-0000-0000-000000000001";
    private const string ServerName = "ext_Retry";
    private const string CorrelationId = "corr-544";
    private const string IdentityNotFound =
        "Server registration failed: The requested identity was not found.. All created resources have been cleaned up. Please retry.";

    private readonly CapturingLogger _logger = new();
    private readonly IAgent365ToolingService _tooling = Substitute.For<IAgent365ToolingService>();
    private readonly GraphApiService _graph = Substitute.For<GraphApiService>();
    private readonly List<TimeSpan> _delays = [];
    private readonly string _inputFile = Path.Combine(Path.GetTempPath(), $"a365-retry-{Guid.NewGuid():N}.json");
    private readonly TextReader _originalIn = Console.In;
    private readonly TextWriter _originalOut = Console.Out;

    public RegisterCommandExecutorAddRetryTests()
    {
        Console.SetIn(new StringReader("y\n"));
        Console.SetOut(new StringWriter());

        File.WriteAllText(_inputFile, JsonSerializer.Serialize(new RegisterExternalMcpServerInput
        {
            ServerName = ServerName,
            ServerUrl = "https://api.example.test/mcp",
            AuthType = "EntraOAuth",
            Description = "Test MCP server",
            PublisherName = "Contoso",
            Tools = [new RegisterExternalMcpServerInput.ToolEntry { Name = "get-item", Description = "Gets an item." }],
            RemoteScopes = "api://11111111-1111-1111-1111-111111111111/read",
            TenantId = TenantId,
        }));

        _graph.CreateEntraAppAsync(Arg.Any<string>(), Arg.Is<string>(n => n.EndsWith("-A365Proxy")), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(("a365-object", "a365-client"));
        _graph.CreateEntraAppAsync(Arg.Any<string>(), Arg.Is<string>(n => n.EndsWith("-RemoteProxy")), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(("remote-object", "remote-client"));
        _graph.CreateEntraAppAsync(Arg.Any<string>(), Arg.Is<string>(n => n.EndsWith("-PublicClients")), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(("pc-object", "pc-client"));
        _graph.AddAppPasswordAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns("test-secret");
        _graph.UpdateAppPublicClientRedirectUrisAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _graph.DeleteEntraAppAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);
    }

    public void Dispose()
    {
        Console.SetIn(_originalIn);
        Console.SetOut(_originalOut);
        File.Delete(_inputFile);
    }

    [Fact]
    public async Task TransientIdentityError_ThenSuccess_RetriesWithBackoffAndKeepsApps()
    {
        ArrangeAddResponses(Failed(IdentityNotFound), new AddMcpServerResponse { Status = "Success" });

        var result = await CreateExecutor().ExecuteAsync(MakeArgs());

        result.Should().BeTrue(because: "a transient identity failure followed by success is a successful registration");
        await _tooling.Received(2).AddMcpServerAsync(Arg.Any<AddMcpServerRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        _delays.Should().Equal([TimeSpan.FromSeconds(10)], because: "the retry must back off before re-sending the request");
        await _graph.DidNotReceiveWithAnyArgs().DeleteEntraAppAsync(default!, default!, default);
    }

    [Theory]
    [InlineData("Remote server URL is not reachable.")]
    [InlineData("insert violates a database constraint")]
    public async Task NonRetryableError_IsNotRetried_AndCreatedAppsAreRolledBack(string message)
    {
        ArrangeAddResponses(Failed(message));

        var result = await CreateExecutor().ExecuteAsync(MakeArgs());

        result.Should().BeFalse();
        await _tooling.Received(1).AddMcpServerAsync(Arg.Any<AddMcpServerRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        _delays.Should().BeEmpty(because: "only the transient identity error may be retried");
        await AssertAllAppsDeleted();
    }

    [Fact]
    public async Task RetriesExhausted_RollsBackAllCreatedApps_AndReportsCorrelationId()
    {
        ArrangeAddResponses(Failed(IdentityNotFound));

        var result = await CreateExecutor().ExecuteAsync(MakeArgs());

        result.Should().BeFalse();
        await _tooling.Received(RegisterCommandExecutor.AddRetryDelays.Length + 1)
            .AddMcpServerAsync(Arg.Any<AddMcpServerRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        _delays.Should().Equal(RegisterCommandExecutor.AddRetryDelays, because: "retries are bounded and back off between attempts");
        await AssertAllAppsDeleted();
        _logger.Messages(LogLevel.Error).Should().Contain(m => m.Contains(CorrelationId),
            because: "the correlation ID is what support needs to trace the failed server-side request");
    }

    [Fact]
    public async Task RollbackFailure_IsReported_WithoutHidingOriginalError()
    {
        ArrangeAddResponses(Failed(IdentityNotFound));
        _graph.DeleteEntraAppAsync(TenantId, "remote-object", Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("graph unavailable"));
        _graph.DeleteEntraAppAsync(TenantId, "pc-object", Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await CreateExecutor().ExecuteAsync(MakeArgs());

        result.Should().BeFalse();
        await AssertAllAppsDeleted();
        _logger.Messages(LogLevel.Error).Should().Contain(m => m.Contains("The requested identity was not found"),
            because: "the original registration error must remain visible when cleanup also fails");
        _logger.Messages(LogLevel.Warning).Should().Contain(m =>
                m.Contains("Rollback incomplete")
                && m.Contains("ext_Retry-RemoteProxy (appId remote-client)")
                && m.Contains("ext_Retry-PublicClients (appId pc-client)")
                && !m.Contains("ext_Retry-A365Proxy"),
            because: "the user must be told exactly which apps were left behind to delete manually");
    }

    [Fact]
    public async Task UnknownOutcome_IsNotRetried_AndAppsAreKept()
    {
        ArrangeAddResponses(new AddMcpServerResponse { Status = "Failed", Message = IdentityNotFound, IsOutcomeUnknown = true });

        var result = await CreateExecutor().ExecuteAsync(MakeArgs());

        result.Should().BeFalse();
        await _tooling.Received(1).AddMcpServerAsync(Arg.Any<AddMcpServerRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await _graph.DidNotReceiveWithAnyArgs().DeleteEntraAppAsync(default!, default!, default);
    }

    [Fact]
    public async Task RemoteProxyCreationFails_DeletesA365ProxyApp()
    {
        _graph.CreateEntraAppAsync(Arg.Any<string>(), Arg.Is<string>(n => n.EndsWith("-RemoteProxy")), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(((string, string)?)null);

        var result = await CreateExecutor().ExecuteAsync(MakeArgs());

        result.Should().BeFalse();
        await _graph.Received(1).DeleteEntraAppAsync(TenantId, "a365-object", Arg.Any<CancellationToken>());
        await _tooling.DidNotReceiveWithAnyArgs().AddMcpServerAsync(default!, default, default);
    }

    private RegisterCommandExecutor CreateExecutor() => new(
        _logger, _tooling, _graph,
        new RetryHelper(_logger, maxRetries: 1, baseDelaySeconds: 0),
        (delay, _) => { _delays.Add(delay); return Task.CompletedTask; });

    private RawRegisterArgs MakeArgs() => new(
        ServerName: null, ServerUrl: null, AuthType: null, IdpAuthUrl: null, IdpTokenUrl: null,
        IdpRefreshUrl: null, IdpScopes: null, IdpClientId: null, IdpClientSecret: null,
        ApiKeyLocation: null, ApiKeyName: null, ToolsInput: null, InputFile: _inputFile,
        RemoteScopes: null, TenantId: null, ServiceTreeId: null, SecretLifetimeMonths: null,
        PublisherName: null, Description: null, DryRun: false);

    private static AddMcpServerResponse Failed(string message) =>
        new() { Status = "Failed", Message = message, CorrelationId = CorrelationId };

    private void ArrangeAddResponses(AddMcpServerResponse first, params AddMcpServerResponse[] rest) =>
        _tooling.AddMcpServerAsync(Arg.Any<AddMcpServerRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(first, rest);

    private async Task AssertAllAppsDeleted()
    {
        await _graph.Received(1).DeleteEntraAppAsync(TenantId, "a365-object", Arg.Any<CancellationToken>());
        await _graph.Received(1).DeleteEntraAppAsync(TenantId, "remote-object", Arg.Any<CancellationToken>());
        await _graph.Received(1).DeleteEntraAppAsync(TenantId, "pc-object", Arg.Any<CancellationToken>());
    }

    private sealed class CapturingLogger : ILogger
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

        public IEnumerable<string> Messages(LogLevel level) => _entries.Where(e => e.Level == level).Select(e => e.Message);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue((logLevel, formatter(state, exception)));
    }
}
