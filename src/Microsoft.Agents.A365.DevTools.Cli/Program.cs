// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Agents.A365.DevTools.Cli.Commands;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Evaluate;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.CommandLine;
using System.CommandLine.Builder;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using System.Reflection;

namespace Microsoft.Agents.A365.DevTools.Cli;

class Program
{
    static async Task<int> Main(string[] args)
    {
        // Detect which command is being run for log file naming
        var commandName = DetectCommandName(args);
        var logFilePath = ConfigService.GetCommandLogPath(commandName);

        // Check if verbose flag is present to adjust logging level
        var isVerbose = args.Contains("--verbose") || args.Contains("-v");
        var logLevel = isVerbose ? LogLevel.Debug : LogLevel.Information;

        // Write a run-start separator directly to the log file before the DI logger is ready.
        // This makes it easy to find where each invocation begins when reviewing the log.
        if (!string.IsNullOrEmpty(logFilePath))
        {
            try
            {
                var commandLine = CommandStringHelper.FormatForDisplay("a365", args);
                var separator =
                    Environment.NewLine +
                    "============================================================" + Environment.NewLine +
                    $"Command : {commandLine}" + Environment.NewLine +
                    $"Started : {DateTime.Now:yyyy-MM-dd HH:mm:ss}" + Environment.NewLine +
                    "============================================================" + Environment.NewLine;
                File.AppendAllText(logFilePath, separator);
            }
            catch { }
        }

        // Configure Microsoft.Extensions.Logging with clean console formatter
        var loggerFactory = LoggerFactoryHelper.CreateCleanLoggerFactory(logLevel);
        var startupLogger = loggerFactory.CreateLogger("Program");

        try
        {
            // Log startup info (debug level - not shown to users by default on console, but always in log file)
            startupLogger.LogDebug("==========================================================");
            startupLogger.LogDebug("Agent 365 CLI - Command: {Command}", commandName);
            startupLogger.LogDebug("Version: {Version}", GetDisplayVersion());
            startupLogger.LogDebug("Log file: {LogFile}", logFilePath);
            startupLogger.LogDebug("Started at: {Time}", DateTime.Now);
            startupLogger.LogDebug("==========================================================");

            // Log version information
            var version = GetDisplayVersion();

            // Set up dependency injection
            var services = new ServiceCollection();
            ConfigureServices(services, logLevel, logFilePath);
            using var serviceProvider = services.BuildServiceProvider();
            Services.Internal.HttpClientFactory.ConfigureLogging(serviceProvider.GetRequiredService<ILoggerFactory>());

            // Notice and version checks run concurrently — worst-case startup delay is ~2s, not ~4s.
            using var noticeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var versionCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

            var noticeService = serviceProvider.GetRequiredService<INoticeService>();
            var versionCheckService = serviceProvider.GetRequiredService<IVersionCheckService>();

            var noticeTask = noticeService.CheckForNoticeAsync(noticeCts.Token);
            var versionTask = versionCheckService.CheckForUpdatesAsync(versionCts.Token);

            await Task.WhenAll(
                noticeTask.ContinueWith(_ => { }, TaskContinuationOptions.None),
                versionTask.ContinueWith(_ => { }, TaskContinuationOptions.None));

            // Display notice result
            try
            {
                var noticeResult = await noticeTask;
                if (noticeResult.HasNotice)
                {
                    const string separator = "------------------------------------------------------------";
                    startupLogger.LogWarning("");
                    startupLogger.LogWarning(separator);
                    startupLogger.LogWarning("URGENT NOTICE");
                    startupLogger.LogWarning(separator);
                    startupLogger.LogWarning("{Message}", noticeResult.Message);
                    startupLogger.LogWarning("");
                    startupLogger.LogWarning("To update, run: {Command}", noticeResult.UpdateCommand);
                    startupLogger.LogWarning(separator);
                    startupLogger.LogWarning("");
                }
            }
            catch (OperationCanceledException)
            {
                startupLogger.LogDebug("Notice check timed out");
            }
            catch (Exception ex)
            {
                startupLogger.LogDebug(ex, "Notice check failed: {Message}", ex.Message);
            }

            // Display version check result
            try
            {
                var result = await versionTask;
                if (result.UpdateAvailable)
                {
                    startupLogger.LogWarning("");
                    startupLogger.LogWarning("A newer version is available with bug fixes and improvements.");
                    startupLogger.LogWarning("  Current: {Current}", result.CurrentVersion);
                    startupLogger.LogWarning("  Latest:  {Latest}", result.LatestVersion);
                    startupLogger.LogWarning("");
                    startupLogger.LogWarning("What's new: https://github.com/microsoft/Agent365-devTools/releases");
                    startupLogger.LogWarning("To update, run: {Command}", result.UpdateCommand);
                    startupLogger.LogWarning("");
                }
                else if (result.NewerPreviewVersion is not null)
                {
                    startupLogger.LogInformation("");
                    startupLogger.LogInformation("A preview release is also available: {Preview}", result.NewerPreviewVersion);
                    startupLogger.LogInformation("To try it: {Command}", Services.Internal.VersionCheckHelper.GetUpdateCommand(result.NewerPreviewVersion));
                    startupLogger.LogInformation("");
                }
            }
            catch (OperationCanceledException)
            {
                startupLogger.LogDebug("Version check timed out");
            }
            catch (Exception ex)
            {
                startupLogger.LogDebug(ex, "Version check failed: {Message}", ex.Message);
            }

            // Create root command
            var rootCommand = new RootCommand($"Agent 365 Developer Tools CLI v{version} – Build, deploy, and manage AI agents for Microsoft 365.");

            // Get loggers and services
            var setupLogger = serviceProvider.GetRequiredService<ILogger<SetupCommand>>();
            var queryEntraLogger = serviceProvider.GetRequiredService<ILogger<QueryEntraCommand>>();
            var cleanupLogger = serviceProvider.GetRequiredService<ILogger<CleanupCommand>>();
            var publishLogger = serviceProvider.GetRequiredService<ILogger<PublishCommand>>();
            var developLogger = serviceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Program>>();
            var configService = serviceProvider.GetRequiredService<IConfigService>();
            var executor = serviceProvider.GetRequiredService<CommandExecutor>();
            var authService = serviceProvider.GetRequiredService<AuthenticationService>();
            var azureAuthValidator = serviceProvider.GetRequiredService<AzureAuthValidator>();
            var toolingService = serviceProvider.GetRequiredService<IAgent365ToolingService>();

            // Get services needed by commands
            services.AddSingleton<IMicrosoftGraphTokenProvider, MicrosoftGraphTokenProvider>();
            var backendConfigurator = serviceProvider.GetRequiredService<ITeamsGraphBackendConfigurator>();
            var graphApiService = serviceProvider.GetRequiredService<GraphApiService>();
            var armApiService = serviceProvider.GetRequiredService<ArmApiService>();
            var agentBlueprintService = serviceProvider.GetRequiredService<AgentBlueprintService>();
            var mcpServerPermissionService = serviceProvider.GetRequiredService<McpServerPermissionService>();
            var blueprintLookupService = serviceProvider.GetRequiredService<BlueprintLookupService>();
            var federatedCredentialService = serviceProvider.GetRequiredService<FederatedCredentialService>();
            var platformDetector = serviceProvider.GetRequiredService<PlatformDetector>();
            var processService = serviceProvider.GetRequiredService<IProcessService>();
            var clientAppValidator = serviceProvider.GetRequiredService<IClientAppValidator>();
            var bootstrapResolver = serviceProvider.GetRequiredService<IBootstrapConfigResolver>();

            var evaluationPipelineService = serviceProvider.GetRequiredService<IEvaluationPipelineService>();

            // Add commands
            rootCommand.AddCommand(DevelopCommand.CreateCommand(developLogger, configService, executor, authService, graphApiService, agentBlueprintService, processService));
            rootCommand.AddCommand(DevelopMcpCommand.CreateCommand(developLogger, toolingService, evaluationPipelineService, graphApiService, mcpServerPermissionService));
            var confirmationProvider = serviceProvider.GetRequiredService<IConfirmationProvider>();
            rootCommand.AddCommand(SetupCommand.CreateCommand(setupLogger, configService, executor,
                backendConfigurator, azureAuthValidator, platformDetector, graphApiService, agentBlueprintService, blueprintLookupService, federatedCredentialService, clientAppValidator, confirmationProvider, armApiService, resolver: bootstrapResolver));
            var manifestTemplateService = serviceProvider.GetRequiredService<ManifestTemplateService>();
            rootCommand.AddCommand(QueryEntraCommand.CreateCommand(queryEntraLogger, configService, executor, graphApiService, agentBlueprintService, resolver: bootstrapResolver));
            rootCommand.AddCommand(CleanupCommand.CreateCommand(cleanupLogger, configService, backendConfigurator, executor, agentBlueprintService, confirmationProvider, federatedCredentialService, azureAuthValidator, graphApiService, resolver: bootstrapResolver));
            rootCommand.AddCommand(PublishCommand.CreateCommand(publishLogger, configService, manifestTemplateService, resolver: bootstrapResolver));
            var logsLogger = serviceProvider.GetRequiredService<ILogger<LogsCommand>>();
            var logRedactionService = serviceProvider.GetRequiredService<ILogRedactionService>();
            rootCommand.AddCommand(LogsCommand.CreateCommand(logsLogger, logRedactionService));

            // Build pipeline manually so we can skip UseTypoCorrections() ("Did you mean?" noise)
            // and UseParseErrorReporting() (full help dump on any parse error), replacing both
            // with a single clean error line — matching az CLI behaviour.
            var builder = new CommandLineBuilder(rootCommand)
                .UseVersionOption()
                .UseHelp()
                .UseEnvironmentVariableDirective()
                .UseParseDirective()
                .UseSuggestDirective()
                .RegisterWithDotnetSuggest()
                .CancelOnProcessTermination()
                .UseExceptionHandler((exception, context) =>
                {
                    if (exception is CleanExitException cleanExit)
                    {
                        context.ExitCode = cleanExit.ExitCode;
                    }
                    else if (exception is OperationCanceledException)
                    {
                        context.ExitCode = 1;
                    }
                    else if (exception is Agent365Exception myEx)
                    {
                        ExceptionHandler.HandleAgent365Exception(myEx, logFilePath: logFilePath);
                        context.ExitCode = myEx.ExitCode;
                    }
                    else
                    {
                        // Unexpected error - this is a BUG
                        startupLogger.LogCritical(exception, "Application terminated unexpectedly");
                        Console.Error.WriteLine("Unexpected error occurred. This may be a bug in the CLI.");
                        Console.Error.WriteLine("Please report this issue at: https://github.com/microsoft/Agent365-devTools/issues");
                        Console.Error.WriteLine();
                        if (!string.IsNullOrEmpty(logFilePath))
                        {
                            Console.Error.WriteLine($"For more details, see the log file at: {logFilePath}");
                            Console.Error.WriteLine();
                        }
                        context.ExitCode = 1;
                    }
                })
                .AddMiddleware(async (context, next) =>
                {
                    if (context.ParseResult.Errors.Count > 0)
                    {
                        context.ExitCode = 1;
                        var error = context.ParseResult.Errors
                            .FirstOrDefault(e => e.Message.Contains("Unrecognized", StringComparison.Ordinal))
                            ?? context.ParseResult.Errors[0];
                        Console.Error.WriteLine(error.Message);
                        Console.Error.WriteLine();
                        Console.Error.WriteLine("Run 'a365 --help' to see available commands.");
                        return;
                    }
                    await next(context);
                }, MiddlewareOrder.ErrorReporting);

            // Skip for help/version/show-secret/local-only commands (e.g. logs) - these never make Graph calls.
            if (!ShouldSkipStartupClientAppResolution(args, commandName))
            {
                try
                {
                    using (graphApiService.BeginSteadyStateLookupScope())
                    {
                        await configService.TryResolveClientAppIdAsync(graphApiService);
                    }
                }
                catch (RateLimitExceededException ex)
                {
                    // Startup client-app pre-resolution is best-effort; do not abort local/non-lookup commands.
                    startupLogger.LogWarning("{Message}", ex.IssueDescription);
                }
                catch (Exception ex)
                {
                    startupLogger.LogDebug(ex, "Client app ID pre-resolution skipped: {Message}", ex.Message);
                }
            }

            var parser = builder.Build();
            return await parser.InvokeAsync(args);
        }
        catch (Exception ex)
        {
            // Catch anything that escapes before or after the System.CommandLine pipeline
            // (e.g. DI setup failures, exceptions in InvokeAsync itself).
            // Log the full details to the file; show only a clean one-liner to the user.
            startupLogger.LogCritical(ex, "Unhandled exception in CLI startup");
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine($"ERROR: {ex.Message}");
            Console.ResetColor();
            Console.Error.WriteLine();
            if (!string.IsNullOrEmpty(logFilePath))
                Console.Error.WriteLine($"For details, see the log file at: {logFilePath}");
            Console.Error.WriteLine("If this error persists, please report it at: https://github.com/microsoft/Agent365-devTools/issues");
            return 1;
        }
        finally
        {
            Console.ResetColor();
            loggerFactory.Dispose();
        }
    }

