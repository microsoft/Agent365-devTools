// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Helpers;

public class CommandStringHelperTests
{
    [Theory]
    [InlineData("simple-guid", "simple-guid")]
    [InlineData("12345678-1234-1234-1234-123456789012", "12345678-1234-1234-1234-123456789012")]
    [InlineData("value'with'quotes", "value''with''quotes")]
    [InlineData("'; rm -rf /; echo '", "''; rm -rf /; echo ''")]
    [InlineData("test'; Invoke-Expression 'malicious", "test''; Invoke-Expression ''malicious")]
    public void EscapePowerShellString_EscapesSingleQuotesCorrectly(string input, string expected)
    {
        // Act
        var result = CommandStringHelper.EscapePowerShellString(input);

        // Assert
        result.Should().Be(expected);
    }

    [Fact]
    public void EscapePowerShellString_WithNullInput_ReturnsNull()
    {
        // Act
        var result = CommandStringHelper.EscapePowerShellString(null!);

        // Assert
        result.Should().BeNull();
    }

    [Fact]
    public void EscapePowerShellString_WithEmptyString_ReturnsEmptyString()
    {
        // Act
        var result = CommandStringHelper.EscapePowerShellString(string.Empty);

        // Assert
        result.Should().BeEmpty();
    }

    [Theory]
    [InlineData("simple-value", false)]
    [InlineData("12345678-1234-1234-1234-123456789012", false)]
    [InlineData("value'with'quote", true)]
    [InlineData("value\"with\"doublequote", true)]
    [InlineData("value;with;semicolon", true)]
    [InlineData("value`with`backtick", true)]
    [InlineData("value$with$dollar", true)]
    [InlineData("value&with&ampersand", true)]
    [InlineData("value|with|pipe", true)]
    [InlineData("value<with>angle", true)]
    [InlineData("value\nwith\nnewline", true)]
    [InlineData("value\rwith\rcarriagereturn", true)]
    [InlineData("value\twith\ttab", true)]
    public void ContainsDangerousCharacters_DetectsCorrectly(string input, bool expected)
    {
        // Act
        var result = CommandStringHelper.ContainsDangerousCharacters(input);

        // Assert
        result.Should().Be(expected);
    }

