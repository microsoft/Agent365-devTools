// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.CommandLine;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Commands;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Commands;

public class LogsCommandTests : IDisposable
{
    private readonly ILogger<LogsCommand> _logger = Substitute.For<ILogger<LogsCommand>>();
    private readonly ILogRedactionService _redactionService = Substitute.For<ILogRedactionService>();
    private readonly string _logsDir = Path.Combine(Path.GetTempPath(), $"a365-logs-src-{Guid.NewGuid():N}");
    private readonly string _outputDir = Path.Combine(Path.GetTempPath(), $"a365-logs-out-{Guid.NewGuid():N}");

    public LogsCommandTests()
    {
        Directory.CreateDirectory(_logsDir);
        Directory.CreateDirectory(_outputDir);
        _redactionService.Redact(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new LogRedactionResult("# redacted\n[INF] content", 0, 0, 0, 0));
    }

    [Fact]
    public async Task Export_InvalidCommandName_ExitsWithCode1()
    {
        var command = LogsCommand.CreateCommand(_logger, _redactionService, _logsDir);

        var result = await command.InvokeAsync(["export", "../../etc/passwd"]);

        result.Should().Be(1,
            because: "command names containing path separators must be rejected to prevent path traversal");
    }

    [Fact]
    public async Task Export_CommandNameWithUpperCase_ExitsWithCode1()
    {
        var command = LogsCommand.CreateCommand(_logger, _redactionService, _logsDir);

        var result = await command.InvokeAsync(["export", "Setup"]);

        result.Should().Be(1,
            because: "command names must match ^[a-z0-9-]+$ — uppercase is not allowed");
    }

    [Fact]
    public async Task Export_UnrecognizedCommandName_ExitsWithCode1()
    {
        var command = LogsCommand.CreateCommand(_logger, _redactionService, _logsDir);

        var result = await command.InvokeAsync(["export", "my-secret-agent", "--output", _outputDir]);

        result.Should().Be(1,
            because: "only recognized root CLI command names are allowed so option values can never become exported log filenames (Rules 3 & 5)");
    }

    [Fact]
    public async Task Export_NonexistentOutputDirectory_ExitsWithCode1()
    {
        var command = LogsCommand.CreateCommand(_logger, _redactionService, _logsDir);

        var result = await command.InvokeAsync(["export", "--output", Path.Combine(Path.GetTempPath(), $"no-such-dir-{Guid.NewGuid():N}")]);

        result.Should().Be(1,
            because: "a nonexistent --output directory must be rejected with exit code 1");
    }

    [Fact]
    public async Task Export_WhitespaceOutputDirectory_ExitsWithCode1()
    {
        var command = LogsCommand.CreateCommand(_logger, _redactionService, _logsDir);

        var result = await command.InvokeAsync(["export", "--output", "   "]);

        result.Should().Be(1,
            because: "a whitespace-only --output value must be rejected rather than falling through to Directory.Exists with a blank path");
    }

    [Fact]
    public async Task Export_MissingLogFile_ExitsWithCode1()
    {
        // Recognized command name whose log file does not exist in the isolated temp logs directory.
        var command = LogsCommand.CreateCommand(_logger, _redactionService, _logsDir);

        var result = await command.InvokeAsync(["export", CommandNames.Deploy, "--output", _outputDir]);

        result.Should().Be(1,
            because: "an explicitly requested recognized command log that does not exist must exit 1 so callers can detect the failure");
    }

    [Fact]
    public async Task Export_SuccessfulExport_WritesRedactedFileWithExpectedName()
    {
        // Requirement update (Rules 3 & 5): LogsCommand restricts exports to recognized root command
        // names, so this test uses an isolated temp logs directory with the recognized 'setup' name.
        var logPath = Path.Combine(_logsDir, $"a365.{CommandNames.Setup}.log");
        await File.WriteAllTextAsync(logPath, "[INF] Test log content");

        var command = LogsCommand.CreateCommand(_logger, _redactionService, _logsDir);

        var result = await command.InvokeAsync(["export", CommandNames.Setup, "--output", _outputDir]);

        result.Should().Be(0,
            because: "a successful export of a recognized command log must exit 0");
        var expectedFile = Path.Combine(_outputDir, $"a365.{CommandNames.Setup}.redacted.log");
        File.Exists(expectedFile).Should().BeTrue(
            because: "the exported file must be written as a365.{command}.redacted.log in the output directory");
    }

    [Fact]
    public async Task Export_RedactedAndUnrecognizedFilesExcludedFromAutoDiscovery_NotExported()
    {
        // Requirement update (Rules 3 & 5): auto-discovery must export only recognized command logs,
        // skipping both previously exported '.redacted.log' files and any unrecognized/poisoned filenames.
        var realLog = Path.Combine(_logsDir, $"a365.{CommandNames.Cleanup}.log");
        var redactedLog = Path.Combine(_logsDir, $"a365.{CommandNames.Cleanup}.redacted.log");
        var poisonedLog = Path.Combine(_logsDir, "a365.secret-agent-name.log");
        await File.WriteAllTextAsync(realLog, "[INF] Real cleanup log");
        await File.WriteAllTextAsync(redactedLog, "# already redacted");
        await File.WriteAllTextAsync(poisonedLog, "[INF] Poisoned filename log");

        var command = LogsCommand.CreateCommand(_logger, _redactionService, _logsDir);
        var exitCode = await command.InvokeAsync(["export", "--output", _outputDir]);

        exitCode.Should().Be(0,
            because: "the recognized cleanup log should export cleanly");
        _redactionService.Received(1).Redact(Arg.Any<string>(), realLog);
        _redactionService.DidNotReceive().Redact(Arg.Any<string>(), redactedLog);
        _redactionService.DidNotReceive().Redact(Arg.Any<string>(), poisonedLog);
        File.Exists(Path.Combine(_outputDir, "a365.secret-agent-name.redacted.log")).Should().BeFalse(
            because: "unrecognized log filenames must never be echoed into exported filenames (Rules 3 & 5)");
    }

    [Theory]
    [InlineData(new[] { "--agent-name", "SecretBot", "cleanup" }, CommandNames.DefaultLogCommandName)]
    [InlineData(new[] { "--tenant-id", "example.org", "setup", "all" }, CommandNames.DefaultLogCommandName)]
    [InlineData(new[] { "-nSecretBot", "cleanup" }, CommandNames.DefaultLogCommandName)]
    [InlineData(new[] { "unrecognized-token" }, CommandNames.DefaultLogCommandName)]
    [InlineData(new string[0], CommandNames.DefaultLogCommandName)]
    [InlineData(new[] { "cleanup", "--agent-name", "SecretBot" }, CommandNames.Cleanup)]
    [InlineData(new[] { "develop-mcp", "publish" }, CommandNames.DevelopMcp)]
    [InlineData(new[] { "query-entra", "inheritance" }, CommandNames.QueryEntra)]
    public void ResolveLogCommandName_RestrictsToRecognizedCommandsAndSafeFallback(string[] args, string expected)
    {
        CommandNames.ResolveLogCommandName(args).Should().Be(expected,
            because: "option values preceding a command or unrecognized tokens must fall back to 'cli' so sensitive values never become log filenames (Rules 3 & 5)");
    }

    public void Dispose()
    {
        try { Directory.Delete(_logsDir, recursive: true); } catch { }
        try { Directory.Delete(_outputDir, recursive: true); } catch { }
    }
}
