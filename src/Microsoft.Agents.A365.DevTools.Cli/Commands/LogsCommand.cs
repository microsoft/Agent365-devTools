// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Invocation;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Services;

namespace Microsoft.Agents.A365.DevTools.Cli.Commands;

public class LogsCommand
{
    public static Command CreateCommand(
        ILogger<LogsCommand> logger,
        ILogRedactionService logRedactionService,
        string? logsDirectory = null)
    {
        var logsCommand = new Command(CommandNames.Logs, "Manage CLI diagnostic logs");

        logsCommand.AddCommand(CreateExportCommand(logger, logRedactionService, logsDirectory));

        return logsCommand;
    }

    private static Command CreateExportCommand(
        ILogger<LogsCommand> logger,
        ILogRedactionService logRedactionService,
        string? logsDirectory = null)
    {
        var commandArg = new Argument<string?>(
            name: "command",
            description: "Name of the command whose log to export (e.g. setup, cleanup). Omit to export all available logs.",
            getDefaultValue: () => null);

        var outputOption = new Option<string?>(
            ["--output", "-o"],
            description: "Directory to write redacted log file(s) to. Defaults to the current directory.");

        var exportCommand = new Command("export", "Export a redacted copy of a log file safe to share with Microsoft support");
        exportCommand.AddArgument(commandArg);
        exportCommand.AddOption(outputOption);

        exportCommand.SetHandler(async (InvocationContext context) =>
        {
            var commandName = context.ParseResult.GetValueForArgument(commandArg);
            var outputDir = context.ParseResult.GetValueForOption(outputOption);
            var ct = context.GetCancellationToken();

            if (outputDir is not null && string.IsNullOrWhiteSpace(outputDir))
            {
                logger.LogError("Output directory cannot be empty or whitespace. Omit --output to use the current directory.");
                context.ExitCode = 1;
                return;
            }

            var outputDirectory = outputDir ?? Environment.CurrentDirectory;

            if (!Directory.Exists(outputDirectory))
            {
                logger.LogError("Output directory does not exist: {Dir}", outputDirectory);
                context.ExitCode = 1;
                return;
            }

            var logsDir = string.IsNullOrWhiteSpace(logsDirectory)
                ? ConfigService.GetLogsDirectory()
                : logsDirectory;

            IEnumerable<(string name, string logPath)> targets;

            if (!string.IsNullOrWhiteSpace(commandName))
            {
                if (!Regex.IsMatch(commandName, @"^[a-z0-9-]+$")
                    || !CommandNames.IsRecognizedLogCommandName(commandName))
                {
                    logger.LogError(
                        "Invalid or unrecognized command name '{CliCommand}'. Allowed command logs: {Allowed}.",
                        commandName,
                        string.Join(", ", CommandNames.RecognizedRootCommands.OrderBy(c => c, StringComparer.Ordinal)));
                    context.ExitCode = 1;
                    return;
                }

                targets = [(commandName, Path.Combine(logsDir, $"a365.{commandName}.log"))];
            }
            else
            {
                // Discover recognized a365.<command>.log files, excluding exported copies and
                // unrecognized filenames so stray option-derived names are never re-exported.
                targets = Directory.Exists(logsDir)
                    ? Directory.EnumerateFiles(logsDir, "a365.*.log")
                        .Where(path => !Path.GetFileNameWithoutExtension(path)
                            .EndsWith(".redacted", StringComparison.OrdinalIgnoreCase))
                        .Select(path =>
                        {
                            var fileName = Path.GetFileNameWithoutExtension(path); // e.g. a365.setup
                            var name = fileName.StartsWith("a365.", StringComparison.OrdinalIgnoreCase)
                                ? fileName["a365.".Length..]
                                : fileName;
                            return (name, path);
                        })
                        .Where(item => CommandNames.IsRecognizedLogCommandName(item.name))
                    : [];
            }

            var exported = 0;
            foreach (var (name, logPath) in targets)
            {
                if (!File.Exists(logPath))
                {
                    logger.LogWarning("No log found for '{CliCommand}'. Run the command first to generate one.", name);
                    context.ExitCode = 1;
                    continue;
                }

                try
                {
                    var content = await File.ReadAllTextAsync(logPath, ct);
                    var result = logRedactionService.Redact(content, logPath);

                    var outputFileName = $"a365.{name}.redacted.log";
                    var outputPath = Path.Combine(outputDirectory, outputFileName);
                    await File.WriteAllTextAsync(outputPath, result.RedactedContent, ct);

                    logger.LogInformation("Exporting redacted log for: {CliCommand}", name);
                    logger.LogInformation("  Redacted: {Emails} email(s), {Ids} id(s), {Tokens} JWT token(s), {Usernames} username(s)",
                        result.EmailsRedacted, result.IdsRedacted, result.TokensRedacted, result.UsernamesRedacted);
                    logger.LogInformation("  Output:   {OutputPath}", outputPath);
                    logger.LogInformation("");
                    exported++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    logger.LogError("Failed to export log for '{CliCommand}': {Message}", name, ex.Message);
                    context.ExitCode = 1;
                }
            }

            if (exported > 0)
            {
                logger.LogInformation("Share the redacted file(s) above when reporting issues.");
            }
            else if (string.IsNullOrWhiteSpace(commandName))
            {
                logger.LogWarning("No log files found in {LogsDir}. Run a command first.", logsDir);
                context.ExitCode = 1;
            }
        });

        return exportCommand;
    }
}