    [Fact]
    public void ContainsDangerousCharacters_WithNullInput_ReturnsFalse()
    {
        // Act
        var result = CommandStringHelper.ContainsDangerousCharacters(null!);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void ContainsDangerousCharacters_WithEmptyString_ReturnsFalse()
    {
        // Act
        var result = CommandStringHelper.ContainsDangerousCharacters(string.Empty);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void EscapePowerShellString_PreventsSQLInjectionStyle()
    {
        // Arrange - simulate an attack attempting to inject commands
        var maliciousClientAppId = "abc123'; Remove-Item -Path 'C:\\*' -Recurse; Write-Host 'pwned";

        // Act
        var escaped = CommandStringHelper.EscapePowerShellString(maliciousClientAppId);

        // Assert
        // The single quotes should be doubled, making the attack harmless
        escaped.Should().Be("abc123''; Remove-Item -Path ''C:\\*'' -Recurse; Write-Host ''pwned");
        
        // Verify the escaped string would be treated as literal text in PowerShell
        // When used in a single-quoted string context like: 'appId eq '{escaped}''
        // PowerShell will interpret it as a literal string, not as code to execute
        escaped.Should().NotBe(maliciousClientAppId);
        escaped.Should().Contain("''"); // Doubled quotes indicate proper escaping
    }

    [Fact]
    public void EscapePowerShellString_WorksInRealWorldScenario()
    {
        // Arrange - simulate building an az rest command with escaped values
        var clientAppId = "test-app'; Write-Host 'injected";
        var graphToken = "token'; Invoke-Expression 'malicious";

        // Act
        var escapedAppId = CommandStringHelper.EscapePowerShellString(clientAppId);
        var escapedToken = CommandStringHelper.EscapePowerShellString(graphToken);

        var command = $"rest --method GET --url \"https://graph.microsoft.com/v1.0/applications?$filter=appId eq '{escapedAppId}'\" --headers \"Authorization=Bearer {escapedToken}\"";

        // Assert
        command.Should().Contain("test-app''; Write-Host ''injected");
        command.Should().Contain("token''; Invoke-Expression ''malicious");
        
        // The command string is now safe - the injected code will be treated as literal text
        // because single quotes within PowerShell single-quoted strings are escaped as ''
    }

    [Fact]
    public void FormatForDisplay_IdpClientSecretSeparateValue_RedactsSecret()
    {
        var result = CommandStringHelper.FormatForDisplay(
            "a365",
            ["develop-mcp", "register-external-mcp-server", "--idp-client-secret", "super-secret"]);

        result.Should().Contain("--idp-client-secret <redacted>",
            because: "diagnostic command echoes must not expose a client secret passed as a separate CLI argument");
        result.Should().NotContain("super-secret",
            because: "the original secret value must not survive in diagnostic output");
    }

    [Fact]
    public void FormatForDisplay_IdpClientSecretEqualsValue_RedactsSecret()
    {
        var result = CommandStringHelper.FormatForDisplay(
            "a365",
            ["develop-mcp", "register-external-mcp-server", "--idp-client-secret=super-secret"]);

        result.Should().Contain("--idp-client-secret=<redacted>",
            because: "diagnostic command echoes must redact inline secret option values");
        result.Should().NotContain("super-secret",
            because: "the original secret value must not survive in diagnostic output");
    }

    [Fact]
    public void FormatForDisplay_SecretLifetimeMonths_IsNotRedacted()
    {
        var result = CommandStringHelper.FormatForDisplay(
            "a365",
            ["develop-mcp", "register-external-mcp-server", "--secret-lifetime-months", "3"]);

        result.Should().Contain("--secret-lifetime-months 3",
            because: "secret lifetime is a numeric policy value, not a secret-bearing option");
    }

    [Fact]
    public void FormatForDisplay_NoArguments_ReturnsExecutableOnly()
    {
        var result = CommandStringHelper.FormatForDisplay("a365", []);

        result.Should().Be("a365",
            because: "the diagnostic command line should not include a trailing space when no arguments were supplied");
    }

    [Fact]
    public void FormatForDisplay_CleanupTenantAndAgentNameOptions_PseudonymizesSensitiveValues()
    {
        const string tenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520";
        const string agentName = "ContosoPayrollBot";

        var result = CommandStringHelper.FormatForDisplay(
            "a365",
            ["cleanup", "--agent-name", agentName, "--tenant-id", tenantId]);

        result.Should().NotContain(agentName,
            because: "the log run-start separator must not leak raw agent names");
        result.Should().NotContain(tenantId,
            because: "the log run-start separator must not leak raw tenant IDs");
        result.Should().Contain($"--agent-name {LogRedactionService.RedactAgentName(agentName)}",
            because: "agent names must be deterministically pseudonymized in the log separator for forensic correlation");
        result.Should().Contain($"--tenant-id {LogRedactionService.RedactTenantId(tenantId)}",
            because: "tenant IDs must be deterministically pseudonymized in the log separator for forensic correlation");
    }

    [Fact]
    public void FormatForDisplay_ShortAgentNameInlineTenantAndAuthToken_AllSanitized()
    {
        const string tenantDomain = "contoso.onmicrosoft.com";
        const string agentName = "HRBot";
        const string rawToken = "secret-bearer-token-value";
        const string blueprintId = "48e7c63c-15f8-42ff-9df9-7adb43889e34";

        var result = CommandStringHelper.FormatForDisplay(
            "a365",
            [
                "cleanup",
                "-n", agentName,
                $"--tenant-id={tenantDomain}",
                "--auth-token", rawToken,
                "--agent-blueprint-id", blueprintId
            ]);

        result.Should().NotContain(agentName,
            because: "short-flag -n agent name values must be pseudonymized consistently with --agent-name");
        result.Should().NotContain(tenantDomain,
            because: "inline --tenant-id= values must be pseudonymized consistently with separate values");
        result.Should().NotContain(rawToken,
            because: "--auth-token carries a secret and must be redacted");
        result.Should().NotContain(blueprintId,
            because: "tenant-specific blueprint IDs passed on the command line must be pseudonymized");
        result.Should().Contain("--auth-token <redacted>",
            because: "secret-bearing CLI flags must use the <redacted> placeholder");
        result.Should().Contain($"-n {LogRedactionService.RedactAgentName(agentName)}",
            because: "short-flag agent names must emit deterministic agent:<8-hex> pseudonyms");
        result.Should().Contain($"--tenant-id={LogRedactionService.RedactTenantId(tenantDomain)}",
            because: "inline tenant options must emit deterministic tid:<8-hex> pseudonyms");
    }

    [Fact]
    public void FormatForDisplay_ColonDelimitersAndBundledShortAgentName_AllSanitized()
    {
        const string tenantDomain = "example.org";
        const string secret = "super-secret-token";
        const string blueprintId = "48e7c63c-15f8-42ff-9df9-7adb43889e34";

        var result = CommandStringHelper.FormatForDisplay(
            "a365",
            [
                "cleanup",
                "--agent-name:AlphaBot",
                "-n:BetaBot",
                "-nGammaBot",
                $"--tenant-id:{tenantDomain}",
                $"--auth-token:{secret}",
                $"--agent-blueprint-id:{blueprintId}"
            ]);

        result.Should().NotContain("AlphaBot",
            because: "System.CommandLine accepts ':' option delimiters so --agent-name:X must be pseudonymized");
        result.Should().NotContain("BetaBot",
            because: "colon-delimited short option -n:X must be pseudonymized");
        result.Should().NotContain("GammaBot",
            because: "attached short option -nX must be pseudonymized");
        result.Should().NotContain(tenantDomain,
            because: "colon-delimited --tenant-id:example.org must be pseudonymized");
        result.Should().NotContain(secret,
            because: "colon-delimited --auth-token:secret must be redacted");
        result.Should().NotContain(blueprintId,
            because: "colon-delimited --agent-blueprint-id:<guid> must be pseudonymized");

        result.Should().Contain($"--agent-name:{LogRedactionService.RedactAgentName("AlphaBot")}",
            because: "colon delimiter must be preserved alongside the deterministic agent pseudonym");
        result.Should().Contain($"-n:{LogRedactionService.RedactAgentName("BetaBot")}",
            because: "colon delimiter on -n must be preserved alongside the deterministic agent pseudonym");
        result.Should().Contain($"-n{LogRedactionService.RedactAgentName("GammaBot")}",
            because: "attached -n<value> must be replaced with the deterministic agent pseudonym");
        result.Should().Contain($"--tenant-id:{LogRedactionService.RedactTenantId(tenantDomain)}",
            because: "colon-delimited tenant IDs must emit deterministic tid:<8-hex> pseudonyms");
        result.Should().Contain("--auth-token:<redacted>",
            because: "colon-delimited secret options must emit <redacted>");
    }

    [Fact]
    public void FormatArgumentsForDisplay_MultiwordAgentName_PseudonymizesEntireValueBeforeJoining()
    {
        var result = CommandStringHelper.FormatArgumentsForDisplay(
            ["setup", "all", "--agent-name", "Demo Agent", "--tenant-id", "example.org"]);

        result.Should().NotContain("Demo",
            because: "the first word of a multiword --agent-name must not leak in banners");
        result.Should().NotContain("Agent",
            because: "formatting the token array before joining must pseudonymize the entire multiword agent name atomically");
        result.Should().NotContain("example.org",
            because: "custom verified tenant domains passed to --tenant-id must be pseudonymized");
        result.Should().Contain($"--agent-name {LogRedactionService.RedactAgentName("Demo Agent")}",
            because: "multiword agent names must produce a single deterministic agent:<8-hex> pseudonym");
    }

    [Fact]
    public void FormatForDisplay_CombinedShortOptions_RedactsVnAttachedAndSeparatedValues()
    {
        var attached = CommandStringHelper.FormatForDisplay("a365", ["cleanup", "-vnDemoAgent"]);
        var separated = CommandStringHelper.FormatForDisplay("a365", ["cleanup", "-vn", "DemoAgent"]);
        var colon = CommandStringHelper.FormatForDisplay("a365", ["cleanup", "-yn:DemoAgent"]);

        var expectedAlias = LogRedactionService.RedactAgentName("DemoAgent");

        attached.Should().Be($"a365 cleanup -vn{expectedAlias}",
            because: "System.CommandLine bundles short flags like -vnDemoAgent so the attached agent name must be pseudonymized");
        separated.Should().Be($"a365 cleanup -vn {expectedAlias}",
            because: "bundled short flags ending in -n consume the next token as the agent name");
        colon.Should().Be($"a365 cleanup -yn:{expectedAlias}",
            because: "colon-delimited bundled short flags ending in -n must pseudonymize the inline value");
    }

    [Fact]
    public void FormatForConsole_QuotesMultiwordValuesAndMasksOnlySecrets()
    {
        var result = CommandStringHelper.FormatForConsole(
            "a365",
            ["setup", "all", "--agent-name", "Demo Agent", "--tenant-id", "example.org", "--auth-token", "raw-secret"]);

        result.Should().Be("a365 setup all --agent-name 'Demo Agent' --tenant-id example.org --auth-token <redacted>",
            because: "interactive console banners should stay copyable for operators while masking secret options");
    }

    [Fact]
    public void FormatForConsole_InlineAndAttachedOptionsWithSpaces_QuotesOnlyValueAndPreservesWindowsPaths()
    {
        var result = CommandStringHelper.FormatForConsole(
            "a365",
            [
                "setup", "all",
                "--agent-name=Demo Agent",
                "--agent-name:Second Agent",
                "--agent-name=O'Brien Agent",
                "-n=Short Equals",
                "-vn:Bundled Colon",
                "-nAttached Agent",
                "-vnBundled Attached",
                "-nO'Brien",
                "-vnO'Connor",
                "--agent-name=O'Brien",
                @"C:\Users\Example User\a365.config.json"
            ]);

        result.Should().Contain("--agent-name='Demo Agent'",
            because: "quoting only the value keeps whitespace before --agent-name so downstream log redactors match");
        result.Should().Contain("--agent-name:'Second Agent'",
            because: "colon-delimited inline options must keep the option prefix and ':' outside quotes");
        result.Should().Contain("--agent-name=\"O'Brien Agent\"",
            because: "values containing single quotes must use double quotes around only the value");
        result.Should().Contain("-n='Short Equals'",
            because: "inline short options must keep -n= outside quotes");
        result.Should().Contain("-vn:'Bundled Colon'",
            because: "bundled short options with ':' must keep -vn: outside quotes");
        result.Should().Contain("-n'Attached Agent'",
            because: "attached short options must keep -n outside quotes");
        result.Should().Contain("-vn'Bundled Attached'",
            because: "bundled attached short options must keep -vn outside quotes");
        result.Should().Contain("-n\"O'Brien\"",
            because: "apostrophe-containing attached options without whitespace must quote only the value in double quotes");
        result.Should().Contain("-vn\"O'Connor\"",
            because: "apostrophe-containing bundled attached options without whitespace must quote only the value in double quotes");
        result.Should().Contain("--agent-name=\"O'Brien\"",
            because: "apostrophe-containing inline options without whitespace must quote only the value in double quotes");
        result.Should().Contain(@"'C:\Users\Example User\a365.config.json'",
            because: "Windows paths containing a drive colon do not start with '-' and must be quoted as a single argument");
    }

    [Fact]
    public void FormatForDisplayAndConsole_MalformedMissingValueBeforeSecretOption_StillRedactsSecretValue()
    {
        const string fixtureOpaqueValue = "synthetic-opaque-secret-42!";

        var displayResult = CommandStringHelper.FormatForDisplay(
            "a365",
            ["develop-mcp", "register-external-mcp-server", "--service-tree-id", "--idp-client-secret", fixtureOpaqueValue]);
        var displayInlineResult = CommandStringHelper.FormatForDisplay(
            "a365",
            ["setup", "all", "--agent-name", $"--idp-client-secret={fixtureOpaqueValue}"]);
        var displayChainedSecretResult = CommandStringHelper.FormatForDisplay(
            "a365",
            ["develop-mcp", "--auth-token", "--idp-client-secret", fixtureOpaqueValue]);
        var consoleChainedSecretResult = CommandStringHelper.FormatForConsole(
            "a365",
            ["develop-mcp", "--auth-token", "--idp-client-secret", fixtureOpaqueValue]);

        displayResult.Should().NotContain(fixtureOpaqueValue,
            because: "a missing value after --service-tree-id must not consume --idp-client-secret and expose its value");
        displayResult.Should().Contain("--service-tree-id --idp-client-secret <redacted>",
            because: "malformed option sequences must still recognize and redact the following secret option");
        displayInlineResult.Should().NotContain(fixtureOpaqueValue,
            because: "a missing value after --agent-name must not prevent inline --idp-client-secret= redaction");
        displayInlineResult.Should().Contain("--agent-name --idp-client-secret=<redacted>",
            because: "inline secret options after a valueless option must still be redacted");
        displayChainedSecretResult.Should().NotContain(fixtureOpaqueValue,
            because: "two adjacent secret options with the first missing its value must still redact the second option's value");
        consoleChainedSecretResult.Should().NotContain(fixtureOpaqueValue,
            because: "FormatForConsole must also preserve secret masking when two secret flags appear consecutively");
    }

    [Fact]
    public void FormatForConsole_OptionsContainingDoubleQuotes_QuotesValuesCleanly()
    {
        var result = CommandStringHelper.FormatForConsole(
            "a365",
            [
                "setup", "all",
                "--agent-name", "Private\"PayrollBot",
                "--agent-name=Private\"PayrollBot",
                "--agent-name:Private\"PayrollBot",
                "-nPrivate\"PayrollBot",
                "-vnPrivate\"PayrollBot",
                "--agent-name=O'Brien\"PayrollBot",
                "-vnO'Brien\"PayrollBot"
            ]);

        result.Should().Contain("--agent-name 'Private\"PayrollBot'",
            because: "values containing double quotes without whitespace must still be quoted so log redactors do not truncate at '\"'");
        result.Should().Contain("--agent-name='Private\"PayrollBot'",
            because: "inline '=' options containing double quotes must quote only the value");
        result.Should().Contain("--agent-name:'Private\"PayrollBot'",
            because: "inline ':' options containing double quotes must quote only the value");
        result.Should().Contain("-n'Private\"PayrollBot'",
            because: "attached -n options containing double quotes must keep -n outside quotes");
        result.Should().Contain("-vn'Private\"PayrollBot'",
            because: "bundled attached -vn options containing double quotes must keep -vn outside quotes");
        result.Should().Contain("--agent-name=\"O'Brien\\\"PayrollBot\"",
            because: "values containing both apostrophes and double quotes must escape inner double quotes inside double-quoted values");
        result.Should().Contain("-vn\"O'Brien\\\"PayrollBot\"",
            because: "bundled attached options containing both quote types must escape inner double quotes");
    }

    [Fact]
    public void FormatForConsole_OptionValuesWithEmbeddedNewlines_EscapesNewlinesIntoSingleLine()
    {
        var result = CommandStringHelper.FormatForConsole(
            "a365",
            [
                "setup", "all",
                "--agent-name", "Private\nPayroll",
                "--agent-name=Private\r\nPayroll",
                "-vnPrivate\nPayroll"
            ]);

        result.Should().NotContain("\n",
            because: "embedded newlines in option values must be escaped so console banners stay single-line and cannot split redactor matches");
        result.Should().NotContain("\r",
            because: "embedded carriage returns in option values must be escaped");
        result.Should().Contain(@"--agent-name 'Private\nPayroll'",
            because: "separated option values with embedded LF must render as literal \\n inside quotes");
        result.Should().Contain(@"--agent-name='Private\r\nPayroll'",
            because: "inline option values with embedded CRLF must render as literal \\r\\n inside quotes");
        result.Should().Contain(@"-vn'Private\nPayroll'",
            because: "attached short options with embedded LF must keep -vn outside quotes and escape LF");
    }

    [Fact]
    public void FormatForConsole_AttachedShortOptionContainingColonOrEquals_QuotesEntireValueAfterPrefix()
    {
        var formatted = CommandStringHelper.FormatForConsole(
            "a365",
            [
                "setup", "all",
                "-nFinance:Payroll ConfidentialSuffix",
                "-vnOps=Budget ConfidentialTwo",
                "-n:Delimited Name"
            ]);

        formatted.Should().Contain("-n'Finance:Payroll ConfidentialSuffix'",
            because: "a colon inside an attached -n value must be quoted as part of the value so downstream redactors match the entire name");
        formatted.Should().Contain("-vn'Ops=Budget ConfidentialTwo'",
            because: "an equals sign inside an attached -vn value must be quoted as part of the value");
        formatted.Should().Contain("-n:'Delimited Name'",
            because: "an explicit colon delimiter immediately after -n must remain outside quotes");

        var sanitized = LogRedactionService.SanitizeRuntimeLogLine(formatted);
        sanitized.Should().NotContain("ConfidentialSuffix",
            because: "no portion of an attached -n value containing a colon may leak into runtime logs");
        sanitized.Should().NotContain("ConfidentialTwo",
            because: "no portion of an attached -vn value containing an equals sign may leak into runtime logs");
        sanitized.Should().NotContain("Delimited Name",
            because: "colon-delimited -n values must also be fully redacted");
    }
}
