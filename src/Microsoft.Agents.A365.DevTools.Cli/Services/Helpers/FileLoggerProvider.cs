// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;

/// <summary>
/// Simple file logger provider for structured log files.
/// Writes sanitized log entries with timestamps and log levels so local runtime logs
/// retain forensic correlation without recording raw tokens, UPNs, tenant IDs, agent names, or object IDs.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    private static readonly Regex PlaceholderPattern = new(
        @"\{\{|\}\}|\{([^}:,]+)((?:,[^}:]+)?(?::[^}]+)?)\}",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex DiagnosticPrefixPattern = new(
        @"(?:Trace\s*Id|Correlation\s*Id(?:\s*\(x-ms-correlation-id\))?|x-ms-correlation-id|request-id|client-request-id)[""']?\s*[:=]\s*[""']?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly HashSet<string> SecretPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Secret",
        "ClientSecret",
        "AgentBlueprintClientSecret",
        "IdpClientSecret",
        "SecretText",
        "Password",
        "Token",
        "AccessToken",
        "RefreshToken",
        "IdToken",
        "AuthToken",
        "BearerToken",
        "ApiKey",
        "PrivateKey",
        "ClientKey"
    };

    private static readonly HashSet<string> TenantPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "TenantId",
        "Tenant",
        "OldTenant",
        "NewTenant",
        "ReturnedTenant",
        "RequestedTenant"
    };

    private static readonly HashSet<string> UserPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "User",
        "UserName",
        "Upn",
        "LoginHint",
        "ReturnedUser",
        "RequestedUser",
        "Email",
        "ManagerEmail"
    };

    private static readonly HashSet<string> AgentNamePropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "AgentName",
        "AgentDisplayName",
        "BlueprintDisplayName",
        "BlueprintName",
        "InstanceDisplayName",
        "DisplayName",
        "BotName",
        "AppName",
        "CredentialName",
        "PublicClients",
        "A365Proxy"
    };

    private static readonly HashSet<string> ObjectIdPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "BlueprintId",
        "BlueprintAppId",
        "BlueprintSpId",
        "Blueprint",
        "SpId",
        "SpObjectId",
        "IdentitySpId",
        "UserId",
        "AgentUserId",
        "InstanceId",
        "RegistrationId",
        "RegId",
        "ObjectId",
        "StoredObjectId",
        "SelectedObjectId",
        "ResourceId",
        "ResourceAppId",
        "ResourceSpId",
        "ClientSpId",
        "ApplicationId",
        "AppObjectId",
        "ConfigId",
        "ResolvedId",
        "CachedId",
        "OldId",
        "NewId",
        "ClientAppId",
        "ClientId",
        "AppId",
        "BotId",
        "MsiId",
        "CredentialId",
        "SubscriptionId",
        "Id"
    };

    private readonly string _filePath;
    private readonly LogLevel _minimumLevel;
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new();
    private readonly object _lock = new();

    public FileLoggerProvider(string filePath)
    {
        _filePath = filePath;
        // File logger accepts Trace and above once events reach this provider.
        // The effective minimum is bounded by the global SetMinimumLevel configured
        // by the application. If Program.cs sets SetMinimumLevel(Debug), Trace
        // messages are filtered out before they reach this provider — provider-specific
        // filters cannot lower the floor below the global minimum. To capture Trace
        // in the log file, the global minimum must be Trace, and other providers
        // (such as the console) should be filtered up to the desired minimum level.
        _minimumLevel = LogLevel.Trace;

        // Ensure directory exists
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    public ILogger CreateLogger(string categoryName)
    {
        return _loggers.GetOrAdd(categoryName, name => new FileLogger(name, _filePath, _minimumLevel, _lock));
    }

    public void Dispose()
    {
        _loggers.Clear();
    }

    private sealed class FileLogger : ILogger
    {
        private readonly string _categoryName;
        private readonly string _filePath;
        private readonly LogLevel _minimumLevel;
        private readonly object _lock;

        public FileLogger(string categoryName, string filePath, LogLevel minimumLevel, object lockObject)
        {
            _categoryName = categoryName;
            _filePath = filePath;
            _minimumLevel = minimumLevel;
            _lock = lockObject;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= _minimumLevel;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var message = FormatSanitizedMessage(state, exception, formatter);
            if (string.IsNullOrEmpty(message))
            {
                return;
            }

            var sanitizedMessage = LogRedactionService.SanitizeRuntimeLogLine(message);

            var logLevelString = logLevel switch
            {
                LogLevel.Trace => "TRC",
                LogLevel.Debug => "DBG",
                LogLevel.Information => "INF",
                LogLevel.Warning => "WRN",
                LogLevel.Error => "ERR",
                LogLevel.Critical => "CRT",
                _ => "UNK"
            };

            var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            var logEntry = $"[{timestamp}] [{logLevelString}] {sanitizedMessage}";

            if (exception != null)
            {
                logEntry += Environment.NewLine + LogRedactionService.SanitizeRuntimeLogLine(exception.ToString());
            }

            // Thread-safe file writing
            lock (_lock)
            {
                try
                {
                    File.AppendAllText(_filePath, logEntry + Environment.NewLine);
                }
                catch
                {
                    // Silently fail if file cannot be written
                    // Don't throw exceptions from logging code
                }
            }
        }

        private static string FormatSanitizedMessage<TState>(
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (state is not IReadOnlyList<KeyValuePair<string, object?>> properties || properties.Count <= 1)
            {
                return formatter(state, exception);
            }

            string? originalFormat = null;
            var hasSensitiveProperty = false;
            for (var i = 0; i < properties.Count; i++)
            {
                var kvp = properties[i];
                if (string.Equals(kvp.Key, "{OriginalFormat}", StringComparison.Ordinal))
                {
                    originalFormat = kvp.Value as string;
                }
                else if (IsSensitivePropertyKey(kvp.Key))
                {
                    hasSensitiveProperty = true;
                }
            }

            if (!hasSensitiveProperty || string.IsNullOrEmpty(originalFormat))
            {
                return formatter(state, exception);
            }

            try
            {
                var positionalIndex = 0;
                return PlaceholderPattern.Replace(originalFormat, match =>
                {
                    if (match.Value == "{{")
                        return "{";
                    if (match.Value == "}}")
                        return "}";

                    var key = match.Groups[1].Value;
                    var formatSuffix = match.Groups[2].Value;

                    object? rawValue = null;
                    if (positionalIndex < properties.Count
                        && string.Equals(properties[positionalIndex].Key, key, StringComparison.Ordinal))
                    {
                        rawValue = properties[positionalIndex].Value;
                    }
                    else
                    {
                        for (var i = 0; i < properties.Count; i++)
                        {
                            if (string.Equals(properties[i].Key, key, StringComparison.Ordinal))
                            {
                                rawValue = properties[i].Value;
                                break;
                            }
                        }
                    }

                    positionalIndex++;

                    var value = SanitizePropertyValue(key, rawValue, originalFormat, match.Index);
                    if (value is null)
                        return "(null)";

                    return string.IsNullOrEmpty(formatSuffix)
                        ? Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
                        : string.Format(CultureInfo.InvariantCulture, $"{{0{formatSuffix}}}", value);
                });
            }
            catch (RegexMatchTimeoutException)
            {
                // Fail closed: never fall back to unredacted formatter output when sensitive properties exist.
                return LogRedactionService.RedactionTimeoutPlaceholder;
            }
            catch
            {
                // Fail closed so sensitive structured properties are never written raw on a format error.
                return "<log-formatting-redacted>";
            }
        }

        private static bool IsSensitivePropertyKey(string key) =>
            SecretPropertyNames.Contains(key)
            || TenantPropertyNames.Contains(key)
            || UserPropertyNames.Contains(key)
            || AgentNamePropertyNames.Contains(key)
            || ObjectIdPropertyNames.Contains(key)
            || string.Equals(key, "Name", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "SubscriptionName", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "CommandLine", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "Args", StringComparison.OrdinalIgnoreCase);

        private static object? SanitizePropertyValue(
            string key,
            object? value,
            string originalFormat,
            int placeholderIndex)
        {
            if (value is null)
                return null;

            var stringValue = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(stringValue))
                return value;

            if (SecretPropertyNames.Contains(key))
                return "<REDACTED>";

            if (string.Equals(key, "CommandLine", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "Args", StringComparison.OrdinalIgnoreCase))
            {
                return LogRedactionService.SanitizeRuntimeLogLine(stringValue);
            }

            if (TenantPropertyNames.Contains(key))
                return LogRedactionService.RedactTenantId(stringValue);

            if (UserPropertyNames.Contains(key))
                return LogRedactionService.RedactUserIdentifier(stringValue);

            if (string.Equals(key, "SubscriptionName", StringComparison.OrdinalIgnoreCase))
                return LogRedactionService.HashIdentifier("sub", stringValue);

            if (AgentNamePropertyNames.Contains(key))
                return LogRedactionService.RedactAgentName(stringValue);

            if (string.Equals(key, "Name", StringComparison.OrdinalIgnoreCase)
                && IsSensitiveNameContext(originalFormat))
            {
                return LogRedactionService.RedactAgentName(stringValue);
            }

            if (ObjectIdPropertyNames.Contains(key))
            {
                // Preserve diagnostic IDs (e.g. "CorrelationId: {Id}") so traces remain linkable.
                if (string.Equals(key, "Id", StringComparison.OrdinalIgnoreCase)
                    && DiagnosticPrefixPattern.IsMatch(originalFormat[..placeholderIndex]))
                {
                    return value;
                }

                return LogRedactionService.RedactObjectId(stringValue);
            }

            return value;
        }

        private static bool IsSensitiveNameContext(string originalFormat) =>
            originalFormat.Contains("blueprint", StringComparison.OrdinalIgnoreCase)
            || originalFormat.Contains("federated credential", StringComparison.OrdinalIgnoreCase)
            || originalFormat.Contains("FindApplication", StringComparison.OrdinalIgnoreCase);
    }
}
