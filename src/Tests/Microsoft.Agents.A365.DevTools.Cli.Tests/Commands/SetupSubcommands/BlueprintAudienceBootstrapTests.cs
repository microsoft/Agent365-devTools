// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Commands.SetupSubcommands;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json.Nodes;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Commands.SetupSubcommands;

/// <summary>
/// Blueprint audience resolution for --agent-name runs and the blueprint creation payload.
/// </summary>
public class BlueprintAudienceBootstrapTests : IDisposable
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private readonly string _dir;
    private readonly string _configPath;

    public BlueprintAudienceBootstrapTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"a365-audience-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _configPath = Path.Combine(_dir, "a365.config.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private void WriteConfig(string? audience, string tenant = Tenant)
    {
        var root = new JsonObject { ["tenantId"] = tenant, ["agentBlueprintDisplayName"] = "Agent Blueprint" };
        if (audience is not null)
            root["agentBlueprintSignInAudience"] = audience;
        File.WriteAllText(_configPath, root.ToJsonString());
    }

    [Fact]
    public void TryResolveBootstrapBlueprintAudience_NoFlag_UsesSavedAudience()
    {
        WriteConfig("AzureADMyOrg");

        var ok = SetupHelpers.TryResolveBootstrapBlueprintAudience(null, _configPath, Tenant, NullLogger.Instance, out var audience);

        ok.Should().BeTrue();
        audience.Should().Be(ConfigConstants.BlueprintSignInAudienceSingleTenant,
            because: "--agent-name reruns must not drop a saved single-tenant audience and create a multi-tenant blueprint");
    }

    [Fact]
    public void TryResolveBootstrapBlueprintAudience_FlagSet_OverridesSavedAudience()
    {
        WriteConfig("AzureADMyOrg");

        SetupHelpers.TryResolveBootstrapBlueprintAudience(
            ConfigConstants.BlueprintSignInAudienceMultiTenant, _configPath, Tenant, NullLogger.Instance, out var audience);

        audience.Should().Be(ConfigConstants.BlueprintSignInAudienceMultiTenant, because: "--blueprint-audience takes precedence over the config file");
    }

    [Fact]
    public void TryResolveBootstrapBlueprintAudience_ConfigFromOtherTenant_IsIgnored()
    {
        WriteConfig("AzureADMyOrg", tenant: "22222222-2222-2222-2222-222222222222");

        SetupHelpers.TryResolveBootstrapBlueprintAudience(null, _configPath, Tenant, NullLogger.Instance, out var audience);

        audience.Should().BeNull(because: "settings saved for a different tenant must not leak into a new tenant's setup");
    }

    [Fact]
    public void TryResolveBootstrapBlueprintAudience_NoConfigFile_ReturnsNull()
    {
        var ok = SetupHelpers.TryResolveBootstrapBlueprintAudience(null, _configPath, Tenant, NullLogger.Instance, out var audience);

        ok.Should().BeTrue();
        audience.Should().BeNull(because: "the multi-tenant default applies when nothing is configured");
    }

    [Fact]
    public void TryResolveBootstrapBlueprintAudience_InvalidSavedAudience_Fails()
    {
        WriteConfig("AzureADandPersonalMicrosoftAccount");

        var ok = SetupHelpers.TryResolveBootstrapBlueprintAudience(null, _configPath, Tenant, NullLogger.Instance, out _);

        ok.Should().BeFalse(because: "an unsupported saved audience must stop setup instead of silently using the default");
    }

    [Fact]
    public async Task PersistBlueprintAudienceOverrideAsync_FlagSet_UpdatesFileAndKeepsOtherKeys()
    {
        WriteConfig(null);

        await SetupHelpers.PersistBlueprintAudienceOverrideAsync("AzureADMyOrg", _configPath, Tenant, NullLogger.Instance);

        var root = JsonNode.Parse(await File.ReadAllTextAsync(_configPath))!;
        root["agentBlueprintSignInAudience"]!.GetValue<string>().Should().Be("AzureADMyOrg",
            because: "the explicit audience must be saved so later --agent-name runs reuse it");
        root["agentBlueprintDisplayName"]!.GetValue<string>().Should().Be("Agent Blueprint");
    }

    [Fact]
    public async Task PersistBlueprintAudienceOverrideAsync_ConfigFromOtherTenant_LeavesFileUnchanged()
    {
        WriteConfig(null, tenant: "22222222-2222-2222-2222-222222222222");
        var before = await File.ReadAllTextAsync(_configPath);

        await SetupHelpers.PersistBlueprintAudienceOverrideAsync("AzureADMyOrg", _configPath, Tenant, NullLogger.Instance);

        (await File.ReadAllTextAsync(_configPath)).Should().Be(before, because: "another tenant's config must not be modified");
    }

    [Theory]
    [InlineData(null, null, "AzureADMultipleOrgs")]
    [InlineData(null, "AzureADMyOrg", "AzureADMyOrg")]
    [InlineData("AzureADMultipleOrgs", "AzureADMyOrg", "AzureADMultipleOrgs")]
    [InlineData("AzureADMyOrg", "AzureADMultipleOrgs", "AzureADMyOrg")]
    public void BuildBlueprintManifest_SetsResolvedSignInAudience(string? flag, string? configured, string expected)
    {
        var config = new Agent365Config { AgentBlueprintSignInAudience = configured };
        var options = flag is null ? null : new BlueprintCreationOptions(SignInAudience: flag);

        var manifest = BlueprintSubcommand.BuildBlueprintManifest("Agent Blueprint", options, config, null, "https://graph.microsoft.com");

        manifest["signInAudience"]!.GetValue<string>().Should().Be(expected,
            because: "the creation payload uses the flag, then config, then the multi-tenant default");
        manifest["@odata.type"]!.GetValue<string>().Should().Be("Microsoft.Graph.AgentIdentityBlueprint",
            because: "Graph only creates an agent blueprint when the @odata.type is set");
        manifest["displayName"]!.GetValue<string>().Should().Be("Agent Blueprint");
    }

    [Fact]
    public void BuildBlueprintManifest_WithSponsor_BindsSponsorAndOwner()
    {
        var manifest = BlueprintSubcommand.BuildBlueprintManifest(
            "Agent Blueprint", null, new Agent365Config(), "user-1", "https://graph.microsoft.com");

        manifest["owners@odata.bind"]![0]!.GetValue<string>().Should().Be("https://graph.microsoft.com/v1.0/users/user-1",
            because: "owners must be set at creation time for agent blueprints");
        manifest["sponsors@odata.bind"]![0]!.GetValue<string>().Should().Be("https://graph.microsoft.com/v1.0/users/user-1");
    }
}
