// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Constants;

[Collection("ConfigTests")]
public class ConfigConstantsTests
{
    [Theory]
    [InlineData("gcc-high", "GCC_HIGH")]
    [InlineData("Gcc High", "GCC_HIGH")]
    [InlineData("gcch", "GCCH")]
    [InlineData("", "PROD")]
    public void NormalizeEnvironmentKey_ProducesEnvironmentVariableSuffix(
        string environment,
        string expected)
    {
        ConfigConstants.NormalizeEnvironmentKey(environment).Should().Be(expected);
    }

    [Fact]
    public void EnvironmentScopedOverrides_UseNormalizedCloudName()
    {
        const string appId = "11111111-2222-3333-4444-555555555555";
        const string discoverEndpoint = "https://tools.example/discover";

        WithEnvironmentVariable("A365_MCP_APP_ID_GCC_HIGH", appId, () =>
            ConfigConstants.GetAgent365ToolsResourceAppId("gcc-high").Should().Be(appId));
        WithEnvironmentVariable("A365_DISCOVER_ENDPOINT_GCC_HIGH", discoverEndpoint, () =>
            ConfigConstants.GetDiscoverEndpointUrl("gcc-high").Should().Be(discoverEndpoint));
    }

    [Fact]
    public void GraphBaseUrl_UsesScopedOverrideThenConfigThenDefault()
    {
        const string key = "A365_GRAPH_BASE_URL_GCC_HIGH";

        WithEnvironmentVariable(key, "https://dod-graph.microsoft.us/", () =>
            ConfigConstants.GetGraphBaseUrl("gcc-high", "https://graph.microsoft.us")
                .Should().Be("https://dod-graph.microsoft.us",
                    because: "environment-scoped Graph overrides take precedence over config while staying within the Microsoft Graph host allowlist"));

        WithEnvironmentVariable(key, null, () =>
            ConfigConstants.GetGraphBaseUrl("gcc-high", "https://graph.microsoft.us/")
                .Should().Be("https://graph.microsoft.us",
                    because: "trailing slashes on allowed Microsoft Graph hosts must normalize to a canonical origin"));
    }

    [Fact]
    public void AuthorityHost_UsesScopedOverrideThenConfigThenDefault()
    {
        const string key = "A365_AUTHORITY_HOST_GCC_HIGH";

        WithEnvironmentVariable(key, "https://login.microsoftonline.us/", () =>
            ConfigConstants.GetAuthorityHost("gcc-high", "https://login.chinacloudapi.cn")
                .Should().Be("https://login.microsoftonline.us",
                    because: "environment-scoped authority overrides take precedence over config while staying within the Microsoft Entra ID host allowlist"));

        WithEnvironmentVariable(key, null, () =>
            ConfigConstants.GetAuthorityHost("gcc-high", "https://login.chinacloudapi.cn/")
                .Should().Be("https://login.chinacloudapi.cn",
                    because: "trailing slashes on allowed Microsoft Entra ID authority hosts must normalize to a canonical origin"));
    }

    [Theory]
    [InlineData("https://login.microsoftonline.com", "https://login.microsoftonline.com")]
    [InlineData("https://LOGIN.MICROSOFTONLINE.COM:443/", "https://login.microsoftonline.com")]
    [InlineData("https://login.microsoftonline.us/", "https://login.microsoftonline.us")]
    [InlineData("https://login.chinacloudapi.cn", "https://login.chinacloudapi.cn")]
    public void AuthorityHost_AcceptsAllowedMicrosoftCloudHosts(string input, string expected)
    {
        WithEnvironmentVariable("A365_AUTHORITY_HOST_PROD", null, () =>
            ConfigConstants.GetAuthorityHost("prod", input)
                .Should().Be(expected,
                    because: "official Microsoft Entra ID commercial and sovereign authority hosts on port 443 must be accepted and normalized"));
    }

