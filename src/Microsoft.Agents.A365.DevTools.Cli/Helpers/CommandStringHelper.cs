// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Agents.A365.DevTools.Cli.Services;

namespace Microsoft.Agents.A365.DevTools.Cli.Helpers;

/// <summary>
/// Helper methods for safely constructing command strings and preventing injection attacks.
/// </summary>
public static class CommandStringHelper
{
    private const string RedactedValue = "<redacted>";

    private enum OptionRedactionMode
    {
        None,
        Secret,
        TenantId,
        AgentName,
        ObjectId
    }

    private static readonly HashSet<string> SensitiveValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--access-token",
        "--api-key",
        "--auth-token",
        "--client-secret",
        "--idp-client-secret",
        "--password",
        "--refresh-token",
        "--token"
    };

    private static readonly HashSet<string> TenantValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--tenant-id",
        "--tenant"
    };

    private static readonly HashSet<string> AgentNameValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--agent-name",
        "-n"
    };

    private static readonly HashSet<string> ObjectIdValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--agent-blueprint-id",
        "--app-id",
        "--resource-app-id",
        "--environment-id",
        "--service-tree-id"
    };

    /// <summary>
    /// Escapes a string for safe use in PowerShell single-quoted strings.
    /// In PowerShell single-quoted strings, only single quotes need escaping (doubled).
    /// </summary>
    /// <param name="input">The string to escape</param>
    /// <returns>The escaped string safe for PowerShell single-quoted context</returns>
    public static string EscapePowerShellString(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        // In PowerShell single-quoted strings, only single quotes need escaping
        return input.Replace("'", "''");
    }

    /// <summary>
    /// Checks if a string contains characters that could be dangerous in command contexts.
    /// This is useful for validation and logging purposes.
    /// </summary>
    /// <param name="input">The string to check</param>
    /// <returns>True if the string contains potentially dangerous characters</returns>
    public static bool ContainsDangerousCharacters(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return false;
        }

        var dangerous = new[] { '\'', '"', ';', '`', '$', '&', '|', '<', '>', '\n', '\r', '\t' };
        return input.IndexOfAny(dangerous) >= 0;
    }

    /// <summary>
    /// Formats a command line for diagnostics while redacting secrets and pseudonymizing
    /// tenant IDs, agent names, object IDs, UPNs, and OS path usernames.
    /// </summary>
    public static string FormatForDisplay(string executable, IReadOnlyList<string> args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(args);

        var formattedArgs = FormatArgumentsForDisplay(args);
        return string.IsNullOrEmpty(formattedArgs)
            ? executable
            : $"{executable} {formattedArgs}";
    }

    /// <summary>
    /// Formats a command line for interactive console display: quotes values containing whitespace
    /// and masks secret-bearing options while keeping non-secret options readable and copyable.
    /// </summary>
    public static string FormatForConsole(string executable, IReadOnlyList<string> args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(args);

        var formattedArgs = FormatArgumentsForConsole(args);
        return string.IsNullOrEmpty(formattedArgs)
            ? executable
            : $"{executable} {formattedArgs}";
    }

    /// <summary>
    /// Formats CLI arguments for interactive console display (masking secrets and quoting multiword values).
    /// </summary>
    public static string FormatArgumentsForConsole(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var formatted = new List<string>(args.Count);
        var redactNextSecret = false;

        foreach (var arg in args)
        {
            if (redactNextSecret)
            {
                if (IsKnownSecretOptionToken(arg))
                {
                    redactNextSecret = false;
                }
                else
                {
                    formatted.Add(RedactedValue);
                    redactNextSecret = false;
                    continue;
                }
            }

            var delimiterIndex = arg.IndexOfAny(['=', ':']);
            if (delimiterIndex > 0)
            {
                var optionName = arg[..delimiterIndex];
                if (SensitiveValueOptions.Contains(optionName))
                {
                    formatted.Add($"{optionName}{arg[delimiterIndex]}{RedactedValue}");
                    continue;
                }
            }

            redactNextSecret = SensitiveValueOptions.Contains(arg);
            formatted.Add(QuoteArgumentIfNeeded(arg));
        }

        return string.Join(" ", formatted);
    }

    /// <summary>
    /// Formats CLI arguments before joining so multiword values (e.g. --agent-name "Demo Agent"),
    /// inline '=' or ':' delimiters, and bundled/attached short options (-nValue, -vnValue, -vn Value)
    /// are sanitized atomically.
    /// </summary>
    public static string FormatArgumentsForDisplay(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var redactedArgs = new List<string>(args.Count);
        var nextMode = OptionRedactionMode.None;

        foreach (var arg in args)
        {
            if (nextMode != OptionRedactionMode.None)
            {
                // If the previous option was missing its value and the next token is itself a flag/option,
                // do not consume that option token as a value (otherwise a following secret option would leak).
                if ((nextMode != OptionRedactionMode.Secret && IsOptionToken(arg))
                    || (nextMode == OptionRedactionMode.Secret && IsKnownSecretOptionToken(arg)))
                {
                    nextMode = OptionRedactionMode.None;
                }
                else
                {
                    redactedArgs.Add(ApplyOptionRedaction(nextMode, arg));
                    nextMode = OptionRedactionMode.None;
                    continue;
                }
            }

            var delimiterIndex = arg.IndexOfAny(['=', ':']);
            if (delimiterIndex > 0)
            {
                var optionName = arg[..delimiterIndex];
                var inlineMode = GetOptionRedactionMode(optionName);
                if (inlineMode != OptionRedactionMode.None)
                {
                    var delimiter = arg[delimiterIndex];
                    var rawValue = arg[(delimiterIndex + 1)..];
                    redactedArgs.Add($"{optionName}{delimiter}{ApplyOptionRedaction(inlineMode, rawValue)}");
                    continue;
                }
            }

            // System.CommandLine accepts bundled/attached short-option values like -nDemoAgent or -vnDemoAgent.
            if (TrySplitBundledAttachedAgentName(arg, out var shortPrefix, out var attachedValue))
            {
                redactedArgs.Add(shortPrefix + LogRedactionService.RedactAgentName(attachedValue));
                continue;
            }

            nextMode = GetOptionRedactionMode(arg);
            redactedArgs.Add(nextMode != OptionRedactionMode.None
                ? arg
                : LogRedactionService.SanitizeRuntimeLogLine(arg));
        }

        return string.Join(" ", redactedArgs);
    }

    private static bool IsKnownSecretOptionToken(string arg)
    {
        if (SensitiveValueOptions.Contains(arg))
            return true;

        var delimiterIndex = arg.IndexOfAny(['=', ':']);
        return delimiterIndex > 0 && SensitiveValueOptions.Contains(arg[..delimiterIndex]);
    }

    private static bool IsOptionToken(string arg)
    {
        if (string.IsNullOrEmpty(arg) || arg[0] != '-')
            return false;

        if (arg.StartsWith("--", StringComparison.Ordinal) && arg.Length > 2)
            return true;

        if (GetOptionRedactionMode(arg) != OptionRedactionMode.None)
            return true;

        var delimiterIndex = arg.IndexOfAny(['=', ':']);
        if (delimiterIndex > 1 && GetOptionRedactionMode(arg[..delimiterIndex]) != OptionRedactionMode.None)
            return true;

        return TrySplitBundledAttachedAgentName(arg, out _, out _);
    }

    private static bool NeedsQuoting(string arg) =>
        arg.Any(char.IsWhiteSpace)
        || arg.Contains('\'', StringComparison.Ordinal)
        || arg.Contains('"', StringComparison.Ordinal);

    private static string QuoteArgumentIfNeeded(string arg)
    {
        if (string.IsNullOrEmpty(arg) || !NeedsQuoting(arg))
            return arg;

        // Keep inline option prefixes and delimiters outside quotes so CLI option redactors still match.
        if (arg[0] == '-')
        {
            // Check bundled/attached short agent-name options first so ':' or '=' inside an attached value
            // (for example '-nFinance:Payroll Confidential') is quoted as part of the value rather than treated as a delimiter.
            if (TrySplitBundledAttachedAgentName(arg, out var shortPrefix, out var attachedValue))
            {
                return attachedValue[0] is '=' or ':'
                    ? shortPrefix + attachedValue[0] + QuoteValue(attachedValue[1..])
                    : shortPrefix + QuoteValue(attachedValue);
            }

            var delimiterIndex = arg.IndexOfAny(['=', ':']);
            if (delimiterIndex > 1 && !arg[..delimiterIndex].Any(char.IsWhiteSpace))
                return arg[..(delimiterIndex + 1)] + QuoteValue(arg[(delimiterIndex + 1)..]);
        }

        return QuoteValue(arg);
    }

    private static string QuoteValue(string value)
    {
        var sanitized = EscapeNewlines(value);
        return sanitized.Contains('\'', StringComparison.Ordinal)
            ? $"\"{sanitized.Replace("\"", "\\\"", StringComparison.Ordinal)}\""
            : $"'{sanitized}'";
    }

    private static string EscapeNewlines(string value) =>
        value.Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private static bool IsBundledShortAgentNameOption(string token)
    {
        if (token.Length < 2 || token[0] != '-' || token[^1] != 'n')
            return false;

        for (var i = 1; i < token.Length - 1; i++)
        {
            if (token[i] is not ('v' or 'y'))
                return false;
        }

        return true;
    }

    private static bool TrySplitBundledAttachedAgentName(string arg, out string prefix, out string value)
    {
        prefix = string.Empty;
        value = string.Empty;
        if (arg.Length <= 2 || arg[0] != '-' || arg[1] == '-')
            return false;

        var idx = 1;
        while (idx < arg.Length && arg[idx] is 'v' or 'y')
            idx++;

        if (idx >= arg.Length || arg[idx] != 'n' || idx + 1 >= arg.Length)
            return false;

        prefix = arg[..(idx + 1)];
        value = arg[(idx + 1)..];
        return true;
    }

    private static OptionRedactionMode GetOptionRedactionMode(string optionName)
    {
        if (SensitiveValueOptions.Contains(optionName))
            return OptionRedactionMode.Secret;
        if (TenantValueOptions.Contains(optionName))
            return OptionRedactionMode.TenantId;
        if (AgentNameValueOptions.Contains(optionName) || IsBundledShortAgentNameOption(optionName))
            return OptionRedactionMode.AgentName;
        if (ObjectIdValueOptions.Contains(optionName))
            return OptionRedactionMode.ObjectId;
        return OptionRedactionMode.None;
    }

    private static string ApplyOptionRedaction(OptionRedactionMode mode, string value) => mode switch
    {
        OptionRedactionMode.Secret => RedactedValue,
        OptionRedactionMode.TenantId => LogRedactionService.RedactTenantId(value),
        OptionRedactionMode.AgentName => LogRedactionService.RedactAgentName(value),
        OptionRedactionMode.ObjectId => LogRedactionService.RedactObjectId(value),
        _ => LogRedactionService.SanitizeRuntimeLogLine(value)
    };
}