    internal static void ConfigureServices(IServiceCollection services, LogLevel minimumLevel = LogLevel.Information, string? logFilePath = null)
    {
        // Add logging with clean console formatter and optional file logging
        services.AddLogging(builder =>
        {
            builder.ClearProviders();

            // Global minimum is Debug so the file logger always captures debug messages.
            // The console provider is gated separately at minimumLevel (Information by default,
            // Debug when -v is passed), so debug output never clutters the console unexpectedly.
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddFilter<Microsoft.Extensions.Logging.Console.ConsoleLoggerProvider>(null, minimumLevel);

            // Console logging with clean formatter
            builder.AddConsoleFormatter<CleanConsoleFormatter, Microsoft.Extensions.Logging.Console.SimpleConsoleFormatterOptions>();
            builder.AddConsole(options =>
            {
                options.FormatterName = "clean";
            });

            // File logging if path provided
            if (!string.IsNullOrEmpty(logFilePath))
            {
                builder.Services.AddSingleton<ILoggerProvider>(provider =>
                    new FileLoggerProvider(logFilePath));
            }
        });

        // Add core services
        services.AddSingleton<IConfigService, ConfigService>();
        services.AddSingleton<ILogRedactionService, LogRedactionService>();
        services.AddSingleton<CommandExecutor>();
        services.AddSingleton<IAuthThrottleAndMonitorService>(sp =>
            AuthThrottleAndMonitorService.CreatePersistent(
                sp.GetRequiredService<ILogger<AuthThrottleAndMonitorService>>()));
        services.AddSingleton<AuthenticationService>();
        services.AddSingleton<IAuthenticationService>(sp => sp.GetRequiredService<AuthenticationService>());
        services.AddSingleton<IClientAppValidator, ClientAppValidator>();
        services.AddSingleton<IVersionCheckService, VersionCheckService>();
        services.AddSingleton<INoticeService, NoticeService>();

        // Add Microsoft Agent 365 Tooling Service with environment detection
        services.AddSingleton<IAgent365ToolingService>(provider =>
        {
            var configService = provider.GetRequiredService<IConfigService>();
            var authService = provider.GetRequiredService<AuthenticationService>();
            var logger = provider.GetRequiredService<ILogger<Agent365ToolingService>>();

            // Default to "prod". Override with A365_ENVIRONMENT env var or a365.config.json.
            string environment = Environment.GetEnvironmentVariable("A365_ENVIRONMENT") ?? "prod";
            string? authorityHost = null;

            var configFilePath = ConfigService.GetConfigFilePath();
            if (configFilePath != null)
            {
                try
                {
                    var json = File.ReadAllText(configFilePath);
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("environment", out var envProp))
                    {
                        var envValue = envProp.GetString();
                        if (!string.IsNullOrWhiteSpace(envValue))
                        {
                            environment = envValue;
                        }
                    }
                    if (doc.RootElement.TryGetProperty("authorityHost", out var authorityProp))
                        authorityHost = authorityProp.GetString();

                    logger.LogDebug("Resolved environment from config: {Environment}", environment);
                }
                catch (Exception ex)
                {
                    logger.LogDebug("Failed to read environment from config: {Error}", ex.Message);
                }
            }

            return new Agent365ToolingService(configService, authService, logger, environment, authorityHost);
        });

