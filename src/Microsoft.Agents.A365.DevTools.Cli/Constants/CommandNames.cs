// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Agents.A365.DevTools.Cli.Constants;

/// <summary>
/// Constants for CLI command names used throughout the application.
/// Centralizes command name strings to prevent typos and improve maintainability.
/// </summary>
public static class CommandNames
{
    // Main commands
    public const string Setup = "setup";
    public const string Deploy = "deploy";
    public const string Config = "config";
    public const string Publish = "publish";
    public const string Cleanup = "cleanup";
    public const string Develop = "develop";
    public const string DevelopMcp = "develop-mcp";
    public const string QueryEntra = "query-entra";
    public const string CreateInstance = "create-instance";
    public const string Logs = "logs";

    // Fixed safe fallback log filename when no recognized root command is present (Rules 3 & 5)
    public const string DefaultLogCommandName = "cli";
    public const string LegacyDefaultLogCommandName = "default";

    public static readonly IReadOnlySet<string> RecognizedRootCommands = new HashSet<string>(StringComparer.Ordinal)
    {
        Setup,
        Deploy,
        Config,
        Publish,
        Cleanup,
        Develop,
        DevelopMcp,
        QueryEntra,
        CreateInstance,
        Logs
    };

    /// <summary>
    /// Returns true if <paramref name="commandName"/> is a recognized root command name or safe fallback log name.
    /// </summary>
    public static bool IsRecognizedLogCommandName(string? commandName) =>
        !string.IsNullOrWhiteSpace(commandName)
        && (RecognizedRootCommands.Contains(commandName)
            || string.Equals(commandName, DefaultLogCommandName, StringComparison.Ordinal)
            || string.Equals(commandName, LegacyDefaultLogCommandName, StringComparison.Ordinal));

    /// <summary>
    /// Resolves a safe log command name strictly from the first CLI token so preceding option values
    /// (e.g. --agent-name or --tenant-id) can never become part of a log filename (Rules 3 &amp; 5).
    /// </summary>
    public static string ResolveLogCommandName(IReadOnlyList<string>? args)
    {
        if (args is null || args.Count == 0)
            return DefaultLogCommandName;

        var firstToken = args[0];
        if (string.IsNullOrWhiteSpace(firstToken) || firstToken.StartsWith("-", StringComparison.Ordinal))
            return DefaultLogCommandName;

        var normalized = firstToken.Trim()
            .ToLowerInvariant()
            .Replace(" ", "-", StringComparison.Ordinal)
            .Replace("_", "-", StringComparison.Ordinal);

        return RecognizedRootCommands.Contains(normalized)
            ? normalized
            : DefaultLogCommandName;
    }
}