    [Theory]
    [InlineData("https://graph.microsoft.com", "https://graph.microsoft.com")]
    [InlineData("https://GRAPH.MICROSOFT.COM:443/", "https://graph.microsoft.com")]
    [InlineData("https://graph.microsoft.us/", "https://graph.microsoft.us")]
    [InlineData("https://dod-graph.microsoft.us", "https://dod-graph.microsoft.us")]
    [InlineData("https://microsoftgraph.chinacloudapi.cn/", "https://microsoftgraph.chinacloudapi.cn")]
    public void GraphBaseUrl_AcceptsAllowedMicrosoftCloudHosts(string input, string expected)
    {
        WithEnvironmentVariable("A365_GRAPH_BASE_URL_PROD", null, () =>
            ConfigConstants.GetGraphBaseUrl("prod", input)
                .Should().Be(expected,
                    because: "official Microsoft Graph commercial and sovereign hosts on port 443 must be accepted and normalized"));
    }

    [Theory]
    [InlineData("https://attacker.example")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://127.0.0.1:8443")]
    [InlineData("https://[::1]")]
    [InlineData("https://localhost")]
    [InlineData("https://login.microsoftonline.com:8443")]
    [InlineData("https://login.microsoftonline.com.attacker.example")]
    [InlineData("https://evil-login.microsoftonline.com")]
    [InlineData("https://login.microsoftonline.com.")]
    [InlineData("https://graph.microsoft.com")]
    public void AuthorityHost_RejectsUntrustedOrNonDefaultPortHosts(string value)
    {
        WithEnvironmentVariable("A365_AUTHORITY_HOST_PROD", null, () =>
            FluentActions.Invoking(() => ConfigConstants.GetAuthorityHost("prod", value))
                .Should().Throw<ArgumentException>(
                    because: "authorityHost receives Entra client secrets and admin consent redirects and must only target official Microsoft Entra ID hosts on port 443")
                .WithMessage("*Authority host*"));

        FluentActions.Invoking(() => ConfigConstants.BuildTokenEndpointUrl(value, "11111111-1111-1111-1111-111111111111"))
            .Should().Throw<ArgumentException>(
                because: "token endpoint composition must reject untrusted authority hosts before any credential request is built");

        FluentActions.Invoking(() => ConfigConstants.BuildAdminConsentEndpointUrl(value, "11111111-1111-1111-1111-111111111111"))
            .Should().Throw<ArgumentException>(
                because: "admin consent URL composition must reject untrusted authority hosts");
    }

    [Theory]
    [InlineData("https://attacker.example")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://127.0.0.1:8443")]
    [InlineData("https://[::1]")]
    [InlineData("https://localhost")]
    [InlineData("https://graph.microsoft.com:8443")]
    [InlineData("https://graph.microsoft.com.attacker.example")]
    [InlineData("https://evil-graph.microsoft.com")]
    [InlineData("https://graph.microsoft.com.")]
    [InlineData("https://login.microsoftonline.com")]
    public void GraphBaseUrl_RejectsUntrustedOrNonDefaultPortHosts(string value)
    {
        WithEnvironmentVariable("A365_GRAPH_BASE_URL_PROD", null, () =>
            FluentActions.Invoking(() => ConfigConstants.GetGraphBaseUrl("prod", value))
                .Should().Throw<ArgumentException>(
                    because: "graphBaseUrl receives Microsoft Graph bearer tokens and requests and must only target official Microsoft Graph hosts on port 443")
                .WithMessage("*Graph base URL*"));
    }

    [Fact]
    public void EnvironmentScopedOverrides_RejectUntrustedAuthorityAndGraphHosts()
    {
        WithEnvironmentVariable("A365_AUTHORITY_HOST_PROD", "https://127.0.0.1:8443", () =>
            FluentActions.Invoking(() => ConfigConstants.GetAuthorityHost("prod"))
                .Should().Throw<ArgumentException>(
                    because: "environment-scoped authority overrides must enforce the same Microsoft host allowlist"));

        WithEnvironmentVariable("A365_GRAPH_BASE_URL_PROD", "https://attacker.example", () =>
            FluentActions.Invoking(() => ConfigConstants.GetGraphBaseUrl("prod"))
                .Should().Throw<ArgumentException>(
                    because: "environment-scoped Graph overrides must enforce the same Microsoft host allowlist"));
    }

    [Theory]
    [InlineData("prod", ConfigConstants.ObservabilityApiAppId)]
    [InlineData("commercial", ConfigConstants.ObservabilityApiAppId)]
    [InlineData("gcc", ConfigConstants.GccObservabilityApiAppId)]
    [InlineData("GCC Moderate", ConfigConstants.GccObservabilityApiAppId)]
    [InlineData("gcc-moderate", ConfigConstants.GccObservabilityApiAppId)]
    [InlineData("gcc-high", ConfigConstants.GccHighObservabilityApiAppId)]
    [InlineData("GCC High", ConfigConstants.GccHighObservabilityApiAppId)]
    [InlineData("dod", ConfigConstants.DodObservabilityApiAppId)]
    public void GetObservabilityApiAppId_ReturnsCloudSpecificResource(
        string environment,
        string expected)
    {
        ConfigConstants.GetObservabilityApiAppId(environment).Should().Be(expected,
            because: "Observability tokens and permission grants must target the resource deployed in the selected cloud");
    }

    [Fact]
    public void GetObservabilityApiIdentifierUri_UsesResolvedCloudResource()
    {
        ConfigConstants.GetObservabilityApiIdentifierUri("gcc")
            .Should().Be($"api://{ConfigConstants.GccObservabilityApiAppId}",
                because: "the admin-consent scope prefix must match the GCC Observability application ID");
    }

    [Fact]
    public void GetObservabilityApiAppId_WithAmbiguousAzureGovernmentCloud_Throws()
    {
        var act = () => ConfigConstants.GetObservabilityApiAppId("AzureUSGovernment");

        act.Should().Throw<ArgumentException>(
            because: "the Azure CLI government cloud name cannot distinguish GCC Moderate, GCC High, and DoD resources");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("prod")]
    [InlineData("gcc")]
    [InlineData("gcc-high")]
    [InlineData("dod")]
    public void EnsureUnambiguousEnvironment_AcceptsSpecificClouds(string? environment)
    {
        var act = () => ConfigConstants.EnsureUnambiguousEnvironment(environment);

        act.Should().NotThrow(
            because: "each of these environments identifies the resources of exactly one cloud");
    }

    [Fact]
    public void EnsureUnambiguousEnvironment_WithAzureGovernmentCloud_ThrowsWithGuidance()
    {
        var act = () => ConfigConstants.EnsureUnambiguousEnvironment("AzureUSGovernment");

        act.Should().Throw<ArgumentException>(
                because: "create-instance must stop before granting permissions in a cloud it cannot identify")
            .WithMessage("*Set the environment to gcc, gcc-high, or dod.*");
    }

    [Theory]
    [InlineData("http://graph.microsoft.com")]
    [InlineData("https://user@graph.microsoft.com")]
    [InlineData("https://graph.microsoft.com/v1.0")]
    [InlineData("https://graph.microsoft.com?query=value")]
    [InlineData("https://graph.microsoft.com/#fragment")]
    [InlineData("http://graph.example")]
    [InlineData("https://user@graph.example")]
    [InlineData("https://graph.example/path")]
    [InlineData("https://graph.example?query=value")]
    [InlineData("https://graph.example#fragment")]
    public void GraphBaseUrl_RejectsValuesThatAreNotHttpsOrigins(string value)
    {
        WithEnvironmentVariable("A365_GRAPH_BASE_URL_GCC_HIGH", null, () =>
            FluentActions.Invoking(() => ConfigConstants.GetGraphBaseUrl("gcc-high", value))
                .Should().Throw<ArgumentException>(
                    because: "origin-only HTTPS validation must reject scheme, userinfo, path, query, and fragment components even on allowed Microsoft Graph hosts"));
    }

    [Theory]
    [InlineData("http://login.microsoftonline.com")]
    [InlineData("https://user@login.microsoftonline.com")]
    [InlineData("https://login.microsoftonline.us/tenant")]
    [InlineData("https://login.microsoftonline.us?query=value")]
    [InlineData("https://login.microsoftonline.us/#fragment")]
    public void AuthorityHost_RejectsValuesThatAreNotHttpsOrigins(string value)
    {
        WithEnvironmentVariable("A365_AUTHORITY_HOST_GCC_HIGH", null, () =>
            FluentActions.Invoking(() => ConfigConstants.GetAuthorityHost("gcc-high", value))
                .Should().Throw<ArgumentException>(
                    because: "origin-only HTTPS validation must reject scheme, userinfo, path, query, and fragment components even on allowed Microsoft Entra ID hosts"));
    }

    private static void WithEnvironmentVariable(string name, string? value, Action assertion)
    {
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, value);
            assertion();
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
        }
    }
}
