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
        const string fixtureValueA = "SyntheticFixtureValueA!42";
        const string fixtureValueB = "SyntheticFixtureValueB#99";
        const string fixtureValueC = "synthetic-fixture-value-c-xyz";
        const string fixtureValueD = "synthetic-fixture-value-d-123";

        using (var provider = new FileLoggerProvider(_logPath))
        {
            var logger = provider.CreateLogger("SecretPropsTest");
            logger.LogInformation("Blueprint field: {AgentBlueprintClientSecret}", fixtureValueA);
            logger.LogInformation("OAuth field: {ClientSecret}, credential: {Password}", fixtureValueA, fixtureValueB);
            logger.LogInformation("Entry: {Token}, access: {AccessToken}, ref: {ApiKey}", fixtureValueC, fixtureValueC, fixtureValueD);
        }

        var content = File.ReadAllText(_logPath);
        content.Should().NotContain(fixtureValueA,
            because: "secret structured log properties must never be written to disk");
        content.Should().NotContain(fixtureValueB,
            because: "password structured log properties must never be written to disk");
        content.Should().NotContain(fixtureValueC,
            because: "token structured log properties must be redacted even when not in JWT format");
        content.Should().NotContain(fixtureValueD,
            because: "API key structured log properties must never be written to disk");
        content.Should().Contain("Blueprint field: <REDACTED>",
            because: "secret structured properties must use full <REDACTED> masking rather than reversible hashes");
        content.Should().Contain("OAuth field: <REDACTED>, credential: <REDACTED>",
            because: "ClientSecret and Password placeholders must both redact to <REDACTED>");
        content.Should().Contain("Entry: <REDACTED>, access: <REDACTED>, ref: <REDACTED>",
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
        const string attachedApostropheName = "O'Brien";
        const string bundledApostropheName = "O'Connor";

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
            logger.LogInformation(
                "Running \"{CommandLine}\"...",
                CommandStringHelper.FormatForConsole("a365", ["cleanup", $"-n{attachedApostropheName}"]));
            logger.LogInformation(
                "Running \"{CommandLine}\"...",
                CommandStringHelper.FormatForConsole("a365", ["cleanup", $"-vn{bundledApostropheName}"]));
        }

        var runtimeContent = File.ReadAllText(_logPath);
        var exported = new LogRedactionService().Redact(runtimeContent, _logPath);

        foreach (var rawName in new[]
        {
            equalsName, colonName, apostropheName, attachedName, bundledName,
            attachedApostropheName, bundledApostropheName
        })
        {
            var expectedPseudonym = LogRedactionService.RedactAgentName(rawName);
            runtimeContent.Should().NotContain(rawName,
                because: "inline and apostrophe-bearing options from FormatForConsole must be matched and pseudonymized by FileLoggerProvider");
            runtimeContent.Should().Contain(expectedPseudonym,
                because: "each inline/attached agent name must produce its deterministic agent:<8-hex> pseudonym in the local file log");
            exported.RedactedContent.Should().NotContain(rawName,
                because: "logs export must not leak inline/attached quoted agent names");
            exported.RedactedContent.Should().Contain(expectedPseudonym,
                because: "already-pseudonymized runtime log lines must remain idempotent through logs export");
        }

        runtimeContent.Should().NotContain("'Brien",
            because: "apostrophe-containing attached -nO'Brien must not truncate at the apostrophe and leak 'Brien");
        runtimeContent.Should().NotContain("'Connor",
            because: "apostrophe-containing bundled -vnO'Connor must not truncate at the apostrophe and leak 'Connor");

        // Also verify raw unredacted console output (pre-upgrade log) is scrubbed by logs export.
        var rawExportLog =
            $"Running \"{CommandStringHelper.FormatForConsole("a365", ["setup", "all", $"--agent-name={equalsName}"])}\"...\n" +
            $"Running \"{CommandStringHelper.FormatForConsole("a365", ["setup", "all", $"--agent-name:{colonName}"])}\"...\n" +
            $"Running \"{CommandStringHelper.FormatForConsole("a365", ["cleanup", $"-vn{bundledName}"])}\"...\n" +
            $"Running \"{CommandStringHelper.FormatForConsole("a365", ["cleanup", $"-n{attachedApostropheName}"])}\"...\n" +
            $"Running \"{CommandStringHelper.FormatForConsole("a365", ["cleanup", $"-vn{bundledApostropheName}"])}\"...\n";
        var rawExported = new LogRedactionService().Redact(rawExportLog, _logPath);
        rawExported.RedactedContent.Should().NotContain("Demo Agent",
            because: "logs export must scrub inline --agent-name='Demo Agent' values from raw logs");
        rawExported.RedactedContent.Should().NotContain("Colon Agent",
            because: "logs export must scrub inline --agent-name:'Colon Agent' values from raw logs");
        rawExported.RedactedContent.Should().NotContain("Bundled Agent",
            because: "logs export must scrub inline -vn'Bundled Agent' values from raw logs");
        rawExported.RedactedContent.Should().NotContain("Brien",
            because: "logs export must scrub apostrophe-containing attached -n\"O'Brien\" values from raw logs");
        rawExported.RedactedContent.Should().NotContain("Connor",
            because: "logs export must scrub apostrophe-containing bundled -vn\"O'Connor\" values from raw logs");
    }

    [Fact]
    public void PublishDryRunManifest_ThroughFileLoggerAndLogsExport_SanitizesManifestNameFieldsWithoutManglingDescriptions()
    {
        const string blueprintId = "48e7c63c-15f8-42ff-9df9-7adb43889e34";
        const string shortAgentName = "PrivatePayrollBot";
        const string fullAgentName = "PrivatePayrollBot Full Display";
        var manifestJson = $$"""
            {
              "id": "{{blueprintId}}",
              "name": {
                "short": "{{shortAgentName}}",
                "full": "{{fullAgentName}}"
              },
              "description": {
                "short": "A brief description of what your agent does.",
                "full": "Detailed capabilities overview."
              },
              "developer": {
                "name": "Microsoft Corporation"
              }
            }
            """;

        using (var provider = new FileLoggerProvider(_logPath))
        {
            var logger = provider.CreateLogger("PublishDryRunTest");
            logger.LogInformation("DRY RUN: manifest.json (not saved):\n{Json}", manifestJson);
        }

        var runtimeContent = File.ReadAllText(_logPath);
        var exportedFromRuntime = new LogRedactionService().Redact(runtimeContent, _logPath);
        var exportedFromRaw = new LogRedactionService().Redact(
            $"[2026-10-01 10:00:00.000] [INF] DRY RUN: manifest.json (not saved):\n{manifestJson}\n",
            _logPath);

        runtimeContent.Should().NotContain(shortAgentName,
            because: "publish --dry-run manifest.json dumps must pseudonymize name.short in local file logs");
        runtimeContent.Should().NotContain(fullAgentName,
            because: "publish --dry-run manifest.json dumps must pseudonymize name.full in local file logs");
        runtimeContent.Should().NotContain(blueprintId,
            because: "publish --dry-run manifest.json dumps must pseudonymize tenant blueprint GUIDs");
        runtimeContent.Should().Contain($"\"short\": \"{LogRedactionService.RedactAgentName(shortAgentName)}\"",
            because: "manifest name.short must be replaced with its deterministic agent pseudonym");
        runtimeContent.Should().Contain($"\"full\": \"{LogRedactionService.RedactAgentName(fullAgentName)}\"",
            because: "manifest name.full must be replaced with its deterministic agent pseudonym");
        runtimeContent.Should().Contain("\"short\": \"A brief description of what your agent does.\"",
            because: "manifest description.short must not be mangled by manifest name redaction");
        runtimeContent.Should().Contain("\"full\": \"Detailed capabilities overview.\"",
            because: "manifest description.full must not be mangled by manifest name redaction");
        runtimeContent.Should().Contain("\"name\": \"Microsoft Corporation\"",
            because: "developer.name string fields must not be confused with the manifest name object");

        exportedFromRuntime.RedactedContent.Should().NotContain(shortAgentName,
            because: "exporting a runtime publish --dry-run log must keep manifest name.short redacted");
        exportedFromRuntime.RedactedContent.Should().Contain(LogRedactionService.RedactAgentName(shortAgentName),
            because: "runtime pseudonyms in manifest.json dumps must pass through logs export idempotently");

        exportedFromRaw.RedactedContent.Should().NotContain(shortAgentName,
            because: "logs export must scrub historical raw publish --dry-run manifest name.short values");
        exportedFromRaw.RedactedContent.Should().NotContain(fullAgentName,
            because: "logs export must scrub historical raw publish --dry-run manifest name.full values");
        exportedFromRaw.RedactedContent.Should().Contain("\"short\": \"A brief description of what your agent does.\"",
            because: "logs export must preserve manifest description.short outside the name object");
    }

    [Fact]
    public void FormatForConsole_OptionsWithDoubleQuotes_ThroughFileLoggerAndLogsExport_PseudonymizeCompletely()
    {
        const string doubleQuoteName = "Private\"PayrollBot";
        const string bothQuotesName = "O'Brien\"PayrollBot";

        var formattedCommands = new[]
        {
            CommandStringHelper.FormatForConsole("a365", ["setup", "all", "--agent-name", doubleQuoteName]),
            CommandStringHelper.FormatForConsole("a365", ["setup", "all", $"--agent-name={doubleQuoteName}"]),
            CommandStringHelper.FormatForConsole("a365", ["setup", "all", $"--agent-name:{doubleQuoteName}"]),
            CommandStringHelper.FormatForConsole("a365", ["cleanup", $"-n{doubleQuoteName}"]),
            CommandStringHelper.FormatForConsole("a365", ["cleanup", $"-vn{doubleQuoteName}"]),
            CommandStringHelper.FormatForConsole("a365", ["setup", "all", $"--agent-name={bothQuotesName}"]),
            CommandStringHelper.FormatForConsole("a365", ["cleanup", $"-vn{bothQuotesName}"])
        };

        using (var provider = new FileLoggerProvider(_logPath))
        {
            var logger = provider.CreateLogger("DoubleQuoteBannerTest");
            foreach (var cmd in formattedCommands)
                logger.LogInformation("Running \"{CommandLine}\"...", cmd);
        }

        var runtimeContent = File.ReadAllText(_logPath);
        var exportedFromRuntime = new LogRedactionService().Redact(runtimeContent, _logPath);
        var rawLog = string.Join("\n", formattedCommands.Select(c => $"[INF] Running \"{c}\"..."));
        var exportedFromRaw = new LogRedactionService().Redact(rawLog, _logPath);

        foreach (var content in new[] { runtimeContent, exportedFromRuntime.RedactedContent, exportedFromRaw.RedactedContent })
        {
            content.Should().NotContain("Private",
                because: "separated, inline, and attached options containing double quotes must never leak any part of the agent name");
            content.Should().NotContain("PayrollBot",
                because: "double quotes inside option values must not prematurely terminate redaction and leak the suffix");
            content.Should().NotContain("O'Brien",
                because: "option values containing both apostrophes and escaped double quotes must be redacted completely");
        }

        runtimeContent.Should().Contain(LogRedactionService.RedactAgentName(doubleQuoteName),
            because: "double-quote agent names must hash to one deterministic pseudonym");
        runtimeContent.Should().Contain(LogRedactionService.RedactAgentName(bothQuotesName),
            because: "escaped double-quote agent names must unescape before hashing so they match the canonical pseudonym");
    }

    [Fact]
    public void PublishDryRunManifest_WithBracesInAgentName_SanitizesCompactAndMultilineInRuntimeAndExport()
    {
        const string shortBraceName = "Payroll {West}";
        const string fullBraceName = "Payroll {West} Assistant";
        var multilineManifest = $$"""
            {
              "name": {
                "short": "{{shortBraceName}}",
                "full": "{{fullBraceName}}"
              },
              "description": {
                "short": "Keep {West} description prose",
                "full": "Detailed {West} capabilities"
              }
            }
            """;
        var compactManifest =
            $$$"""{"name":{"short":"{{{shortBraceName}}}","full":"{{{fullBraceName}}}"},"description":{"short":"Keep {West} description prose","full":"Detailed {West} capabilities"}}""";

        using (var provider = new FileLoggerProvider(_logPath))
        {
            var logger = provider.CreateLogger("ManifestBracesTest");
            logger.LogInformation("DRY RUN: manifest.json (not saved):\n{Json}", multilineManifest);
            logger.LogDebug("Compact manifest: {Json}", compactManifest);
        }

        var runtimeContent = File.ReadAllText(_logPath);
        var exportedFromRuntime = new LogRedactionService().Redact(runtimeContent, _logPath);
        var rawLog =
            $"[2026-10-01 10:00:00.000] [INF] DRY RUN: manifest.json (not saved):\n{multilineManifest}\n" +
            $"[2026-10-01 10:00:01.000] [DBG] Compact manifest: {compactManifest}\n";
        var exportedFromRaw = new LogRedactionService().Redact(rawLog, _logPath);

        foreach (var content in new[] { runtimeContent, exportedFromRuntime.RedactedContent, exportedFromRaw.RedactedContent })
        {
            content.Should().NotContain("Payroll",
                because: "literal '{' and '}' inside manifest name.short/name.full must not end the JSON object scan early");
            content.Should().NotContain("Assistant",
                because: "manifest name.full following a braced name.short must still be redacted in both compact and multiline layouts");
            content.Should().Contain("Keep {West} description prose",
                because: "description.short containing braces outside the name object must remain intact");
            content.Should().Contain("Detailed {West} capabilities",
                because: "description.full outside the name object must remain intact");
        }

        runtimeContent.Should().Contain($"\"short\": \"{LogRedactionService.RedactAgentName(shortBraceName)}\"",
            because: "multiline manifest name.short with braces must produce its deterministic pseudonym");
        runtimeContent.Should().Contain($"\"full\": \"{LogRedactionService.RedactAgentName(fullBraceName)}\"",
            because: "multiline manifest name.full with braces must produce its deterministic pseudonym");
    }

    [Fact]
    public void EmbeddedNewlineInQuotedOptionValue_ThroughFileLoggerAndLogsExport_LeavesZeroRawFragments()
    {
        const string multilineName = "Private\nPayroll";

        using (var provider = new FileLoggerProvider(_logPath))
        {
            var logger = provider.CreateLogger("NewlineOptionTest");
            logger.LogInformation(
                "Running \"{CommandLine}\"...",
                CommandStringHelper.FormatForConsole("a365", ["setup", "all", "--agent-name", multilineName]));
            logger.LogInformation(
                "Running \"{CommandLine}\"...",
                CommandStringHelper.FormatForConsole("a365", ["cleanup", $"-vn{multilineName}"]));
            // Also simulate a raw pre-formatted multiline quoted option value entering the file logger directly.
            logger.LogInformation("Running \"a365 setup all --agent-name 'Private\nPayroll'\"...");
        }

        var runtimeContent = File.ReadAllText(_logPath);
        var exportedFromRuntime = new LogRedactionService().Redact(runtimeContent, _logPath);
        var rawHistoricalLog =
            "[2026-10-01 10:00:00.000] [INF] Running \"a365 setup all --agent-name 'Private\nPayroll'\"...\n" +
            "[2026-10-01 10:00:01.000] [INF] Running \"a365 cleanup -vn\"O'Brien\nPayroll\"\"...\n";
        var exportedFromRaw = new LogRedactionService().Redact(rawHistoricalLog, _logPath);

        foreach (var content in new[] { runtimeContent, exportedFromRuntime.RedactedContent, exportedFromRaw.RedactedContent })
        {
            content.Should().NotContain("Private",
                because: "the first line of an option value containing an embedded newline must never leak");
            content.Should().NotContain("Payroll",
                because: "the continuation line after an embedded newline inside a quoted option value must never leak");
        }

        exportedFromRaw.RedactedContent.Should().NotContain("O'Brien",
            because: "double-quoted multiline attached options must also be redacted before line splitting");
    }
}
