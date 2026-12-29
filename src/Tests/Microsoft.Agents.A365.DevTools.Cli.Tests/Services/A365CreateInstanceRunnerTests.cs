// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Services;

public sealed class A365CreateInstanceRunnerTests : IDisposable
{
    private readonly string _testDirectory;

    public A365CreateInstanceRunnerTests()
    {
        _testDirectory = Path.Combine(Path.GetTempPath(), $"a365-create-instance-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDirectory);
    }

    [Fact]
    public async Task RunAsync_WhenExistingGrantReadFails_LogsErrorReturnsFalseAndDoesNotWriteGrants()
    {
        var configPath = Path.Combine(_testDirectory, "a365.config.json");
        var generatedConfigPath = Path.Combine(_testDirectory, "a365.generated.config.json");
        await File.WriteAllTextAsync(
            configPath,
            """
            {
              "tenantId": "11111111-1111-1111-1111-111111111111",
              "environment": "prod"
            }
            """);
        await File.WriteAllTextAsync(
            generatedConfigPath,
            """
            {
              "agentBlueprintId": "22222222-2222-2222-2222-222222222222",
              "agentBlueprintClientSecret": "test-secret",
              "AgenticAppId": "33333333-3333-3333-3333-333333333333",
              "AgenticUserId": "44444444-4444-4444-4444-444444444444"
            }
            """);

        var logger = Substitute.For<ILogger<A365CreateInstanceRunner>>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graph = Substitute.ForPartsOf<GraphApiService>(
            NullLogger<GraphApiService>.Instance,
            executor,
            (Func<Task<string?>>?)(() => Task.FromResult<string?>(null)));
        graph.LookupServicePrincipalByAppIdAsync(
                "11111111-1111-1111-1111-111111111111",
                "33333333-3333-3333-3333-333333333333",
                Arg.Any<CancellationToken>(),
                Arg.Any<IEnumerable<string>?>())
            .Returns("agent-sp-object-id");
        graph.GetOauth2PermissionGrantsAsync(
                "11111111-1111-1111-1111-111111111111",
                "agent-sp-object-id",
                Arg.Any<CancellationToken>())
            .Returns<Task<List<(string resourceId, string scope, string consentType)>>>(_ =>
                throw new InvalidOperationException("Microsoft Graph could not read OAuth2 permission grants: HTTP 403 Forbidden."));

        var runner = new A365CreateInstanceRunner(logger, executor, graph);

        var succeeded = await runner.RunAsync(
            configPath,
            generatedConfigPath,
            step: "identity");

        succeeded.Should().BeFalse(
            because: "grant creation cannot safely continue when the idempotency pre-read is unreadable");
        logger.Received().Log(
            LogLevel.Error,
            Arg.Any<EventId>(),
            Arg.Is<object>(state => state.ToString()!.Contains("no grant changes were attempted", StringComparison.Ordinal)),
            Arg.Any<Exception>(),
            Arg.Any<Func<object, Exception?, string>>());
        await graph.DidNotReceive().EnsureServicePrincipalForAppIdAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<bool>());
        await graph.DidNotReceive().CreateOrUpdateOauth2PermissionGrantAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<IEnumerable<string>>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>());
    }

    [Fact]
    public async Task RunAsync_IdentityStep_DoesNotGrantObservabilityApiScopes()
    {
        var configPath = Path.Combine(_testDirectory, "a365.config.json");
        var generatedConfigPath = Path.Combine(_testDirectory, "a365.generated.config.json");
        await File.WriteAllTextAsync(
            configPath,
            """
            {
              "tenantId": "11111111-1111-1111-1111-111111111111",
              "environment": "prod"
            }
            """);
        await File.WriteAllTextAsync(
            generatedConfigPath,
            """
            {
              "agentBlueprintId": "22222222-2222-2222-2222-222222222222",
              "agentBlueprintClientSecret": "test-secret",
              "AgenticAppId": "33333333-3333-3333-3333-333333333333",
              "AgenticUserId": "44444444-4444-4444-4444-444444444444"
            }
            """);

        var logger = Substitute.For<ILogger<A365CreateInstanceRunner>>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graph = Substitute.For<GraphApiService>(NullLogger<GraphApiService>.Instance, executor);
        graph.LookupServicePrincipalByAppIdAsync(
                Arg.Any<string>(),
                "33333333-3333-3333-3333-333333333333",
                Arg.Any<CancellationToken>(),
                Arg.Any<IEnumerable<string>?>())
            .Returns("agent-sp-object-id");
        graph.GetOauth2PermissionGrantsAsync(Arg.Any<string>(), "agent-sp-object-id", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<(string resourceId, string scope, string consentType)>()));
        graph.EnsureServicePrincipalForAppIdAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>())
            .Returns("resource-sp-object-id");
        graph.CreateOrUpdateOauth2PermissionGrantAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(true);

        var runner = new A365CreateInstanceRunner(logger, executor, graph);

        var succeeded = await runner.RunAsync(configPath, generatedConfigPath, step: "identity");

        succeeded.Should().BeTrue(
            because: "an existing agent identity with readable grants completes the identity step");
        await graph.Received().EnsureServicePrincipalForAppIdAsync(
            Arg.Any<string>(),
            PowerPlatformConstants.PowerPlatformApiResourceAppId,
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<bool>());
        await graph.DidNotReceive().EnsureServicePrincipalForAppIdAsync(
            Arg.Any<string>(),
            Arg.Is<string>(appId => ConfigConstants.IsObservabilityApiAppId(appId)),
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<bool>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_IdentityStep_GrantsSavedObservabilityConsentOnlyWhenCustomPermissionsOptIn(bool optIn)
    {
        var configPath = Path.Combine(_testDirectory, "a365.config.json");
        var generatedConfigPath = Path.Combine(_testDirectory, "a365.generated.config.json");
        // PascalCase nested keys on purpose: setup reads config case-insensitively, so create-instance must too.
        var customPermissions = optIn
            ? $$"""
              ,
              "customBlueprintPermissions": [
                { "ResourceAppId": "{{ConfigConstants.ObservabilityApiAppId}}", "ResourceName": "Observability", "Scopes": [ "{{ConfigConstants.ObservabilityApiOtelWriteScope}}" ] }
              ]
              """
            : string.Empty;
        await File.WriteAllTextAsync(
            configPath,
            $$"""
            {
              "tenantId": "11111111-1111-1111-1111-111111111111",
              "environment": "prod"{{customPermissions}}
            }
            """);
        // Configs set up by earlier CLI versions keep an Observability entry in resourceConsents.
        await File.WriteAllTextAsync(
            generatedConfigPath,
            $$"""
            {
              "agentBlueprintId": "22222222-2222-2222-2222-222222222222",
              "agentBlueprintClientSecret": "test-secret",
              "AgenticAppId": "33333333-3333-3333-3333-333333333333",
              "AgenticUserId": "44444444-4444-4444-4444-444444444444",
              "resourceConsents": [
                { "resourceAppId": "{{ConfigConstants.ObservabilityApiAppId}}", "resourceName": "Observability", "scopes": [ "{{ConfigConstants.ObservabilityApiOtelWriteScope}}" ] }
              ]
            }
            """);

        var logger = Substitute.For<ILogger<A365CreateInstanceRunner>>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graph = Substitute.For<GraphApiService>(NullLogger<GraphApiService>.Instance, executor);
        graph.LookupServicePrincipalByAppIdAsync(
                Arg.Any<string>(),
                "33333333-3333-3333-3333-333333333333",
                Arg.Any<CancellationToken>(),
                Arg.Any<IEnumerable<string>?>())
            .Returns("agent-sp-object-id");
        graph.GetOauth2PermissionGrantsAsync(Arg.Any<string>(), "agent-sp-object-id", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<(string resourceId, string scope, string consentType)>()));
        graph.EnsureServicePrincipalForAppIdAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>())
            .Returns("resource-sp-object-id");
        graph.CreateOrUpdateOauth2PermissionGrantAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(true);

        var runner = new A365CreateInstanceRunner(logger, executor, graph);

        var succeeded = await runner.RunAsync(configPath, generatedConfigPath, step: "identity");

        succeeded.Should().BeTrue(
            because: "a saved Observability consent must not block the identity step");
        await graph.Received(optIn ? 1 : 0).EnsureServicePrincipalForAppIdAsync(
            Arg.Any<string>(),
            ConfigConstants.ObservabilityApiAppId,
            Arg.Any<CancellationToken>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<bool>());
    }

    [Theory]
    [InlineData("\"graphBaseUrl\": \"https://graph.example/us\"", "Graph base URL")]
    [InlineData("\"authorityHost\": \"http://login.example.com\"", "Authority host")]
    public async Task RunAsync_WhenConfiguredCloudEndpointIsInvalid_LogsErrorAndReturnsFalse(
        string invalidEndpointProperty,
        string expectedSettingName)
    {
        var configPath = Path.Combine(_testDirectory, "a365.config.json");
        var generatedConfigPath = Path.Combine(_testDirectory, "a365.generated.config.json");
        await File.WriteAllTextAsync(
            configPath,
            $$"""
            {
              "tenantId": "11111111-1111-1111-1111-111111111111",
              "environment": "prod",
              {{invalidEndpointProperty}}
            }
            """);
        await File.WriteAllTextAsync(
            generatedConfigPath,
            """
            {
              "agentBlueprintId": "22222222-2222-2222-2222-222222222222",
              "agentBlueprintClientSecret": "test-secret"
            }
            """);

        var logger = Substitute.For<ILogger<A365CreateInstanceRunner>>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graph = Substitute.For<GraphApiService>(NullLogger<GraphApiService>.Instance, executor);
        var runner = new A365CreateInstanceRunner(logger, executor, graph);

        var succeeded = await runner.RunAsync(
            configPath,
            generatedConfigPath,
            step: "licenses");

        succeeded.Should().BeFalse(
            because: "invalid sovereign-cloud endpoint configuration is a user-fixable input error, not an unhandled exception path");
        logger.Received().Log(
            LogLevel.Error,
            Arg.Any<EventId>(),
            Arg.Is<object>(state => state.ToString()!.Contains(expectedSettingName, StringComparison.Ordinal)),
            Arg.Is<ArgumentException>(ex => ex.Message.Contains(expectedSettingName, StringComparison.Ordinal)),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Theory]
    [InlineData("all")]
    [InlineData("identity")]
    [InlineData("licenses")]
    public async Task RunAsync_WhenGovernmentEnvironmentIsAmbiguous_LogsGuidanceWithoutChangingState(string step)
    {
        var configPath = Path.Combine(_testDirectory, "a365.config.json");
        var generatedConfigPath = Path.Combine(_testDirectory, "a365.generated.config.json");
        await File.WriteAllTextAsync(configPath, """
            {
              "tenantId": "11111111-1111-1111-1111-111111111111",
              "environment": "AzureUSGovernment"
            }
            """);
        const string generatedConfig = """
            {
              "agentBlueprintId": "22222222-2222-2222-2222-222222222222",
              "agentBlueprintClientSecret": "test-secret"
            }
            """;
        await File.WriteAllTextAsync(generatedConfigPath, generatedConfig);
        var logger = Substitute.For<ILogger<A365CreateInstanceRunner>>();
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graph = Substitute.For<GraphApiService>(NullLogger<GraphApiService>.Instance, executor);
        var runner = new A365CreateInstanceRunner(logger, executor, graph);

        var succeeded = await runner.RunAsync(configPath, generatedConfigPath, step: step);

        succeeded.Should().BeFalse(
            because: "an ambiguous government environment must return a configuration failure rather than throw");
        (await File.ReadAllTextAsync(generatedConfigPath)).Should().Be(generatedConfig,
            because: "cloud validation must finish before generated state is saved");
        graph.ReceivedCalls().Should().BeEmpty(
            because: "an ambiguous cloud must not configure Graph or start resource operations");
        logger.Received().Log(
            LogLevel.Error,
            Arg.Any<EventId>(),
            Arg.Is<object>(state => state.ToString()!.Contains("Set the environment to gcc, gcc-high, or dod.")),
            Arg.Any<ArgumentException>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task RunAsync_MasksAgentBlueprintClientSecretInLogsWhilePreservingStoredValue()
    {
        const string fixtureCredentialValue = "synthetic-fixture-credential-98765!";
        var configPath = Path.Combine(_testDirectory, "a365.config.json");
        var generatedConfigPath = Path.Combine(_testDirectory, "a365.generated.config.json");
        await File.WriteAllTextAsync(
            configPath,
            """
            {
              "tenantId": "11111111-1111-1111-1111-111111111111",
              "environment": "prod"
            }
            """);
        await File.WriteAllTextAsync(
            generatedConfigPath,
            $$"""
            {
              "agentBlueprintId": "22222222-2222-2222-2222-222222222222",
              "agentBlueprintClientSecret": "{{fixtureCredentialValue}}",
              "AgenticAppId": "33333333-3333-3333-3333-333333333333",
              "AgenticUserId": "44444444-4444-4444-4444-444444444444"
            }
            """);

        var loggedMessages = new List<string>();
        var logger = Substitute.For<ILogger<A365CreateInstanceRunner>>();
        logger.When(l => l.Log(
                Arg.Any<LogLevel>(),
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()))
            .Do(ci => loggedMessages.Add(ci.ArgAt<object>(2)?.ToString() ?? string.Empty));

        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graph = Substitute.For<GraphApiService>(NullLogger<GraphApiService>.Instance, executor);
        graph.LookupServicePrincipalByAppIdAsync(
                Arg.Any<string>(),
                "33333333-3333-3333-3333-333333333333",
                Arg.Any<CancellationToken>(),
                Arg.Any<IEnumerable<string>?>())
            .Returns("agent-sp-object-id");
        graph.GetOauth2PermissionGrantsAsync(Arg.Any<string>(), "agent-sp-object-id", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<(string resourceId, string scope, string consentType)>()));
        graph.EnsureServicePrincipalForAppIdAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>())
            .Returns("resource-sp-object-id");
        graph.CreateOrUpdateOauth2PermissionGrantAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>(), Arg.Any<IEnumerable<string>?>())
            .Returns(true);

        var runner = new A365CreateInstanceRunner(logger, executor, graph);

        var succeeded = await runner.RunAsync(configPath, generatedConfigPath, step: "identity");

        succeeded.Should().BeTrue(because: "masking secrets in logs must not affect instance runner execution");
        loggedMessages.Should().Contain(m => m.Contains("Added/Updated field agentBlueprintClientSecret = <REDACTED>", StringComparison.Ordinal),
            because: "SetInstanceField must mask secret field values at source before emitting logs");
        loggedMessages.Should().NotContain(m => m.Contains(fixtureCredentialValue, StringComparison.Ordinal),
            because: "plaintext blueprint client secrets must never be logged to console or file sinks");
        (await File.ReadAllTextAsync(generatedConfigPath)).Should().Contain(fixtureCredentialValue,
            because: "masking the log line must preserve the persisted secret in generated configuration");
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }
}
