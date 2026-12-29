// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Helpers;

/// <summary>
/// Tests for validating command lines passed to 'cmd.exe /c'.
/// </summary>
public class CommandArgumentGuardTests
{
    private const string SampleGuid = "37fc1c47-5eda-46ca-93b2-76baba49e605";

    [Fact]
    public void RequireGuid_ValidGuid_ReturnsCanonicalForm()
    {
        CommandArgumentGuard.RequireGuid("{37FC1C47-5EDA-46CA-93B2-76BABA49E605}", "agenticUserId")
            .Should().Be(SampleGuid, because: "only the canonical GUID text may reach the command line");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("x & other")]
    [InlineData(SampleGuid + " & other")]
    public void RequireGuid_NonGuid_Throws(string? value)
    {
        var act = () => CommandArgumentGuard.RequireGuid(value, "agenticUserId");

        act.Should().Throw<ArgumentException>().WithMessage("*agenticUserId*GUID*");
    }

    [Theory]
    [InlineData("az ad user delete --id x & other")]
    [InlineData("az ad user delete --id x && other")]
    [InlineData("az ad user delete --id x | other")]
    [InlineData("az ad user delete --id x > out.txt")]
    [InlineData("az ad user delete --id x < in.txt")]
    [InlineData("az ad user delete --id x ^& other")]
    [InlineData("az ad sp list --filter \"appId eq 'x' \" & other & \"\"")]
    [InlineData("az ad sp list --filter \"appId eq 'x")]
    [InlineData("az ad user delete --id x\r\nother")]
    [InlineData("az ad user delete --id x\nother")]
    [InlineData("az rest --url \"https://g/v1.0/grants/%OS:\"=%\" & other & rem \"\"\"")]
    [InlineData("az rest --url \"https://g/v1.0/grants/%CD%\"")]
    public void EnsureSafeForCmd_UnquotedMetacharacters_Throws(string commandLine)
    {
        var act = () => CommandArgumentGuard.EnsureSafeForCmd(commandLine);

        act.Should().Throw<ArgumentException>(because: "cmd.exe would run a second command, redirect output, or expand %VAR% and shift the quotes");
    }

    // Shapes of the real az command lines the CLI builds; a false positive here breaks setup or cleanup.
    [Theory]
    [InlineData("az ad app delete --id " + SampleGuid)]
    [InlineData("az ad user delete --id " + SampleGuid)]
    [InlineData("az ad sp create --id " + SampleGuid)]
    [InlineData("az ad sp list --filter \"appId eq '" + SampleGuid + "'\" --query \"[].{objectId:id,appId:appId,displayName:displayName}\" --output json")]
    [InlineData("az rest --method GET --url \"https://graph.microsoft.com/v1.0/servicePrincipals?$filter=appId eq '" + SampleGuid + "'&$select=id,appRoles\"")]
    [InlineData("az rest --method GET --url \"https://graph.microsoft.com/v1.0/oauth2PermissionGrants?$filter=clientId eq '" + SampleGuid + "' and consentType eq 'AllPrincipals'\"")]
    [InlineData("az rest --method PATCH --url \"https://graph.microsoft.com/v1.0/oauth2PermissionGrants/abc_DEF-123\" --body @\"C:\\Users\\me\\AppData\\Local\\Temp\\tmp1.json\" --headers Content-Type=application/json")]
    [InlineData("az account show --query tenantId -o tsv")]
    [InlineData("az login --tenant " + SampleGuid)]
    [InlineData("az --version")]
    public void EnsureSafeForCmd_RealAzCommandLines_DoNotThrow(string commandLine)
    {
        var act = () => CommandArgumentGuard.EnsureSafeForCmd(commandLine);

        act.Should().NotThrow(because: "metacharacters inside balanced double quotes are literal to cmd.exe");
    }

    [Fact]
    public void BuildCmdWrapperArguments_SafeArguments_PrefixesSlashC()
    {
        CommandExecutor.BuildCmdWrapperArguments("az", "ad user delete --id " + SampleGuid)
            .Should().Be("/v:off /c az ad user delete --id " + SampleGuid, because: "delayed expansion must be off so '!' is never expanded");
    }

    [Fact]
    public void BuildCmdWrapperArguments_UnsafeArguments_Throws()
    {
        var act = () => CommandExecutor.BuildCmdWrapperArguments("az", "ad user delete --id x & other");

        act.Should().Throw<ArgumentException>(because: "the executor must not pass an unsafe command line to cmd.exe");
    }