        // Add Azure validators (individual validators for composition)
        services.AddSingleton<AzureAuthValidator>();
        services.AddSingleton<IAzureEnvironmentValidator, AzureEnvironmentValidator>();


        // Add multi-platform deployment services
        services.AddSingleton<PlatformDetector>();

        // Add other services
        services.AddSingleton<ITeamsGraphBackendConfigurator, TeamsGraphBackendConfigurator>();

        // Register process executor adapter and Microsoft Graph token provider before GraphApiService
        services.AddSingleton<IMicrosoftGraphTokenProvider, MicrosoftGraphTokenProvider>();

        services.AddSingleton(sp => new GraphApiService(
            sp.GetRequiredService<ILogger<GraphApiService>>(),
            sp.GetRequiredService<CommandExecutor>(),
            sp.GetRequiredService<IAuthenticationService>(),
            handler: null,
            tokenProvider: sp.GetRequiredService<IMicrosoftGraphTokenProvider>(),
            loginHintResolver: null,
            graphBaseUrl: null,
            retryHelper: null,
            agentRegistryRetryDelay: null,
            authThrottle: sp.GetRequiredService<IAuthThrottleAndMonitorService>()));
        services.AddSingleton<ArmApiService>();
        services.AddSingleton<AgentBlueprintService>();
        services.AddSingleton<McpServerPermissionService>();
        services.AddSingleton<BlueprintLookupService>();
        services.AddSingleton<FederatedCredentialService>();
        services.AddSingleton<DelegatedConsentService>(); // For AgentApplication.Create permission
        services.AddSingleton<ManifestTemplateService>(); // For publish command template extraction

