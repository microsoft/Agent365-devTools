// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.CommandLine;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Commands;
using Microsoft.Agents.A365.DevTools.Cli.Commands.SetupSubcommands;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Services.Helpers;

public class FileLoggerProviderTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _logPath;

    public FileLoggerProviderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"a365-filelogger-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _logPath = Path.Combine(_tempDir, "a365.cleanup.log");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void FileLogger_SanitizesStructuredCleanupIdentifiers_WhilePreservingCorrelationIdAndDeterminism()
    {
        const string tenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520";
        const string upn = "alice.admin@contoso.onmicrosoft.com";
        const string agentDisplayName = "ContosoPayrollBot Blueprint";
        const string blueprintId = "48e7c63c-15f8-42ff-9df9-7adb43889e34";
        const string spId = "06f722e1-3d94-471e-8758-d965ef268d5d";
        const string agentUserId = "2cd3a148-4462-4f3c-8a8e-0c6f051c6a27";
        const string correlationId = "3b3c813b-b994-46e8-a276-1d6d2233bafd";

        using (var provider = new FileLoggerProvider(_logPath))
        {
            var logger = provider.CreateLogger("CleanupTest");
            logger.LogInformation("Starting cleanup (CorrelationId: {CorrelationId})", correlationId);
            logger.LogInformation("Authentication context: API calls will use user {User} in tenant {TenantId}", upn, tenantId);
            logger.LogInformation("  Name: {DisplayName}", agentDisplayName);
            logger.LogInformation("Will delete Entra ID application: {BlueprintId}", blueprintId);
            logger.LogInformation("Deleting agent identity SP {SpId} for instance {DisplayName}...", spId, agentDisplayName);
            logger.LogWarning("  Orphaned agentic user: {ResourceId}", agentUserId);
            logger.LogInformation("Backing up configuration to: {BackupPath}", @"C:\Users\aliceadmin\AppData\Local\a365.backup.json");
        }

        var content = File.ReadAllText(_logPath);

        content.Should().Contain(correlationId,
            because: "CorrelationId is a non-sensitive diagnostic trace identifier required for forensic correlation");
        content.Should().NotContain(tenantId,
            because: "local runtime logs must not record raw tenant IDs to local runtime logs");
        content.Should().NotContain(upn,
            because: "local runtime logs must not record raw user UPNs or login hints to local runtime logs");
        content.Should().NotContain(agentDisplayName,
            because: "local cleanup runtime logs must not record raw agent names to local cleanup runtime logs");
        content.Should().NotContain(blueprintId,
            because: "local cleanup runtime logs must not record raw blueprint object IDs to local cleanup runtime logs");
        content.Should().NotContain(spId,
            because: "local cleanup runtime logs must not record raw service principal object IDs to local cleanup runtime logs");
        content.Should().NotContain(agentUserId,
            because: "local cleanup runtime logs must not record raw deleted or orphaned user object IDs to local cleanup runtime logs");
        content.Should().NotContain("aliceadmin",
            because: "OS path usernames must be pseudonymized in persisted local runtime logs");

        content.Should().Contain(LogRedactionService.RedactTenantId(tenantId),
            because: "tenant IDs must be replaced with deterministic tid:<8-hex> pseudonyms for forensic correlation");
        content.Should().Contain(LogRedactionService.RedactUserIdentifier(upn),
            because: "user UPNs must be replaced with deterministic upn:<8-hex> pseudonyms for security monitoring");
        content.Should().Contain(LogRedactionService.RedactAgentName(agentDisplayName),
            because: "agent display names must be replaced with deterministic agent:<8-hex> pseudonyms");
        content.Should().Contain(LogRedactionService.RedactObjectId(blueprintId),
            because: "blueprint IDs must be replaced with deterministic obj:<8-hex> pseudonyms");
        content.Should().Contain(LogRedactionService.RedactObjectId(spId),
            because: "service principal IDs must be replaced with deterministic obj:<8-hex> pseudonyms");
        content.Should().Contain(LogRedactionService.RedactObjectId(agentUserId),
            because: "deleted/orphaned user IDs must be replaced with deterministic obj:<8-hex> pseudonyms");
    }

    [Fact]
    public void FileLogger_SanitizesExceptionMessagesAndStackTraces_AndPreservesWellKnownPublicAppIds()
    {
        const string tenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520";
        const string upn = "bob@contoso.com";
        const string jwt = "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJib2IifQ.sig123";
        const string requestId = "68d4be1a-a52a-4303-a013-95879cbab3a4";

        var exception = new InvalidOperationException(
            $"Auth failed for {upn} in tenant {tenantId} using token {jwt} (request-id: {requestId})");

        using (var provider = new FileLoggerProvider(_logPath))
        {
            var logger = provider.CreateLogger("AuthTest");
            logger.LogError(
                exception,
                "First-party app {AppId} lookup failed in tenant {TenantId}",
                AuthenticationConstants.WellKnownClientAppId,
                tenantId);
        }

        var content = File.ReadAllText(_logPath);

        content.Should().NotContain(tenantId,
            because: "raw tenant IDs must be redacted from both formatted messages and exception text (Rule 5)");
        content.Should().NotContain(upn,
            because: "raw emails/UPNs inside exception messages must be redacted before writing to disk");
        content.Should().NotContain("eyJhbGciOiJSUzI1NiJ9",
            because: "raw JWT tokens inside exception messages must never be persisted to disk");
        content.Should().Contain("<JWT-TOKEN>",
            because: "JWT tokens in exceptions must be replaced with the standard placeholder");
        content.Should().Contain(AuthenticationConstants.WellKnownClientAppId,
            because: "well-known public Microsoft app IDs are non-sensitive and remain readable for security monitoring");
        content.Should().Contain(requestId,
            because: "Microsoft Graph request-id values must be preserved for server-side log correlation");
    }

    [Fact]
    public void FileLogger_HandlesFormattedPlaceholdersEscapedBracesAndRawJsonWithoutThrowing()
    {
        const string tenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520";
        const string upn = "operator@contoso.com";

        using (var provider = new FileLoggerProvider(_logPath))
        {
            var logger = provider.CreateLogger("FormatTest");
            logger.LogInformation("Literal {{braces}} for {ResourceName,-15} in {TenantId}", "Microsoft Graph", tenantId);
            var rawJson = $$"""{ "tenantId": "{{tenantId}}", "userPrincipalName": "{{upn}}", "displayName": "SecretBot" }""";
            logger.Log(LogLevel.Trace, new EventId(0), rawJson, null, static (s, _) => s);
        }

        var content = File.ReadAllText(_logPath);

        content.Should().Contain("Literal {braces} for Microsoft Graph",
            because: "escaped braces and alignment specifiers must render cleanly without losing log structure");
        content.Should().NotContain(tenantId,
            because: "tenant IDs in both structured messages and raw JSON trace output must be pseudonymized");
        content.Should().NotContain(upn,
            because: "UPNs in raw JSON trace output must be pseudonymized");
        content.Should().NotContain("SecretBot",
            because: "agent display names in raw JSON trace output must be pseudonymized");
    }

    [Fact]
    public async Task CleanupBlueprint_WithRealFileLogger_WritesZeroRawIdentifiersToLocalLog()
    {
        const string tenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520";
        const string blueprintId = "48e7c63c-15f8-42ff-9df9-7adb43889e34";
        const string identitySpId = "06f722e1-3d94-471e-8758-d965ef268d5d";
        const string agentUserId = "2cd3a148-4462-4f3c-8a8e-0c6f051c6a27";
        const string registrationId = "77777777-8888-9999-aaaa-bbbbbbbbbbbb";
        const string instanceId = "11111111-2222-3333-4444-555555555555";
        const string agentDisplayName = "SecretFinanceAssistant Blueprint";
        const string linkedInstanceName = "SecretFinanceAssistant Instance 1";

        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddProvider(new FileLoggerProvider(_logPath));
        });

        var cleanupLogger = loggerFactory.CreateLogger<CleanupCommand>();
        var configService = Substitute.For<IConfigService>();
        var backendConfigurator = Substitute.For<ITeamsGraphBackendConfigurator>();
        var executor = Substitute.For<CommandExecutor>(loggerFactory.CreateLogger<CommandExecutor>());
        var confirmationProvider = Substitute.For<IConfirmationProvider>();
        confirmationProvider.ConfirmAsync(Arg.Any<string>()).Returns(true);
        var authValidator = Substitute.For<AzureAuthValidator>(NullLogger<AzureAuthValidator>.Instance, executor);

        var graphApiService = Substitute.ForPartsOf<GraphApiService>(
            loggerFactory.CreateLogger<GraphApiService>(),
            executor,
            (Func<Task<string?>>)(() => Task.FromResult<string?>(null)));
        graphApiService.DeleteAgentRegistrationAsync(tenantId, registrationId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));
        graphApiService.DeleteAgentInstanceAsync(tenantId, instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));

        var blueprintService = Substitute.ForPartsOf<AgentBlueprintService>(
            loggerFactory.CreateLogger<AgentBlueprintService>(),
            graphApiService);
        blueprintService.GetAgentInstancesForBlueprintAsync(tenantId, blueprintId, Arg.Any<CancellationToken>(), Arg.Any<bool>())
            .Returns(Task.FromResult<IReadOnlyList<AgentInstanceInfo>>(
            [
                new AgentInstanceInfo
                {
                    IdentitySpId = identitySpId,
                    DisplayName = linkedInstanceName,
                    AgentUserId = agentUserId
                }
            ]));
        blueprintService.DeleteAgentUserAsync(tenantId, agentUserId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));
        blueprintService.DeleteAgentIdentityAsync(tenantId, identitySpId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));
        blueprintService.DeleteAgentBlueprintAsync(tenantId, blueprintId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));

        var ficService = Substitute.For<FederatedCredentialService>(
            loggerFactory.CreateLogger<FederatedCredentialService>(),
            graphApiService);

        var config = new Agent365Config
        {
            TenantId = tenantId,
            ClientAppId = AuthenticationConstants.WellKnownClientAppId,
            AgentBlueprintDisplayName = agentDisplayName,
            AgentIdentityDisplayName = "SecretFinanceAssistant Identity"
        };
        config.AgentBlueprintId = blueprintId;
        config.AgenticAppId = identitySpId;
        config.AgentRegistrationId = registrationId;
        config.AgentInstanceId = instanceId;
        configService.LoadAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(config);

        var command = CleanupCommand.CreateCommand(
            cleanupLogger,
            configService,
            backendConfigurator,
            executor,
            blueprintService,
            confirmationProvider,
            ficService,
            authValidator,
            graphApiService);

        var exitCode = await command.InvokeAsync(["blueprint", "--yes"]);
        exitCode.Should().Be(0, because: "mocked blueprint cleanup should succeed cleanly");

        var logContent = await File.ReadAllTextAsync(_logPath);
        logContent.Should().NotContain(tenantId,
            because: "local cleanup runtime logs must not record raw tenant IDs in local cleanup runtime logs");
        logContent.Should().NotContain(blueprintId,
            because: "local cleanup runtime logs must not record raw blueprint IDs in local cleanup runtime logs");
        logContent.Should().NotContain(identitySpId,
            because: "local cleanup runtime logs must not record raw agent identity SP IDs in local cleanup runtime logs");
        logContent.Should().NotContain(agentUserId,
            because: "local cleanup runtime logs must not record raw agent user IDs in local cleanup runtime logs");
        logContent.Should().NotContain(registrationId,
            because: "local cleanup runtime logs must not record raw registration IDs in local cleanup runtime logs");
        logContent.Should().NotContain(instanceId,
            because: "local cleanup runtime logs must not record raw instance IDs in local cleanup runtime logs");
        logContent.Should().NotContain("SecretFinanceAssistant",
            because: "local cleanup runtime logs must not record raw agent names in local cleanup runtime logs");
        logContent.Should().Contain("CorrelationId:",
            because: "cleanup forensic logs must preserve CorrelationId for incident investigation");
        logContent.Should().Contain(LogRedactionService.RedactTenantId(tenantId),
            because: "cleanup forensic logs must record a deterministic tenant pseudonym");
        logContent.Should().Contain(LogRedactionService.RedactObjectId(blueprintId),
            because: "cleanup forensic logs must record deterministic object ID pseudonyms for deleted targets");
    }

    [Fact]
    public void FileLogger_RedactsDisplayNamesAcrossCommands_WithoutRedactingRequirementCheckNames()
    {
        const string agentName = "TopSecretSalesAgent";
        const string storedObjId = "48e7c63c-15f8-42ff-9df9-7adb43889e34";

        using (var provider = new FileLoggerProvider(_logPath))
        {
            var logger = provider.CreateLogger("CrossCommandTest");
            logger.LogInformation("BlueprintDisplayName: {BlueprintDisplayName}", $"{agentName} Blueprint");
            logger.LogInformation("IdentityDisplayName:  {DisplayName}", $"{agentName} Identity");
            logger.LogInformation("Updated manifest name to: {DisplayName}", agentName);
            logger.LogWarning(
                "Multiple blueprints were found with display name '{DisplayName}', but none matched the stored object ID '{StoredObjectId}'.",
                $"{agentName} Blueprint",
                storedObjId);
            logger.LogInformation("  name.short           - 30 chars max, currently: \"{DisplayName}\"", agentName);
            logger.LogInformation("Pass: {Name}{Details}", "Azure CLI Authentication", " (signed in)");
        }

        var content = File.ReadAllText(_logPath);
        content.Should().NotContain(agentName,
            because: "agent display names across setup, publish, manifest, and lookup flows must be pseudonymized in local logs");
        content.Should().NotContain(storedObjId,
            because: "stored blueprint object IDs in duplicate-blueprint warnings must be pseudonymized");
        content.Should().Contain("Pass: Azure CLI Authentication",
            because: "generic requirement-check {Name} labels must remain readable and must not be blindly hashed");
    }

    [Fact]
    public void FileLogger_WhenStructuredFormattingFails_FailsClosedWithoutWritingRawSensitiveData()
    {
        const string secretAgentName = "UltraConfidentialBot";

        using (var provider = new FileLoggerProvider(_logPath))
        {
            var logger = provider.CreateLogger("FailClosedTest");
            // Invalid format specifier ":invalid_format" on an int alongside a sensitive DisplayName
            // triggers a FormatException inside template rendering; the logger must fail closed.
            var state = new List<KeyValuePair<string, object?>>
            {
                new("DisplayName", secretAgentName),
                new("Count", 42),
                new("{OriginalFormat}", "Agent {DisplayName} has count {Count:D999999999999999999999}")
            };
            logger.Log(
                LogLevel.Information,
                new EventId(0),
                state,
                null,
                static (s, _) => $"Agent {s[0].Value} has count {s[1].Value}");
        }

        var content = File.ReadAllText(_logPath);
        content.Should().NotContain(secretAgentName,
            because: "FileLoggerProvider must fail closed on formatting errors and never fall back to writing raw sensitive values");
        content.Should().Contain("<log-formatting-redacted>",
            because: "a formatting error on a message with sensitive structured properties must write the safe redacted marker");
    }

    [Fact]
    public void DisplaySetupSummary_ThroughRealFileLogger_WritesZeroRawAgentNamesTenantIdsOrObjectIds()
    {
        const string tenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520";
        const string blueprintId = "48e7c63c-15f8-42ff-9df9-7adb43889e34";
        const string identityId = "06f722e1-3d94-471e-8758-d965ef268d5d";
        const string registrationId = "77777777-8888-9999-aaaa-bbbbbbbbbbbb";
        const string agentBaseName = "ConfidentialBoardBot";

        var results = new SetupResults
        {
            IsNonDwBlueprintFlow = true,
            TenantId = tenantId,
            BlueprintId = blueprintId,
            BlueprintCreated = true,
            AgentIdentityCreated = true,
            AgentIdentityId = identityId,
            AgentIdentityDisplayName = $"{agentBaseName} Identity",
            AgentInstanceRegistered = true,
            AgentInstanceId = registrationId,
            AgentRegistrationDisplayName = $"{agentBaseName} Agent",
        };
        results.Errors.Add(
            $"Multiple blueprints were found with display name '{agentBaseName} Blueprint', but none matched the stored object ID '{blueprintId}'.");

        var regOnlyResults = new SetupResults
        {
            IsNonDwBlueprintFlow = true,
            PermissionGrantsSkipped = true,
            TenantId = tenantId,
            BlueprintId = blueprintId,
            AgentIdentityId = identityId,
            AgentInstanceRegistered = true,
            AgentInstanceId = registrationId,
            AgentRegistrationDisplayName = $"{agentBaseName} RegOnly",
        };

        using (var provider = new FileLoggerProvider(_logPath))
        {
            var logger = provider.CreateLogger("SetupSummaryTest");
            SetupHelpers.DisplaySetupSummary(results, logger);
            SetupHelpers.DisplaySetupSummary(regOnlyResults, logger);
            logger.LogInformation(
                "Running \"{CommandLine}\"...",
                CommandStringHelper.FormatForConsole(
                    "a365",
                    ["setup", "all", "--agent-name", $"{agentBaseName} Name", "--tenant-id", tenantId]));
        }

        var content = File.ReadAllText(_logPath);
        content.Should().NotContain(agentBaseName,
            because: "DisplaySetupSummary, duplicate-blueprint Errors, and console banners must not write raw agent names to a365.*.log");
        content.Should().NotContain(tenantId,
            because: "DisplaySetupSummary and setup banners must not write raw tenant IDs to a365.*.log");
        content.Should().NotContain(blueprintId,
            because: "DisplaySetupSummary must pseudonymize blueprint IDs in a365.*.log");
        content.Should().NotContain(identityId,
            because: "DisplaySetupSummary must pseudonymize agent identity IDs in a365.*.log");
        content.Should().NotContain(registrationId,
            because: "DisplaySetupSummary must pseudonymize registration IDs in a365.*.log");
        content.Should().Contain(LogRedactionService.RedactAgentName($"{agentBaseName} Name"),
            because: "FileLoggerProvider must produce a single deterministic pseudonym for multiword --agent-name banners without double-hashing");
    }

    [Fact]
    public void FileLogger_RedactsSecretPasswordAndTokenStructuredPropertiesCompletely()
    {
        const string clientSecret = "MyPlaintextClientSecret!42";
        const string password = "MyPlaintextPassword#99";
        const string opaqueToken = "opaque-access-token-value-xyz";
        const string apiKey = "sk-live-secret-api-key-123";

        using (var provider = new FileLoggerProvider(_logPath))
        {
            var logger = provider.CreateLogger("SecretPropsTest");
            logger.LogInformation("Blueprint secret: {AgentBlueprintClientSecret}", clientSecret);
            logger.LogInformation("OAuth secret: {ClientSecret}, password: {Password}", clientSecret, password);
            logger.LogInformation("Token: {Token}, access: {AccessToken}, key: {ApiKey}", opaqueToken, opaqueToken, apiKey);
        }

        var content = File.ReadAllText(_logPath);
        content.Should().NotContain(clientSecret,
            because: "secret structured log properties must never be written to disk");
        content.Should().NotContain(password,
            because: "password structured log properties must never be written to disk");
        content.Should().NotContain(opaqueToken,
            because: "token structured log properties must be redacted even when not in JWT format");
        content.Should().NotContain(apiKey,
            because: "API key structured log properties must never be written to disk");
        content.Should().Contain("Blueprint secret: <REDACTED>",
            because: "secret structured properties must use full <REDACTED> masking rather than reversible hashes");
        content.Should().Contain("Token: <REDACTED>, access: <REDACTED>, key: <REDACTED>",
            because: "all secret, password, token, and API key property names must redact to <REDACTED>");
    }

    [Fact]
    public void FormatForConsole_ThroughFileLoggerAndLogsExport_PseudonymizesInlineAndAttachedQuotedAgentNames()
    {
        const string equalsName = "Demo Agent";
        const string colonName = "Colon Agent";
        const string apostropheName = "O'Brien Agent";
        const string attachedName = "Attached Agent";
        const string bundledName = "Bundled Agent";

        using (var provider = new FileLoggerProvider(_logPath))
        {
            var logger = provider.CreateLogger("InlineBannerTest");
            logger.LogInformation(
                "Running \"{CommandLine}\"...",
                CommandStringHelper.FormatForConsole("a365", ["setup", "all", $"--agent-name={equalsName}"]));
            logger.LogInformation(
                "Running \"{CommandLine}\"...",
                CommandStringHelper.FormatForConsole("a365", ["setup", "all", $"--agent-name:{colonName}"]));
            logger.LogInformation(
                "Running \"{CommandLine}\"...",
                CommandStringHelper.FormatForConsole("a365", ["setup", "all", $"--agent-name={apostropheName}"]));
            logger.LogInformation(
                "Running \"{CommandLine}\"...",
                CommandStringHelper.FormatForConsole("a365", ["cleanup", $"-n{attachedName}"]));
            logger.LogInformation(
                "Running \"{CommandLine}\"...",
                CommandStringHelper.FormatForConsole("a365", ["cleanup", $"-vn{bundledName}"]));
        }

        var runtimeContent = File.ReadAllText(_logPath);
        var exported = new LogRedactionService().Redact(runtimeContent, _logPath);

        foreach (var rawName in new[] { equalsName, colonName, apostropheName, attachedName, bundledName })
        {
            var expectedPseudonym = LogRedactionService.RedactAgentName(rawName);
            runtimeContent.Should().NotContain(rawName,
                because: "inline quoted options from FormatForConsole must be matched and pseudonymized by FileLoggerProvider");
            runtimeContent.Should().Contain(expectedPseudonym,
                because: "each inline/attached agent name must produce its deterministic agent:<8-hex> pseudonym in the local file log");
            exported.RedactedContent.Should().NotContain(rawName,
                because: "logs export must not leak inline/attached quoted agent names");
            exported.RedactedContent.Should().Contain(expectedPseudonym,
                because: "already-pseudonymized runtime log lines must remain idempotent through logs export");
        }

        // Also verify raw unredacted console output (pre-upgrade log) is scrubbed by logs export.
        var rawExportLog =
            $"Running \"{CommandStringHelper.FormatForConsole("a365", ["setup", "all", $"--agent-name={equalsName}"])}\"...\n" +
            $"Running \"{CommandStringHelper.FormatForConsole("a365", ["setup", "all", $"--agent-name:{colonName}"])}\"...\n" +
            $"Running \"{CommandStringHelper.FormatForConsole("a365", ["cleanup", $"-vn{bundledName}"])}\"...\n";
        var rawExported = new LogRedactionService().Redact(rawExportLog, _logPath);
        rawExported.RedactedContent.Should().NotContain("Demo Agent",
            because: "logs export must scrub inline --agent-name='Demo Agent' values from raw logs");
        rawExported.RedactedContent.Should().NotContain("Colon Agent",
            because: "logs export must scrub inline --agent-name:'Colon Agent' values from raw logs");
        rawExported.RedactedContent.Should().NotContain("Bundled Agent",
            because: "logs export must scrub inline -vn'Bundled Agent' values from raw logs");
    }
}