    [Theory]
    [InlineData("  My Agent-1_v2 (Prod)  ", "My Agent-1_v2 (Prod)")]
    [InlineData("Contoso.Agent", "Contoso.Agent")]
    [InlineData("R&D Assistant", "R&D Assistant")]
    [InlineData("Bob's Agent", "Bob's Agent")]
    [InlineData("Sales, EMEA Agent", "Sales, EMEA Agent")]
    [InlineData("C++ Helper", "C++ Helper")]
    [InlineData("(Dev) Bot", "(Dev) Bot")]
    [InlineData("_bot", "_bot")]
    [InlineData("Cafe\u0301 Agent", "Caf\u00E9 Agent")]
    public void TryValidateAndCanonicalizeAgentName_ValidDisplayNames_ReturnsNormalizedCanonicalName(string input, string expected)
    {
        var ok = CommandArgumentGuard.TryValidateAndCanonicalizeAgentName(input, out var canonical, out var error);

        ok.Should().BeTrue(because: "legitimate Entra display names including punctuation and combining marks must be accepted");
        canonical.Should().Be(expected, because: "whitespace must be trimmed and Unicode normalized to NFC");
        error.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("agent\r\nname")]
    [InlineData("agent\0name")]
    [InlineData("agent\tname")]
    [InlineData("agent\u202Ename")]
    public void TryValidateAndCanonicalizeAgentName_BlankOrControlChars_ReturnsFalse(string? input)
    {
        var ok = CommandArgumentGuard.TryValidateAndCanonicalizeAgentName(input, out var canonical, out var error);

        ok.Should().BeFalse(because: "blank, control, and bidi-override characters must be rejected in --agent-name");
        canonical.Should().BeEmpty();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("33333333-4444-5555-6666-777777777777", true)]
    [InlineData("T_33333333-4444-5555-6666-777777777777", true)]
    [InlineData("reg-id-that-cannot-be-deleted", true)]
    [InlineData("../evil", false)]
    [InlineData("T_3333?foo=bar", false)]
    [InlineData("T_3333/other", false)]
    [InlineData("T_3333 with space", false)]
    [InlineData("", false)]
    public void TryNormalizeEncodedRegistrationId_AcceptsOpaqueTenantPrefixedIdsAndRejectsUnsafePaths(string input, bool expectedValid)
    {
        var ok = CommandArgumentGuard.TryNormalizeEncodedRegistrationId(input, out var encoded);

        ok.Should().Be(expectedValid,
            because: "agent registration IDs are opaque service-assigned IDs (e.g. T_<guid>) that must remain intact while rejecting URL/path injection");
        if (expectedValid)
        {
            encoded.Should().Be(Uri.EscapeDataString(input),
                because: "opaque registration IDs must not be lowercased or altered");
        }
    }

    [Fact]
    public void TryValidateAndCanonicalizeAgentName_ExceedsMaxLength_ReturnsFalse()
    {
        var overLimit = new string('a', CommandArgumentGuard.MaxAgentNameLength + 1);

        var ok = CommandArgumentGuard.TryValidateAndCanonicalizeAgentName(overLimit, out _, out var error);

        ok.Should().BeFalse(because: "derived Entra blueprint display names must stay within Entra's 120-character limit");
        error.Should().Contain(CommandArgumentGuard.MaxAgentNameLength.ToString());
    }

    [Fact]
    public void BuildEncodedDisplayNameODataFilter_EscapesQuotesAndUrlEncodesQueryDelimiters()
    {
        var encoded = CommandArgumentGuard.BuildEncodedDisplayNameODataFilter("O'Brien & Co #1 + 2");

        encoded.Should().NotContain("&", because: "unescaped '&' would inject additional query parameters into Graph URLs");
        encoded.Should().NotContain("#", because: "unescaped '#' would truncate the Graph query string as a fragment");
        encoded.Should().NotContain("+", because: "unescaped '+' is decoded as space in query strings");
        Uri.UnescapeDataString(encoded).Should().Be("displayName eq 'O''Brien & Co #1 + 2'",
            because: "OData requires doubling single quotes inside string literals before URL encoding");
    }

    [Theory]
    [InlineData("R2gA-_xZ8k6abc_DEF-123", true)]
    [InlineData("abc/../def", false)]
    [InlineData("abc&other=1", false)]
    [InlineData("", false)]
    public void TryNormalizeEncodedGrantId_ValidatesBase64UrlAllowlist(string input, bool expectedValid)
    {
        var ok = CommandArgumentGuard.TryNormalizeEncodedGrantId(input, out _);

        ok.Should().Be(expectedValid,
            because: "oauth2PermissionGrant IDs interpolated into DELETE URLs must match the base64url allowlist without traversal segments");
    }
}