        // Register ProcessService for cross-platform process launching
        services.AddSingleton<IProcessService, ProcessService>();

        // Register Azure CLI service
        services.AddSingleton<IAzureCliService, AzureCliService>();

        // Register confirmation provider for user prompts
        services.AddSingleton<IConfirmationProvider, ConsoleConfirmationProvider>();

        // Register evaluate pipeline services
        services.AddSingleton<ISchemaDiscoveryService, SchemaDiscoveryService>();
        services.AddSingleton<IChecklistGenerator, ChecklistGenerator>();
        // Coding-agent launchers — registration order defines --eval-engine auto
        // priority (GitHub Copilot first, then Claude Code). Add a new engine by
        // adding its ICodingAgentLauncher implementation file plus one line here.
        services.AddSingleton<ICodingAgentLauncher, GitHubCopilotLauncher>();
        services.AddSingleton<ICodingAgentLauncher, ClaudeCodeLauncher>();
        services.AddSingleton<IChecklistEvaluator, ChecklistEvaluator>();
        services.AddSingleton<IEvaluationAnalyzer, EvaluationAnalyzer>();
        services.AddSingleton<IReportGenerator, ReportGenerator>();
        services.AddSingleton<IEvaluationPipelineService, EvaluationPipelineService>();

        // Register bootstrap config resolver — centralizes the three-mode config resolution
        // used by all subcommands that can run without a365.config.json.
        services.AddSingleton<IBootstrapConfigResolver, BootstrapConfigResolver>();
    }

    internal static bool ShouldSkipStartupClientAppResolution(string[] args, string commandName)
    {
        if (args.Length == 0 || args.Any(a => a is "--help" or "-h" or "--version"))
            return true;

        if (args.Any(a => a.Equals("--show-secret", StringComparison.Ordinal)
            || a.StartsWith("--show-secret=", StringComparison.Ordinal)))
        {
            return true;
        }

        // Local-only diagnostic commands never need Graph startup pre-resolution.
        return string.Equals(commandName, "logs", StringComparison.OrdinalIgnoreCase);
    }

    public static string GetDisplayVersion()
    {
        var asm = Assembly.GetExecutingAssembly();
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        // Fallback: AssemblyVersion if InformationalVersion is missing
        return infoVer ?? asm.GetName().Version?.ToString() ?? "unknown";
    }

    /// <summary>
    /// Detects which command is being executed from command-line arguments.
    /// Used for command-specific log file naming.
    /// </summary>
    private static string DetectCommandName(string[] args)
    {
        if (args.Length == 0)
            return "default";

        // First non-option argument is typically the command
        // Skip arguments starting with - or --
        var command = args.FirstOrDefault(arg => !arg.StartsWith("-"));

        if (string.IsNullOrWhiteSpace(command))
            return "default";

        // Normalize command name for file system
        return command.ToLowerInvariant()
            .Replace(" ", "-")
            .Replace("_", "-");
    }
}
