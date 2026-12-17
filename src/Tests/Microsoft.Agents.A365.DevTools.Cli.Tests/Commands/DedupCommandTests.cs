// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.CommandLine;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Commands;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Dedup;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Commands;

public sealed class DedupCommandTests : IDisposable
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string IdentityId = "22222222-2222-2222-2222-222222222222";
    private const string OciId = "ocid1.genaiagent.oc1.iad.example";
    private const string BedrockId = "arn:aws:bedrock:us-east-1:123456789012:agent/EXAMPLE";

    private const string NextStepText =
        "Sync each connection in the Microsoft 365 admin center (or wait for its next scheduled sync). " +
        "With duplicate cleanup turned on for your tenant, the sync removes each connected-platform duplicate and keeps the SDK agent.";

    private readonly string _dir;
    private readonly CapturingLogger _logger = new();
    private readonly IConfigService _config = Substitute.For<IConfigService>();
    private readonly GraphApiService _graph = Substitute.For<GraphApiService>();
    private readonly IDedupBackupWriter _backupWriter = Substitute.For<IDedupBackupWriter>();

    // Current sourceAgentId per registration; GET reads it and a successful PATCH updates it.
    private readonly Dictionary<string, string?> _registrations = new(StringComparer.OrdinalIgnoreCase);

    public DedupCommandTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "a365-dedup-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);

        _graph.GetAgentRegistrationAsync(Tenant, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => _registrations.TryGetValue(ci.ArgAt<string>(1), out var current)
                ? JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    id = ci.ArgAt<string>(1),
                    displayName = "Agent " + ci.ArgAt<string>(1),
                    agentIdentityId = IdentityId,
                    sourceAgentId = current,
                }))
                : null);
        _graph.AgentRegistrationExistsAsync(Tenant, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => _registrations.ContainsKey(ci.ArgAt<string>(1)));
        _graph.UpdateAgentRegistrationSourceAgentIdAsync(Tenant, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                _registrations[ci.ArgAt<string>(1)] = ci.ArgAt<string>(2);
                return true;
            });
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private string WriteMapping(params (string Reg, string Source)[] rows)
    {
        var path = Path.Combine(_dir, "mapping.csv");
        var lines = new List<string> { "sdkRegistrationId,sourceAgentId" };
        lines.AddRange(rows.Select(r => $"{r.Reg},{r.Source}"));
        File.WriteAllText(path, string.Join("\n", lines));
        return path;
    }

    private Task<int> InvokeAsync(IDedupBackupWriter? backupWriter, params string[] args)
    {
        var command = DedupCommand.CreateCommand(_logger, _config, _graph, backupWriter);
        return command.InvokeAsync(args);
    }

    private Task<int> InvokeAsync(params string[] args) => InvokeAsync(_backupWriter, args);

    [Fact]
    public async Task DryRun_NoPatch_Exit0()
    {
        _registrations["reg-a"] = null;
        var mapping = WriteMapping(("reg-a", OciId));

        var exitCode = await InvokeAsync("--mapping", mapping, "--tenant-id", Tenant);

        exitCode.Should().Be(0);
        await _graph.DidNotReceiveWithAnyArgs().UpdateAgentRegistrationSourceAgentIdAsync(default!, default!, default!, default);
        await _backupWriter.DidNotReceiveWithAnyArgs().WriteAsync(default!, default!, default);
        _logger.AllOutput.Should().Contain("reg-a").And.Contain(OciId).And.Contain("--apply");
    }

    [Fact]
    public async Task Apply_WritesBackupBeforeFirstPatch()
    {
        _registrations["reg-a"] = null;
        _registrations["reg-b"] = IdentityId;
        var mapping = WriteMapping(("reg-a", OciId), ("reg-b", BedrockId));
        string? backupPath = null;
        string? backupContent = null;
        _backupWriter.WriteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                backupPath = ci.ArgAt<string>(0);
                backupContent = ci.ArgAt<string>(1);
                return Task.CompletedTask;
            });

        var exitCode = await InvokeAsync("--mapping", mapping, "--tenant-id", Tenant, "--apply");

        exitCode.Should().Be(0);
        Received.InOrder(() =>
        {
            _backupWriter.WriteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
            _graph.UpdateAgentRegistrationSourceAgentIdAsync(Tenant, "reg-a", OciId, Arg.Any<CancellationToken>());
            _graph.UpdateAgentRegistrationSourceAgentIdAsync(Tenant, "reg-b", BedrockId, Arg.Any<CancellationToken>());
        });

        Path.GetDirectoryName(backupPath).Should().Be(_dir);
        Path.GetFileName(backupPath).Should().MatchRegex(@"^mapping\.backup-\d{14}\.json$");
        using var backup = JsonDocument.Parse(backupContent!);
        var saved = backup.RootElement.GetProperty("registrations").EnumerateArray()
            .Select(r => r.GetProperty("registration"))
            .ToList();
        saved.Select(r => r.GetProperty("id").GetString()).Should().Equal("reg-a", "reg-b");
        saved[1].GetProperty("sourceAgentId").GetString().Should().Be(IdentityId, "the backup holds the value before the PATCH");
    }

    [Fact]
    public async Task Apply_PartialFailure_Exit1()
    {
        _registrations["reg-a"] = null;
        _registrations["reg-b"] = null;
        _graph.UpdateAgentRegistrationSourceAgentIdAsync(Tenant, "reg-b", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("The request timed out."));
        var mapping = WriteMapping(("reg-a", OciId), ("reg-b", BedrockId));

        var exitCode = await InvokeAsync(backupWriter: null, "--mapping", mapping, "--tenant-id", Tenant, "--apply");

        exitCode.Should().Be(1);
        _registrations["reg-a"].Should().Be(OciId, "a failure on one row must not stop the others");
        Directory.GetFiles(_dir, "mapping.backup-*.json").Should().ContainSingle("the default writer saves the backup next to the mapping");
        _logger.AllOutput.Should().Contain("reg-b").And.Contain("The request timed out.");
    }

    [Fact]
    public async Task Apply_ValueNotConfirmedAfterPatch_Exit1()
    {
        _registrations["reg-a"] = null;
        // PATCH reports success but the value does not change.
        _graph.UpdateAgentRegistrationSourceAgentIdAsync(Tenant, "reg-a", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        var mapping = WriteMapping(("reg-a", OciId));

        var exitCode = await InvokeAsync("--mapping", mapping, "--tenant-id", Tenant, "--apply");

        exitCode.Should().Be(1);
        await _graph.Received(1).UpdateAgentRegistrationSourceAgentIdAsync(Tenant, "reg-a", OciId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Apply_AlreadySetOnly_NoPatch()
    {
        _registrations["reg-a"] = OciId.ToUpperInvariant();
        var mapping = WriteMapping(("reg-a", OciId));

        var exitCode = await InvokeAsync("--mapping", mapping, "--tenant-id", Tenant, "--apply");

        exitCode.Should().Be(0);
        await _graph.DidNotReceiveWithAnyArgs().UpdateAgentRegistrationSourceAgentIdAsync(default!, default!, default!, default);
        await _backupWriter.DidNotReceiveWithAnyArgs().WriteAsync(default!, default!, default);
    }

    [Fact]
    public async Task Apply_ConflictRow_SkippedAndExit1()
    {
        _registrations["reg-a"] = null;
        _registrations["reg-b"] = "arn:aws:bedrock:us-east-1:123456789012:agent/OTHER";
        var mapping = WriteMapping(("reg-a", OciId), ("reg-b", BedrockId));

        var exitCode = await InvokeAsync("--mapping", mapping, "--tenant-id", Tenant, "--apply");

        exitCode.Should().Be(1);
        await _graph.Received(1).UpdateAgentRegistrationSourceAgentIdAsync(Tenant, "reg-a", OciId, Arg.Any<CancellationToken>());
        await _graph.DidNotReceive().UpdateAgentRegistrationSourceAgentIdAsync(Tenant, "reg-b", Arg.Any<string>(), Arg.Any<CancellationToken>());
        _logger.AllOutput.Should().Contain("--force");
    }

    [Fact]
    public async Task Apply_BackupWriteFails_NoPatchAndExit1()
    {
        _registrations["reg-a"] = null;
        _backupWriter.WriteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("Disk full."));
        var mapping = WriteMapping(("reg-a", OciId));

        var exitCode = await InvokeAsync("--mapping", mapping, "--tenant-id", Tenant, "--apply");

        exitCode.Should().Be(1);
        await _graph.DidNotReceiveWithAnyArgs().UpdateAgentRegistrationSourceAgentIdAsync(default!, default!, default!, default);
        _logger.AllOutput.Should().Contain("Disk full.");
    }

    [Fact]
    public async Task LookupFailed_ShownInPlanAndExit1()
    {
        // reg-x is unknown to GET, and existence cannot be confirmed either way.
        _graph.AgentRegistrationExistsAsync(Tenant, "reg-x", Arg.Any<CancellationToken>()).Returns((bool?)null);
        var mapping = WriteMapping(("reg-x", OciId));

        var exitCode = await InvokeAsync("--mapping", mapping, "--tenant-id", Tenant);

        exitCode.Should().Be(1);
        _logger.AllOutput.Should().Contain("lookup failed — check your sign-in/permissions and retry");
    }

    [Fact]
    public async Task NotFound_Exit1()
    {
        var mapping = WriteMapping(("reg-missing", OciId));

        var exitCode = await InvokeAsync("--mapping", mapping, "--tenant-id", Tenant);

        exitCode.Should().Be(1);
        _logger.AllOutput.Should().Contain("not found");
    }

    [Fact]
    public async Task UnknownSourceAgentIdFormat_WarnsButStillApplies()
    {
        _registrations["reg-a"] = null;
        var mapping = WriteMapping(("reg-a", "custom-agent-id"));

        var exitCode = await InvokeAsync("--mapping", mapping, "--tenant-id", Tenant, "--apply");

        exitCode.Should().Be(0);
        _registrations["reg-a"].Should().Be("custom-agent-id");
        _logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("custom-agent-id"));
    }

    [Fact]
    public async Task MissingMappingFile_Error()
    {
        var missing = Path.Combine(_dir, "missing.csv");

        var exitCode = await InvokeAsync("--mapping", missing, "--tenant-id", Tenant);

        exitCode.Should().Be(1);
        _logger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains(missing));
        await _graph.DidNotReceiveWithAnyArgs().GetAgentRegistrationAsync(default!, default!, default);
    }

    [Fact]
    public async Task MappingParseErrors_AllPrintedAndExit1WithoutLookup()
    {
        var mapping = Path.Combine(_dir, "mapping.csv");
        File.WriteAllText(mapping, "sdkRegistrationId,sourceAgentId\nreg-a,\n,ocid1.genaiagent.x\nreg-b,ocid1.genaiagent.y\n");

        var exitCode = await InvokeAsync("--mapping", mapping, "--tenant-id", Tenant);

        exitCode.Should().Be(1);
        _logger.AllOutput.Should().Contain("line 2").And.Contain("line 3");
        await _graph.DidNotReceiveWithAnyArgs().GetAgentRegistrationAsync(default!, default!, default);
    }

    [Fact]
    public async Task MappingHeaderOnly_Exit1()
    {
        var mapping = WriteMapping();

        var exitCode = await InvokeAsync("--mapping", mapping, "--tenant-id", Tenant);

        exitCode.Should().Be(1);
        _logger.AllOutput.Should().Contain($"No mapping rows found in {mapping}.");
    }

    [Fact]
    public async Task TenantIdOmitted_ReadFromConfig()
    {
        _registrations["reg-a"] = null;
        _config.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new Agent365Config { TenantId = Tenant });
        var mapping = WriteMapping(("reg-a", OciId));

        var exitCode = await InvokeAsync("--mapping", mapping);

        exitCode.Should().Be(0);
        await _graph.Received(1).GetAgentRegistrationAsync(Tenant, "reg-a", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TenantIdOmittedAndNoConfig_Exit1()
    {
        _config.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).ThrowsAsync(new ConfigFileNotFoundException());
        var mapping = WriteMapping(("reg-a", OciId));

        var exitCode = await InvokeAsync("--mapping", mapping);

        exitCode.Should().Be(1);
        _logger.AllOutput.Should().Contain("--tenant-id");
        await _graph.DidNotReceiveWithAnyArgs().GetAgentRegistrationAsync(default!, default!, default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NextStepTextPrinted(bool apply)
    {
        _registrations["reg-a"] = null;
        var mapping = WriteMapping(("reg-a", OciId));
        var args = new List<string> { "--mapping", mapping, "--tenant-id", Tenant };
        if (apply) args.Add("--apply");

        var exitCode = await InvokeAsync(args.ToArray());

        exitCode.Should().Be(0);
        _logger.Entries.Should().Contain(e => e.Message == NextStepText);
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public string AllOutput => string.Join("\n", Entries.Select(e => e.Message));
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
