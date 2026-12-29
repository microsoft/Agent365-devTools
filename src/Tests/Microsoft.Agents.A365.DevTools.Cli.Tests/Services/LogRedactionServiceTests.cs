// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Services;

public class LogRedactionServiceTests
{
    private readonly LogRedactionService _sut = new();
    private const string Source = "/logs/a365.setup.log";

    [Fact]
    public void Redact_JwtToken_IsReplaced()
    {
        var log = "[DBG] Token scp: openid | token: eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJ1c2VyIn0.abc123-XYZ_";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain("<JWT-TOKEN>",
            because: "JWT tokens must be replaced with the JWT placeholder so secrets are never shared");
        result.RedactedContent.Should().NotContain("eyJhbGciOiJSUzI1NiJ9",
            because: "the original JWT header must not survive in redacted output (security/privacy invariant)");
        result.TokensRedacted.Should().Be(1,
            because: "exactly one JWT token was present and it must be counted to keep the redaction summary trustworthy");
    }

    [Fact]
    public void Redact_EmailAddress_IsReplacedWithAlias()
    {
        var log = "[INF] Current user: aarthi-dev <aarthi-dev@agent365002.onmicrosoft.com>";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain("<email-1>",
            because: "email addresses must be replaced with stable aliases in redacted output");
        result.RedactedContent.Should().NotContain("aarthi-dev@agent365002.onmicrosoft.com",
            because: "the original email address must not survive in redacted output (privacy invariant)");
        result.EmailsRedacted.Should().Be(1,
            because: "exactly one email was present and it must be counted to keep the redaction summary trustworthy");
    }

    [Fact]
    public void Redact_SameEmailAppearsMultipleTimes_SameAliasUsed()
    {
        var log = "[INF] User: user@contoso.com\n[INF] Sponsor: user@contoso.com";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().NotContain("user@contoso.com",
            because: "no occurrence of the original email may survive in redacted output (privacy invariant)");
        result.EmailsRedacted.Should().Be(1,
            because: "the same email value must count once even when it appears multiple times");
        // Both lines replaced with the same alias
        var lines = result.RedactedContent.Split('\n').Where(l => l.StartsWith("[INF]")).ToList();
        var alias1 = lines[0].Split(' ').Last().Trim();
        var alias2 = lines[1].Split(' ').Last().Trim();
        alias1.Should().Be(alias2,
            because: "the same email value must always map to the same alias so log correlation is preserved");
    }

    [Fact]
    public void Redact_TwoDistinctEmails_GetDifferentAliases()
    {
        var log = "[INF] User: alice@contoso.com\n[INF] Owner: bob@contoso.com";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain("<email-1>",
            because: "the first distinct email must receive the email-1 alias");
        result.RedactedContent.Should().Contain("<email-2>",
            because: "the second distinct email must receive a different alias to preserve identity separation");
        result.EmailsRedacted.Should().Be(2,
            because: "two distinct emails were present and both must be counted");
    }

    [Fact]
    public void Redact_Guid_IsReplacedWithAlias()
    {
        var log = "[INF] Blueprint ID: 48e7c63c-15f8-42ff-9df9-7adb43889e34";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain("<id-1>",
            because: "GUIDs must be replaced with stable id aliases in redacted output");
        result.RedactedContent.Should().NotContain("48e7c63c-15f8-42ff-9df9-7adb43889e34",
            because: "the original GUID must not survive in redacted output (privacy invariant)");
        result.IdsRedacted.Should().Be(1,
            because: "exactly one GUID was present and it must be counted to keep the redaction summary trustworthy");
    }

    [Theory]
    [InlineData(ConfigConstants.ObservabilityApiAppId)]
    [InlineData(ConfigConstants.GccObservabilityApiAppId)]
    [InlineData(ConfigConstants.GccHighObservabilityApiAppId)]
    [InlineData(ConfigConstants.DodObservabilityApiAppId)]
    public void Redact_ObservabilityResourceAppId_IsPreserved(string appId)
    {
        var result = _sut.Redact($"[INF] Observability resource: {appId}", Source);

        result.RedactedContent.Should().Contain(appId,
            because: "public cloud-specific Observability app IDs must remain visible for support diagnostics");
        result.IdsRedacted.Should().Be(0,
            because: "well-known first-party resource IDs do not identify a tenant or user");
    }

    [Fact]
    public void Redact_SameGuidAppearsMultipleTimes_SameAliasUsed()
    {
        var guid = "48e7c63c-15f8-42ff-9df9-7adb43889e34";
        var log = $"[INF] Blueprint ID: {guid}\n[INF] Confirmed: {guid}";

        var result = _sut.Redact(log, Source);

        result.IdsRedacted.Should().Be(1,
            because: "the same GUID must count once even when it appears multiple times");
        result.RedactedContent.Should().NotContain(guid,
            because: "no occurrence of the original GUID may survive in redacted output (privacy invariant)");
    }

    [Fact]
    public void Redact_TwoDistinctGuids_GetDifferentAliases()
    {
        var log = "[INF] Blueprint: 48e7c63c-15f8-42ff-9df9-7adb43889e34\n[INF] User ID: 2cd3a148-4462-4f3c-8a8e-0c6f051c6a27";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain("<id-1>",
            because: "the first distinct GUID must receive the id-1 alias");
        result.RedactedContent.Should().Contain("<id-2>",
            because: "the second distinct GUID must receive a different alias to preserve identity separation");
        result.IdsRedacted.Should().Be(2,
            because: "two distinct GUIDs were present and both must be counted");
    }

    [Fact]
    public void Redact_NonSensitiveLine_IsPreservedVerbatim()
    {
        var log = "[INF] Requirements: 3 passed, 1 warnings, 0 failed";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain("[INF] Requirements: 3 passed, 1 warnings, 0 failed");
        result.EmailsRedacted.Should().Be(0);
        result.IdsRedacted.Should().Be(0);
        result.TokensRedacted.Should().Be(0);
        result.UsernamesRedacted.Should().Be(0);
    }

    [Fact]
    public void Redact_SummaryHeader_PrependedWithCounts()
    {
        var log = "[INF] User: dev@contoso.com\n[INF] ID: 48e7c63c-15f8-42ff-9df9-7adb43889e34";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().StartWith("# Redacted by a365 logs export");
        result.RedactedContent.Should().Contain("1 email(s), 1 id(s), 0 JWT token(s), 0 username(s)");
        result.RedactedContent.Should().Contain($"# Original: {Source}");
    }

    [Fact]
    public void Redact_MixedRealLogLine_FullyRedacted()
    {
        var log = "[INF] Current user: Aarthi-dev <aarthi-dev@agent365002.onmicrosoft.com>\n" +
                  "[INF] Sponsor and Owner: User ID 2cd3a148-4462-4f3c-8a8e-0c6f051c6a27\n" +
                  "[INF] Blueprint ID: 48e7c63c-15f8-42ff-9df9-7adb43889e34\n" +
                  "[INF] Requirements: 3 passed, 1 warnings, 0 failed";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().NotContain("aarthi-dev@agent365002.onmicrosoft.com",
            because: "the original email must not survive in redacted output (privacy invariant)");
        result.RedactedContent.Should().NotContain("2cd3a148-4462-4f3c-8a8e-0c6f051c6a27",
            because: "the original user GUID must not survive in redacted output (privacy invariant)");
        result.RedactedContent.Should().NotContain("48e7c63c-15f8-42ff-9df9-7adb43889e34",
            because: "the original blueprint GUID must not survive in redacted output (privacy invariant)");
        result.RedactedContent.Should().Contain("[INF] Requirements: 3 passed, 1 warnings, 0 failed",
            because: "non-sensitive lines must be preserved verbatim so the log remains useful for support");
        result.EmailsRedacted.Should().Be(1,
            because: "exactly one distinct email was present and must be counted accurately");
        result.IdsRedacted.Should().Be(2,
            because: "two distinct GUIDs were present and both must be counted accurately");
    }

    [Fact]
    public void Redact_GuidAliasIsCaseInsensitive()
    {
        // Same GUID in different cases should map to the same alias
        var lower = "48e7c63c-15f8-42ff-9df9-7adb43889e34";
        var upper = "48E7C63C-15F8-42FF-9DF9-7ADB43889E34";
        var log = $"[INF] A: {lower}\n[INF] B: {upper}";

        var result = _sut.Redact(log, Source);

        result.IdsRedacted.Should().Be(1);
    }

    [Fact]
    public void Redact_EmptyLog_ReturnsHeaderOnly()
    {
        var result = _sut.Redact(string.Empty, Source);

        result.RedactedContent.Should().StartWith("# Redacted by a365 logs export");
        result.EmailsRedacted.Should().Be(0);
        result.IdsRedacted.Should().Be(0);
        result.TokensRedacted.Should().Be(0);
        result.UsernamesRedacted.Should().Be(0);
    }

    [Fact]
    public void Redact_NullLogContent_ThrowsArgumentNullException()
    {
        var act = () => _sut.Redact(null!, Source);

        act.Should().Throw<ArgumentNullException>().WithParameterName("logContent");
    }

    [Fact]
    public void Redact_JwtAndEmailOnSameLine_BothRedactedWithoutCrossContamination()
    {
        // The @ in a JWT payload must not be matched by the email pattern after JWT redaction
        var jwt = "eyJhbGciOiJSUzI1NiJ9.eyJ1cG4iOiJ1c2VyQGNvbnRvc28uY29tIn0.sig";
        var log = $"[DBG] Token: {jwt} | contact: admin@contoso.com";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain("<JWT-TOKEN>",
            because: "the JWT token must be replaced with the JWT placeholder");
        result.RedactedContent.Should().Contain("<email-1>",
            because: "the standalone email must still be aliased even when a JWT appears on the same line");
        result.TokensRedacted.Should().Be(1,
            because: "exactly one JWT token was present and the count must match");
        // The email inside the JWT payload must not be counted separately
        result.EmailsRedacted.Should().Be(1,
            because: "the email-like substring inside the JWT payload must NOT be re-counted after JWT redaction (cross-contamination would inflate the count)");
    }

    [Fact]
    public void Redact_WindowsPathInSourceFilePath_UsernameIsRedactedInHeader()
    {
        var windowsSource = @"C:\Users\me\AppData\Local\Microsoft.Agents.A365.DevTools.Cli\logs\a365.setup.log";
        var log = "[INF] Setup complete";

        var result = _sut.Redact(log, windowsSource);

        result.RedactedContent.Should().Contain(@"# Original: C:\Users\<username-1>\AppData\Local\Microsoft.Agents.A365.DevTools.Cli\logs\a365.setup.log",
            because: "the OS username in the source file path must be redacted in the header so the exported log is safe to share");
        result.RedactedContent.Should().NotContain(@"C:\Users\me\",
            because: "the original OS username in the source path must not survive in the header (privacy invariant)");
        result.UsernamesRedacted.Should().Be(1,
            because: "the username from the source path must be counted in the redaction summary");
    }

    [Fact]
    public void Redact_MacOsUserPath_UsernameIsRedacted()
    {
        var log = "[INF] Config: /Users/aarthisaravanakumar/code/Sample-Agents/appsettings.json";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain("<username-1>",
            because: "the OS username in a macOS /Users/ path must be replaced with a stable alias");
        result.RedactedContent.Should().NotContain("aarthisaravanakumar",
            because: "the original OS username must not survive in redacted output (privacy invariant)");
        result.RedactedContent.Should().Contain("/Users/<username-1>/code/Sample-Agents/appsettings.json",
            because: "the rest of the path must be preserved verbatim for debugging context");
        result.UsernamesRedacted.Should().Be(1,
            because: "exactly one username was present and it must be counted to keep the redaction summary trustworthy");
    }

    [Fact]
    public void Redact_WindowsUserPath_UsernameIsRedacted()
    {
        var log = @"[INF] Config: C:\Users\johndoe\source\repos\project\appsettings.json";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain("<username-1>",
            because: "the OS username in a Windows C:\\Users\\ path must be replaced with a stable alias");
        result.RedactedContent.Should().NotContain("johndoe",
            because: "the original OS username must not survive in redacted output (privacy invariant)");
        result.UsernamesRedacted.Should().Be(1,
            because: "exactly one username was present and it must be counted to keep the redaction summary trustworthy");
    }

    [Fact]
    public void Redact_LinuxHomePath_UsernameIsRedacted()
    {
        var log = "[INF] Config: /home/ubuntu/project/appsettings.json";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain("<username-1>",
            because: "the OS username in a Linux /home/ path must be replaced with a stable alias");
        result.RedactedContent.Should().NotContain("/home/ubuntu",
            because: "the original OS username must not survive in redacted output (privacy invariant)");
        result.UsernamesRedacted.Should().Be(1,
            because: "exactly one username was present and it must be counted to keep the redaction summary trustworthy");
    }

    [Fact]
    public void Redact_SameUsernameAppearsMultipleTimes_SameAliasUsed()
    {
        var log = "[INF] Config: /Users/alice/project/appsettings.json\n[INF] Key: /Users/alice/project/key.pem";

        var result = _sut.Redact(log, Source);

        result.UsernamesRedacted.Should().Be(1,
            because: "the same OS username must count once even when it appears multiple times");
        result.RedactedContent.Should().NotContain("/Users/alice",
            because: "no occurrence of the original OS username may survive in redacted output (privacy invariant)");
    }

    [Fact]
    public void Redact_TwoDistinctPathUsernames_GetDifferentAliases()
    {
        var log = "[INF] A: /Users/alice/project\n[INF] B: /Users/bob/project";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain("<username-1>",
            because: "the first distinct OS username must receive the username-1 alias");
        result.RedactedContent.Should().Contain("<username-2>",
            because: "the second distinct OS username must receive a different alias to preserve identity separation");
        result.UsernamesRedacted.Should().Be(2,
            because: "two distinct usernames were present and both must be counted");
    }

    [Fact]
    public void Redact_CorrelationIdGuid_PreservedVerbatim()
    {
        var traceGuid = "3b3c813b-b994-46e8-a276-1d6d2233bafd";
        var log = $"[DBG] Starting setup all (CorrelationId: {traceGuid})";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain(traceGuid,
            because: "CorrelationId values are session-local debug identifiers — they aren't sensitive and Microsoft support needs them to correlate with server-side logs");
        result.IdsRedacted.Should().Be(0,
            because: "preserved diagnostic IDs must not be counted as redactions in the header summary");
    }

    [Fact]
    public void Redact_TraceIdGuid_PreservedVerbatim()
    {
        var traceGuid = "3b3c813b-b994-46e8-a276-1d6d2233bafd";
        var log = $"[DBG] TraceId: {traceGuid}";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain(traceGuid,
            because: "TraceId values pair the CLI log with server-side traces for diagnosis — preserving them keeps the log useful for support");
    }

    [Fact]
    public void Redact_GraphRequestId_PreservedVerbatim()
    {
        var requestId = "68d4be1a-a52a-4303-a013-95879cbab3a4";
        var log = $"[WRN] OAuth2 grant failed. Graph response: {{\"error\":{{\"code\":\"Authorization_RequestDenied\",\"innerError\":{{\"request-id\":\"{requestId}\"}}}}}}";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain(requestId,
            because: "Microsoft Graph request-id values are needed by support to look up the exact server-side request — preserving them is safe (they're random per call) and essential for escalation");
    }

    [Fact]
    public void Redact_ClientRequestIdInQuotes_PreservedVerbatim()
    {
        var clientRequestId = "8b1d308d-a322-4fff-a778-c6f8cac85642";
        var log = $"[DBG] response: {{\"client-request-id\":\"{clientRequestId}\"}}";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain(clientRequestId,
            because: "client-request-id appears inside JSON error bodies and is equally useful for support escalation — the redactor must handle the quoted JSON form");
    }

    [Fact]
    public void Redact_MicrosoftGraphAppId_PreservedVerbatim()
    {
        var graphAppId = "00000003-0000-0000-c000-000000000000";
        var log = $"[INF] Successfully added required resource access for {graphAppId} to application abc12345-1234-1234-1234-123456789012";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain(graphAppId,
            because: "the Microsoft Graph well-known appId is a public constant in product documentation — preserving it makes the log readable while tenant-specific GUIDs remain redacted");
        result.RedactedContent.Should().NotContain("abc12345-1234-1234-1234-123456789012",
            because: "tenant-specific application IDs must still be redacted even when other GUIDs on the same line are preserved");
    }

    [Fact]
    public void Redact_TenantSpecificGuidWithSameValueAsCorrelationId_PreservedByContext()
    {
        // Edge case: if a tenant ID happens to equal a session CorrelationId (highly unlikely),
        // preservation by context wins over redaction. This keeps the redactor predictable.
        var sharedGuid = "3b3c813b-b994-46e8-a276-1d6d2233bafd";
        var log = $"[DBG] CorrelationId: {sharedGuid}\n[DBG] Tenant: {sharedGuid}";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().NotContain("<id-",
            because: "when a GUID appears anywhere in a diagnostic-ID context, all occurrences are preserved — collisions between CorrelationId and tenant ID are vanishingly rare in practice");
    }

    [Fact]
    public void Redact_DiagnosticIdsAndSensitiveGuids_OnlySensitiveAreAliased()
    {
        var correlationId = "3b3c813b-b994-46e8-a276-1d6d2233bafd";
        var tenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520";
        var blueprintSpId = "06f722e1-3d94-471e-8758-d965ef268d5d";
        var log = $"[DBG] CorrelationId: {correlationId}\n" +
                  $"[DBG] Tenant: {tenantId}\n" +
                  $"[DBG] Blueprint SP: {blueprintSpId}";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().Contain(correlationId,
            because: "the CorrelationId must be preserved for diagnosis");
        result.RedactedContent.Should().NotContain(tenantId,
            because: "the tenant ID identifies the customer org and must remain redacted");
        result.RedactedContent.Should().NotContain(blueprintSpId,
            because: "tenant-specific service principal object IDs must remain redacted");
        result.IdsRedacted.Should().Be(2,
            because: "the tenant ID and blueprint SP ID are the only IDs that should be counted as redactions");
    }

    [Fact]
    public void HashIdentifier_IsDeterministicCaseInsensitiveAndIdempotent()
    {
        var lower = LogRedactionService.HashIdentifier("tid", "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520");
        var upper = LogRedactionService.HashIdentifier("tid", "BC51DDF2-9C8B-45E7-8E08-C7AC238F6520");
        var secondPass = LogRedactionService.HashIdentifier("tid", lower);

        lower.Should().MatchRegex("^tid:[0-9a-f]{8}$",
            because: "pseudonyms must use the deterministic <prefix>:<8-hex> format");
        upper.Should().Be(lower,
            because: "identifiers differing only by case must produce the same pseudonym for log correlation");
        secondPass.Should().Be(lower,
            because: "repeated redaction passes must be idempotent so call-site and file-logger sanitization match (Rule 5)");
    }

    [Theory]
    [InlineData(null, "(none)")]
    [InlineData("", "(none)")]
    [InlineData("   ", "(none)")]
    [InlineData("(unknown)", "(unknown)")]
    [InlineData("(none)", "(none)")]
    [InlineData("<name>", "<name>")]
    [InlineData("<tenant-id>", "<tenant-id>")]
    public void HashIdentifier_PreservesEmptySentinelsAndDocPlaceholders(string? input, string expected)
    {
        LogRedactionService.HashIdentifier("agent", input).Should().Be(expected,
            because: "absent-value sentinels and CLI help placeholders carry no sensitive data and must remain legible");
    }

    [Fact]
    public void HashIdentifier_WithWhitespacePrefix_ThrowsArgumentException()
    {
        var act = () => LogRedactionService.HashIdentifier("  ", "value");

        act.Should().Throw<ArgumentException>(
            because: "non-nullable string parameters that must be non-empty require ThrowIfNullOrWhiteSpace (Rule 3)");
    }

    [Fact]
    public void RedactObjectId_PreservesWellKnownPublicAppIds_AndHashesTenantGuids()
    {
        const string tenantObjectId = "48e7c63c-15f8-42ff-9df9-7adb43889e34";

        LogRedactionService.RedactObjectId(AuthenticationConstants.WellKnownClientAppId)
            .Should().Be(AuthenticationConstants.WellKnownClientAppId,
                because: "the first-party Agent 365 CLI app ID is a public Microsoft constant safe for security monitoring");
        LogRedactionService.RedactObjectId(AuthenticationConstants.A365ManagerAppId)
            .Should().Be(AuthenticationConstants.A365ManagerAppId,
                because: "the Agent 365 manager app ID is a public Microsoft constant");
        LogRedactionService.RedactObjectId(tenantObjectId)
            .Should().MatchRegex("^obj:[0-9a-f]{8}$",
                because: "tenant-specific object IDs must be pseudonymized before reaching runtime logs");
    }

    [Fact]
    public void SanitizeRuntimeLogLine_RedactsTokensUpnsTenantsAgentNamesODataAndCliFlags_WhilePreservingDiagnostics()
    {
        const string correlationId = "3b3c813b-b994-46e8-a276-1d6d2233bafd";
        const string tenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520";
        const string objId = "48e7c63c-15f8-42ff-9df9-7adb43889e34";
        const string upn = "alice@contoso.onmicrosoft.com";
        const string jwt = "eyJhbGciOiJSUzI1NiJ9.eyJ1cG4iOiJhbGljZUBjb250b3NvLmNvbSJ9.sig123";

        var line =
            $"CorrelationId: {correlationId} | " +
            $"Authorization: Bearer opaque_secret_token_1234567890 | " +
            $"jwt={jwt} | user={upn} | domain=contoso.onmicrosoft.com | " +
            $"url=https://login.microsoftonline.com/{tenantId}/adminconsent?client_id={objId} | " +
            $"graph=https://graph.microsoft.com/v1.0/applications?$filter=displayName%20eq%20%27PayrollBot%20Blueprint%27 | " +
            $"cmd=pwsh -Command \"Connect-MgGraph -TenantId '{tenantId}' -ClientId '{AuthenticationConstants.WellKnownClientAppId}'\" | " +
            @"path=C:\Users\alice\a365.config.json | hint=a365 cleanup --agent-name <name>";

        var sanitized = LogRedactionService.SanitizeRuntimeLogLine(line);

        sanitized.Should().Contain(correlationId,
            because: "CorrelationId must be preserved verbatim for forensic trace correlation");
        sanitized.Should().Contain(AuthenticationConstants.WellKnownClientAppId,
            because: "well-known first-party public app IDs must remain visible for security monitoring");
        sanitized.Should().Contain("--agent-name <name>",
            because: "documentation placeholders in CLI guidance must not be hashed");
        sanitized.Should().Contain("Bearer <REDACTED>",
            because: "opaque Bearer tokens must be redacted from local runtime logs");
        sanitized.Should().Contain("<JWT-TOKEN>",
            because: "JWT tokens must be redacted from local runtime logs");

        sanitized.Should().NotContain("opaque_secret_token_1234567890",
            because: "raw Bearer tokens must never survive in runtime logs");
        sanitized.Should().NotContain("eyJhbGciOiJSUzI1NiJ9",
            because: "raw JWT tokens must never survive in runtime logs");
        sanitized.Should().NotContain(upn,
            because: "raw UPNs/login hints must never survive in runtime logs");
        sanitized.Should().NotContain("contoso.onmicrosoft.com",
            because: "domain-form tenant identifiers must never survive in runtime logs");
        sanitized.Should().NotContain(tenantId,
            because: "raw tenant GUIDs must never survive in runtime logs");
        sanitized.Should().NotContain(objId,
            because: "raw tenant object GUIDs must never survive in runtime logs");
        sanitized.Should().NotContain("PayrollBot",
            because: "agent display names in Graph OData filter URLs must be pseudonymized");
        sanitized.Should().NotContain(@"\alice\",
            because: "OS path usernames must be pseudonymized in runtime logs");
    }

    [Fact]
    public void Redact_StandaloneTenantDomainAndAlreadyPseudonymizedUser_HandledConsistently()
    {
        var log = "[INF] Tenant: contoso.onmicrosoft.com\n[INF] File: C:\\Users\\user:a1b2c3d4\\a365.config.json";

        var result = _sut.Redact(log, Source);

        result.RedactedContent.Should().NotContain("contoso.onmicrosoft.com",
            because: "exported logs must redact standalone domain-form tenant identifiers as well as GUIDs");
        result.RedactedContent.Should().Contain(@"C:\Users\user:a1b2c3d4\a365.config.json",
            because: "already-pseudonymized runtime OS username tokens should not be double-redacted on export");
        result.UsernamesRedacted.Should().Be(0,
            because: "already-pseudonymized runtime username tokens must not inflate the export redaction count");
    }

    [Fact]
    public void SanitizeRuntimeLogLine_ColonDelimitersAndBundledShortAgentName_RedactedWithoutBreakingPowerShellFlags()
    {
        var line =
            "a365 cleanup --agent-name:AlphaBot -n:BetaBot -nGammaBot --tenant-id:example.org --auth-token:rawsecret | " +
            "pwsh -NoProfile -NonInteractive -Command \"Install-Module -Name 'Microsoft.Graph.Authentication'\"";

        var sanitized = LogRedactionService.SanitizeRuntimeLogLine(line);

        sanitized.Should().NotContain("AlphaBot",
            because: "colon-delimited --agent-name:X must be redacted in runtime log lines");
        sanitized.Should().NotContain("BetaBot",
            because: "colon-delimited -n:X must be redacted in runtime log lines");
        sanitized.Should().NotContain("GammaBot",
            because: "attached short option -nX must be redacted in runtime log lines");
        sanitized.Should().NotContain("example.org",
            because: "colon-delimited --tenant-id:example.org must be redacted in runtime log lines");
        sanitized.Should().NotContain("rawsecret",
            because: "colon-delimited --auth-token:secret must be redacted in runtime log lines");
        sanitized.Should().Contain("--auth-token:<redacted>",
            because: "secret CLI options must use the <redacted> placeholder");
        sanitized.Should().Contain("-NoProfile -NonInteractive",
            because: "case-sensitive lowercase -n matching must not corrupt PowerShell -NoProfile/-NonInteractive flags");
        sanitized.Should().Contain("-Name 'Microsoft.Graph.Authentication'",
            because: "case-sensitive lowercase -n matching must not corrupt PowerShell -Name parameters");
    }

    [Theory]
    [InlineData("https://login.microsoftonline.com/example.org/adminconsent?client_id=f54280f4-395e-4ea8-9e48-bf2d4952aa14")]
    [InlineData("https://login.microsoftonline.us/agency.example.gov/v2.0")]
    [InlineData("https://login.partner.microsoftonline.cn/contoso.cn/oauth2/v2.0/token")]
    [InlineData("https://sts.windows.net/example.org/")]
    public void AuthorityHosts_CustomVerifiedTenantDomain_RedactedInRuntimeAndExport(string url)
    {
        var runtime = LogRedactionService.SanitizeRuntimeLogLine($"[WRN]   {url}");
        var exported = _sut.Redact($"[WRN]   {url}", Source);

        runtime.Should().NotContain("example.org",
            because: "custom verified tenant domains on supported authority hosts must be redacted in runtime logs");
        runtime.Should().NotContain("agency.example.gov",
            because: "custom verified tenant domains on US Gov authority hosts must be redacted in runtime logs");
        runtime.Should().NotContain("contoso.cn",
            because: "custom verified tenant domains on China authority hosts must be redacted in runtime logs");
        runtime.Should().Contain("tid:",
            because: "authority-host tenant segments must be replaced with deterministic tid:<8-hex> pseudonyms");

        exported.RedactedContent.Should().NotContain("example.org",
            because: "custom verified tenant domains on supported authority hosts must also be redacted in logs export");
        exported.RedactedContent.Should().NotContain("agency.example.gov",
            because: "US Gov custom tenant domains must also be redacted in logs export");
        exported.RedactedContent.Should().NotContain("contoso.cn",
            because: "China cloud custom tenant domains must also be redacted in logs export");
        exported.IdsRedacted.Should().Be(1,
            because: "the custom tenant domain segment must be counted in the export summary");
    }

    [Theory]
    [InlineData("common")]
    [InlineData("organizations")]
    [InlineData("consumers")]
    public void AuthorityHosts_SharedTenantAliases_PreservedInRuntimeAndExport(string alias)
    {
        var url = $"https://login.microsoftonline.com/{alias}/oauth2/nativeclient";

        var runtime = LogRedactionService.SanitizeRuntimeLogLine(url);
        var exported = _sut.Redact(url, Source);

        runtime.Should().Contain($"/{alias}/",
            because: "shared multi-tenant authority aliases do not identify any customer tenant");
        exported.RedactedContent.Should().Contain($"/{alias}/",
            because: "shared multi-tenant authority aliases must remain readable in exported logs");
        exported.IdsRedacted.Should().Be(0,
            because: "preserved shared authority aliases must not be counted as redactions");
    }

    [Fact]
    public void EmailsAndUpns_B2BGuestApostropheAndUrlEncoded_RedactedInRuntimeAndExport()
    {
        const string b2bUpn = "alice_fabrikam.com#EXT#@contoso.onmicrosoft.com";
        const string apostropheEmail = "o'brien@contoso.com";
        const string encodedEmail = "alice%40contoso.com";
        const string plainEmail = "alice@contoso.com";

        var log =
            $"[DBG] B2B: {b2bUpn}\n" +
            $"[DBG] Quoted: '{apostropheEmail}'\n" +
            $"[DBG] Encoded: https://graph.microsoft.com/v1.0/users/{encodedEmail} | Plain: {plainEmail}";

        var runtime = LogRedactionService.SanitizeRuntimeLogLine(log);
        var exported = _sut.Redact(log, Source);

        runtime.Should().NotContain("alice_fabrikam.com",
            because: "the entire B2B #EXT# guest UPN local part must be redacted, not just the suffix");
        runtime.Should().NotContain("#EXT#",
            because: "no fragment of a B2B guest UPN may survive in runtime logs");
        runtime.Should().NotContain("o'brien@contoso.com",
            because: "UPNs containing apostrophes must be fully redacted");
        runtime.Should().Contain($"'{LogRedactionService.RedactUserIdentifier(apostropheEmail)}'",
            because: "surrounding quotes around an apostrophe email must remain intact");
        runtime.Should().NotContain(encodedEmail,
            because: "URL-encoded %40 emails must be redacted");
        runtime.Should().Contain($"/users/{LogRedactionService.RedactUserIdentifier(plainEmail)}",
            because: "URL-encoded and plain forms of the same email must map to the same deterministic pseudonym");

        exported.RedactedContent.Should().NotContain("alice_fabrikam.com",
            because: "logs export must redact B2B guest UPNs completely");
        exported.RedactedContent.Should().NotContain("o'brien@contoso.com",
            because: "logs export must redact emails with apostrophes");
        exported.RedactedContent.Should().NotContain(encodedEmail,
            because: "logs export must redact URL-encoded %40 emails");
        exported.EmailsRedacted.Should().Be(3,
            because: "alice%40contoso.com and alice@contoso.com normalize to one distinct email alongside B2B and o'brien");
    }

    [Fact]
    public void PathUsernames_SpacedProfileNames_RedactedCompletelyInRuntimeAndExport()
    {
        var log =
            @"[INF] Windows: C:\Users\Example User\AppData\Local\Microsoft.Agents.A365.DevTools.Cli\logs\a365.cleanup.log" + "\n" +
            "[INF] macOS:   /Users/John Doe/code/project/appsettings.json\n" +
            "[INF] Two:     /Users/alice and /Users/bob/project";

        var runtime = LogRedactionService.SanitizeRuntimeLogLine(log);
        var exported = _sut.Redact(log, @"C:\Users\Example User\AppData\Local\a365.cleanup.log");

        runtime.Should().NotContain("Example",
            because: "the first segment of a spaced Windows profile name must not survive");
        runtime.Should().NotContain(" User\\",
            because: "the trailing segment of a spaced Windows profile name must not leak after redaction");
        runtime.Should().Contain($@"C:\Users\{LogRedactionService.HashIdentifier("user", "Example User")}\AppData\Local\",
            because: "the entire spaced Windows profile directory segment must be replaced atomically");
        runtime.Should().NotContain("John",
            because: "the first segment of a spaced macOS profile name must not survive");
        runtime.Should().NotContain(" Doe/",
            because: "the trailing segment of a spaced macOS profile name must not leak");
        runtime.Should().Contain("/Users/user:",
            because: "separate paths on one line must both be pseudonymized without swallowing intermediate prose");
        runtime.Should().Contain(" and /Users/",
            because: "prose between two separate user paths on one line must remain intact");

        exported.RedactedContent.Should().NotContain("Example User",
            because: "logs export must redact spaced profile names in both header and body (Rule 5)");
        exported.RedactedContent.Should().NotContain(" User\\",
            because: "spaced Windows profile suffixes must not leak in exported logs");
        exported.RedactedContent.Should().NotContain("John Doe",
            because: "spaced macOS profile names must be fully redacted in exported logs");
        exported.RedactedContent.Should().Contain(@"C:\Users\<username-1>\AppData\Local\",
            because: "same spaced Windows profile in body and header must share one alias");
    }

    [Fact]
    public void Redact_MixedPreUpgradeAndPostUpgradeCleanupLog_ScrubsAllHistoricalIdentifiers()
    {
        var mixedLog =
            "============================================================\n" +
            "Command : a365 cleanup --agent-name LegacyFinanceBot --tenant-id example.org\n" +
            "============================================================\n" +
            "[2026-10-01 10:00:00.000] [INF]   Would delete blueprint application: LegacyFinanceBot Blueprint (48e7c63c-15f8-42ff-9df9-7adb43889e34)\n" +
            "[2026-10-01 10:00:01.000] [INF]   Name: LegacyFinanceBot Blueprint\n" +
            "[2026-10-01 10:00:02.000] [INF]   Instance: LegacyFinanceBot Identity (SP: 06f722e1-3d94-471e-8758-d965ef268d5d)\n" +
            "[2026-10-01 10:00:03.000] [INF] Deleting agent identity SP 06f722e1-3d94-471e-8758-d965ef268d5d for instance LegacyFinanceBot Identity...\n" +
            "[2026-10-01 10:00:04.000] [INF]     Azure Messaging Endpoint: legacy-finance-bot\n" +
            "[2026-10-01 10:00:05.000] [WRN] Blueprint 'LegacyFinanceBot Blueprint' not found in Entra.\n" +
            "[2026-10-01 10:00:06.000] [INF] Deleting federated credential: legacy-finance-fic\n" +
            "[2026-12-29 12:00:00.000] [INF]   Name: agent:a1b2c3d4\n" +
            "[2026-12-29 12:00:01.000] [INF] Authentication context: API calls will use user upn:1234abcd in tenant tid:89abcdef\n";

        var result = _sut.Redact(mixedLog, Source);

        result.RedactedContent.Should().NotContain("LegacyFinanceBot",
            because: "a365 logs export must scrub pre-upgrade historical cleanup agent names across banners and preview lines");
        result.RedactedContent.Should().NotContain("example.org",
            because: "a365 logs export must scrub custom verified tenant domains in historical command banners");
        result.RedactedContent.Should().NotContain("legacy-finance-bot",
            because: "a365 logs export must scrub historical bot names from cleanup previews");
        result.RedactedContent.Should().NotContain("legacy-finance-fic",
            because: "a365 logs export must scrub historical federated credential names from cleanup logs");
        result.RedactedContent.Should().NotContain("48e7c63c-15f8-42ff-9df9-7adb43889e34",
            because: "historical blueprint GUIDs must remain redacted");
        result.RedactedContent.Should().Contain("agent:a1b2c3d4",
            because: "post-upgrade pseudonymized lines must pass through idempotently");
        result.RedactedContent.Should().Contain("upn:1234abcd",
            because: "post-upgrade user pseudonyms must pass through idempotently");
        result.RedactedContent.Should().Contain("tid:89abcdef",
            because: "post-upgrade tenant pseudonyms must pass through idempotently");
    }

    [Fact]
    public void DiagnosticCorrelationIds_RealServerAndAuthFormats_PreservedInRuntimeAndExport()
    {
        const string serverCorrId = "11111111-2222-3333-4444-555555555555";
        const string telemetryCorrId = "22222222-3333-4444-5555-666666666666";
        const string traceIdWithSpace = "33333333-4444-5555-6666-777777777777";
        const string corrIdWithSpace = "44444444-5555-6666-7777-888888888888";
        const string tenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520";

        var log =
            $"[ERR] Server correlation ID (x-ms-correlation-id): {serverCorrId}\n" +
            $"[DBG] Telemetry server correlation ID: {telemetryCorrId}\n" +
            $"[ERR] AADSTS error. Trace ID: {traceIdWithSpace} Correlation ID: {corrIdWithSpace}\n" +
            $"[INF] Tenant: {tenantId}";

        var runtime = LogRedactionService.SanitizeRuntimeLogLine(log);
        var exported = _sut.Redact(log, Source);

        foreach (var diagnosticId in new[] { serverCorrId, telemetryCorrId, traceIdWithSpace, corrIdWithSpace })
        {
            runtime.Should().Contain(diagnosticId,
                because: "real server/auth correlation and trace IDs must be preserved in runtime logs for incident investigation");
            exported.RedactedContent.Should().Contain(diagnosticId,
                because: "real server/auth correlation and trace IDs must be preserved in exported logs for support escalation");
        }

        runtime.Should().NotContain(tenantId,
            because: "tenant IDs must still be redacted alongside preserved diagnostic correlation IDs");
        exported.RedactedContent.Should().NotContain(tenantId,
            because: "tenant IDs must still be redacted in exported logs");
        exported.IdsRedacted.Should().Be(1,
            because: "only the tenant ID (not the four diagnostic IDs) should be counted as a redacted ID");
    }

    [Fact]
    public void SanitizeRuntimeLogLine_BundledShortOptionsAndTrailingBannerPunctuation_NoLeakAndNoDoubleHashing()
    {
        var expectedAlias = LogRedactionService.RedactAgentName("DemoAgent");
        var bundled = LogRedactionService.SanitizeRuntimeLogLine("a365 cleanup -vnDemoAgent -vn OtherAgent -yn:ThirdAgent");

        bundled.Should().NotContain("DemoAgent",
            because: "attached bundled short options (-vnDemoAgent) must be pseudonymized");
        bundled.Should().NotContain("OtherAgent",
            because: "separated bundled short options (-vn OtherAgent) must be pseudonymized");
        bundled.Should().NotContain("ThirdAgent",
            because: "colon-delimited bundled short options (-yn:ThirdAgent) must be pseudonymized");
        bundled.Should().Contain($"-vn{expectedAlias}",
            because: "bundled -vn prefix must remain visible alongside the deterministic agent pseudonym");

        var bannerLine = $"Running \"a365 setup all --agent-name {expectedAlias}\"...";
        var secondPass = LogRedactionService.SanitizeRuntimeLogLine(bannerLine);
        secondPass.Should().Be(bannerLine,
            because: "trailing quote and ellipsis punctuation must not be swallowed into an already-pseudonymized token or trigger double-hashing");
    }

    [Fact]
    public void PathUsernames_ApostrophesAndParenthesesInProfileNames_RedactedCompletelyInRuntimeAndExport()
    {
        const string winPath = @"C:\Users\Example O'Brien\AppData\Local\a365.cleanup.log";
        const string winParenPath = @"C:\Users\Jane (Contractor)\AppData\Local\a365.setup.log";
        const string unixPath = "/home/o'brien/project/appsettings.json";

        var log = $"[INF] A: {winPath}\n[INF] B: {winParenPath}\n[INF] C: {unixPath}";
        var runtime = LogRedactionService.SanitizeRuntimeLogLine(log);
        var exported = _sut.Redact(log, winPath);

        runtime.Should().NotContain("O'Brien",
            because: "apostrophes in Windows profile names must not split the match and leak 'Brien");
        runtime.Should().NotContain("Brien",
            because: "no suffix of an apostrophe profile name may survive in runtime logs");
        runtime.Should().NotContain("Contractor",
            because: "parentheses in Windows profile names must be redacted completely");
        runtime.Should().NotContain("o'brien",
            because: "apostrophes in Unix /home/ profile names must be redacted completely");
        runtime.Should().Contain($@"C:\Users\{LogRedactionService.HashIdentifier("user", "Example O'Brien")}\AppData\Local\",
            because: "the complete profile segment including space and apostrophe must be hashed atomically");

        exported.RedactedContent.Should().NotContain("O'Brien",
            because: "exported logs and # Original: headers must not leak apostrophe profile names (Rule 5)");
        exported.RedactedContent.Should().NotContain("Brien",
            because: "no part of an apostrophe profile name may survive in exported logs");
        exported.RedactedContent.Should().NotContain("Contractor",
            because: "parenthesized profile names must be redacted completely in exported logs");
        exported.RedactedContent.Should().NotContain("o'brien",
            because: "Unix apostrophe profile names must be redacted in exported logs");
        exported.UsernamesRedacted.Should().Be(3,
            because: "three distinct profile names (with header reusing the Windows path alias) must be counted accurately");
    }

    [Fact]
    public void Redact_PreUpgradeLogWithMultiwordBannersParenthesesFoundBlueprintCompactTenantAndDescription_FullyScrubbed()
    {
        var historicalLog =
            "Command : a365 cleanup --agent-name Payroll Assistant (West) --tenant-id example.org\n" +
            "[INF] Running \"a365 setup all --agent-name Payroll Assistant (West)\"...\n" +
            "[DBG] Found blueprint: Payroll Assistant (West) Blueprint (ObjectId: 48e7c63c-15f8-42ff-9df9-7adb43889e34, AppId: 11111111-2222-3333-4444-555555555555)\n" +
            "[DBG]   TenantId:        example.org\n" +
            "[DBG] Body: {\"displayName\":\"Payroll Assistant (West)\",\"description\":\"Confidential Payroll Agent\"}\n" +
            "[INF]   Will delete blueprint application: Payroll Assistant (West) Blueprint (48e7c63c-15f8-42ff-9df9-7adb43889e34)\n" +
            "[INF]   Instance: Payroll Assistant (West) Identity (SP: 06f722e1-3d94-471e-8758-d965ef268d5d)\n" +
            "[INF] Deleting linked agent identity SP 06f722e1-3d94-471e-8758-d965ef268d5d (Payroll Assistant (West) Identity)...\n";

        var result = _sut.Redact(historicalLog, Source);

        result.RedactedContent.Should().NotContain("Payroll",
            because: "unquoted multiword banner values, Found blueprint, and parenthesized cleanup names must all be scrubbed on export");
        result.RedactedContent.Should().NotContain("West",
            because: "parentheses inside agent names must not prematurely terminate cleanup preview/instance redaction");
        result.RedactedContent.Should().NotContain("Confidential",
            because: "registration JSON description fields carrying agent names/descriptions must be redacted on export");
        result.RedactedContent.Should().NotContain("example.org",
            because: "compact TenantId: labels and command banners must redact custom verified tenant domains on export");
    }

    [Fact]
    public void Redact_LineByLineTimeoutIsolation_ReplacesOnlyTimedOutLineAndAddsHeaderWarning()
    {
        var log =
            "[INF] Line 1 user: alice@contoso.com\n" +
            "[INF] Line 2 trigger-timeout bob@contoso.com\n" +
            "[INF] Line 3 user: carol@contoso.com\n";

        var result = _sut.RedactCore(log, Source, line =>
        {
            if (line.Contains("trigger-timeout", StringComparison.Ordinal))
                throw new System.Text.RegularExpressions.RegexMatchTimeoutException(line, "pattern", TimeSpan.FromMilliseconds(1));
        });

        result.RedactedContent.Should().Contain("# WARNING: 1 line(s) replaced with <redaction-timeout> due to redaction timeout",
            because: "operators must be warned in the export header when any line hits a regex timeout");
        result.RedactedContent.Should().Contain("[INF] Line 1 user: <email-1>",
            because: "lines before a timed-out line must still be redacted and preserved");
        result.RedactedContent.Should().Contain(LogRedactionService.RedactionTimeoutPlaceholder,
            because: "the pathological line must be replaced with the safe timeout marker rather than raw text");
        result.RedactedContent.Should().Contain("[INF] Line 3 user: <email-2>",
            because: "lines after a timed-out line must still be redacted and preserved instead of discarding the whole file");
        result.RedactedContent.Should().NotContain("bob@contoso.com",
            because: "raw sensitive data from the timed-out line must never leak into exported output");
    }

    [Fact]
    public void PathUsernames_TerminalSpacedProfilePathsWithoutTrailingSeparator_RedactedWithoutSwallowingProse()
    {
        var log =
            "[INF] WinEOL: C:\\Users\\Example User\n" +
            "[INF] MacEOL: /Users/John Doe\n" +
            "[INF] LinuxEOL: /home/John Doe\n" +
            "[INF] Quoted: \"C:\\Users\\Example User\" and '/Users/John Doe'\n" +
            "[INF] Delimited: (C:\\Users\\Example User), dir=/home/John Doe, ok\n" +
            "[INF] Apostrophe: C:\\Users\\Example O'Brien\n" +
            "[INF] Prose: Directory C:\\Users\\alice does not exist\n" +
            "[INF] Pair: /Users/alice and /Users/bob/project";

        var runtime = LogRedactionService.SanitizeRuntimeLogLine(log);
        var exported = _sut.Redact(log, @"C:\Users\Example User");

        runtime.Should().NotContain("Example",
            because: "terminal Windows profile paths without trailing backslash must redact the entire spaced name");
        runtime.Should().NotContain(" User",
            because: "the trailing word of a terminal spaced Windows profile path must not leak");
        runtime.Should().NotContain("John",
            because: "terminal macOS and Linux profile paths without trailing slash must redact the entire spaced name");
        runtime.Should().NotContain(" Doe",
            because: "the trailing word of a terminal spaced Unix profile path must not leak");
        runtime.Should().NotContain("O'Brien",
            because: "terminal spaced profile names with apostrophes must be redacted completely");
        runtime.Should().Contain(" does not exist",
            because: "terminal path redaction must not swallow surrounding log prose after a single-word profile path");
        runtime.Should().Contain(" and /Users/",
            because: "prose between two user paths on the same line must remain intact");
        runtime.Should().Contain($@"WinEOL: C:\Users\{LogRedactionService.HashIdentifier("user", "Example User")}",
            because: "terminal spaced Windows profile paths must hash to the same deterministic pseudonym as paths with trailing separators");
        runtime.Should().Contain($"/home/{LogRedactionService.HashIdentifier("user", "John Doe")}",
            because: "terminal /home/John Doe must produce the deterministic user pseudonym for John Doe");

        exported.RedactedContent.Should().NotContain("Example",
            because: "logs export must redact terminal spaced Windows profile names in both header and body");
        exported.RedactedContent.Should().NotContain(" User",
            because: "logs export must not leak trailing words of terminal spaced Windows profile names");
        exported.RedactedContent.Should().NotContain("John",
            because: "logs export must redact terminal spaced /Users/ and /home/ profile names completely");
        exported.RedactedContent.Should().NotContain(" Doe",
            because: "logs export must not leak trailing words of terminal spaced Unix profile names");
        exported.RedactedContent.Should().NotContain("O'Brien",
            because: "logs export must redact terminal spaced apostrophe profile names completely");
        exported.RedactedContent.Should().Contain(" does not exist",
            because: "logs export must preserve surrounding log prose after terminal profile paths");
    }

    [Fact]
    public void DisplayNames_WithInternalApostrophes_RedactedCompletelyInRuntimeAndExport()
    {
        const string name = "O'Brien Payroll Blueprint";
        var expectedPseudonym = LogRedactionService.RedactAgentName(name);
        var log =
            $"[WRN] Multiple blueprints were found with display name '{name}'.\n" +
            $"[WRN] Multiple blueprints were found with display name '{name}', but none matched the stored object ID '48e7c63c-15f8-42ff-9df9-7adb43889e34'.\n" +
            $"[WRN] Blueprint '{name}' not found in Entra.\n";

        var runtime = LogRedactionService.SanitizeRuntimeLogLine(log);
        var exported = _sut.Redact(log, Source);

        runtime.Should().NotContain("O'Brien",
            because: "internal apostrophes must not truncate quoted display-name redaction in runtime logs");
        runtime.Should().NotContain("Brien",
            because: "no portion of an apostrophe display name may leak in runtime logs");
        runtime.Should().NotContain("Payroll",
            because: "the remainder of an apostrophe display name must not survive after the apostrophe");
        runtime.Should().Contain($"with display name '{expectedPseudonym}'.",
            because: "the entire apostrophe display name must hash to one deterministic pseudonym");
        runtime.Should().Contain($"with display name '{expectedPseudonym}', but none matched",
            because: "the duplicate-blueprint error with stored object ID must redact the full apostrophe name");
        runtime.Should().Contain($"Blueprint '{expectedPseudonym}' not found in Entra.",
            because: "Blueprint '...' not found in Entra must redact the full apostrophe name in runtime logs");

        exported.RedactedContent.Should().NotContain("O'Brien",
            because: "logs export must redact quoted display names containing internal apostrophes");
        exported.RedactedContent.Should().NotContain("Brien",
            because: "no portion of an apostrophe display name may leak in exported logs");
        exported.RedactedContent.Should().NotContain("Payroll",
            because: "logs export must not truncate display names at internal apostrophes");
        exported.RedactedContent.Should().Contain("with display name '<agent-1>'.",
            because: "all three occurrences of the same apostrophe display name must map to one consistent export alias");
        exported.RedactedContent.Should().Contain("Blueprint '<agent-1>' not found in Entra.",
            because: "Blueprint not-found lines must share the same alias as display-name phrases on export");
    }

    [Fact]
    public void Redact_HistoricalBlueprintCreatedAndSetupSummaryRows_ScrubsAllRenderedFormats()
    {
        var historicalLog =
            "[2026-10-01 10:00:00.000] [DBG] Blueprint created: ConfidentialBoardBot Blueprint (Object ID: 48e7c63c-15f8-42ff-9df9-7adb43889e34, App ID: 11111111-2222-3333-4444-555555555555)\n" +
            "[2026-10-01 10:00:01.000] [INF]   2. Blueprint                    created   'ConfidentialBoardBot Blueprint' (ID: 48e7c63c-15f8-42ff-9df9-7adb43889e34)\n" +
            "[2026-10-01 10:00:02.000] [INF]   2. Blueprint                    reused   'ConfidentialBoardBot Blueprint' (ID: 48e7c63c-15f8-42ff-9df9-7adb43889e34)\n" +
            "[2026-10-01 10:00:03.000] [WRN]   3. Blueprint                    created (service principal failed -- see warnings)   'O'Brien Payroll Blueprint' (ID: 48e7c63c-15f8-42ff-9df9-7adb43889e34)\n" +
            "[2026-10-01 10:00:04.000] [INF]   5. Agent identity               created    'ConfidentialBoardBot Identity' (ID: 06f722e1-3d94-471e-8758-d965ef268d5d)\n" +
            "[2026-10-01 10:00:05.000] [INF]   5. Agent identity               reused     'ConfidentialBoardBot Identity' (ID: 06f722e1-3d94-471e-8758-d965ef268d5d)\n" +
            "[2026-10-01 10:00:06.000] [INF]   6. Agent Registration           registered   'ConfidentialBoardBot Agent' (ID: 77777777-8888-9999-aaaa-bbbbbbbbbbbb)\n" +
            "[2026-10-01 10:00:07.000] [INF]   6. Agent Registration           reused       'ConfidentialBoardBot Agent' (ID: 77777777-8888-9999-aaaa-bbbbbbbbbbbb)\n" +
            "[2026-10-01 10:00:08.000] [INF]     Agent Registration            registered  'ConfidentialBoardBot RegOnly'\n" +
            "[2026-10-01 10:00:09.000] [INF]     Agent Registration            reused      'ConfidentialBoardBot RegOnly'\n";

        var result = _sut.Redact(historicalLog, Source);

        result.RedactedContent.Should().NotContain("ConfidentialBoardBot",
            because: "historical Blueprint created and DisplaySetupSummary rows (including registration-only) must be scrubbed by logs export");
        result.RedactedContent.Should().NotContain("O'Brien",
            because: "setup summary rows with SP-warning text and internal apostrophes must be scrubbed completely");
        result.RedactedContent.Should().NotContain("Payroll",
            because: "no portion of a blueprint name in a setup summary row may survive export");
        result.RedactedContent.Should().NotContain("48e7c63c-15f8-42ff-9df9-7adb43889e34",
            because: "blueprint GUIDs on historical setup summary rows must remain redacted");
        result.RedactedContent.Should().Contain("Blueprint created: <agent-1> (Object ID: <id-1>, App ID: <id-2>)",
            because: "Blueprint created lines must replace the name before (Object ID: with a consistent agent alias");
        result.RedactedContent.Should().Contain("2. Blueprint                    created   '<agent-1>' (ID: <id-1>)",
            because: "Blueprint created and setup summary Blueprint rows for the same name must share one alias");
        result.RedactedContent.Should().Contain("Agent Registration            registered  '<agent-5>'",
            because: "registration-only summary rows without a step number or (ID: ...) suffix must still be scrubbed");
    }

    [Fact]
    public void GenericSecretKeyValue_FormBodiesColonAndFieldAssignments_RedactedInRuntimeAndExport()
    {
        const string formSecret = "MyFormSecret!123%2Bxyz";
        const string colonSecret = "MyColonSecret456";
        const string passwordValue = "MyPassword789#";
        const string fieldSecret = "MyFieldSecret999!";

        var log =
            $"[DBG] Body: grant_type=client_credentials&client_secret={formSecret}&scope=https://graph.microsoft.com/.default\n" +
            $"[DBG] Config: clientSecret: {colonSecret}, userPassword: {passwordValue}\n" +
            $"[INF] Added/Updated field agentBlueprintClientSecret = {fieldSecret}\n" +
            "[DBG]   Blueprint client secret: [displayed to terminal]\n" +
            "[WRN] Failed to decrypt secret: Keyset does not exist\n";

        var runtime = LogRedactionService.SanitizeRuntimeLogLine(log);
        var exported = _sut.Redact(log, Source);

        foreach (var rawSecret in new[] { formSecret, colonSecret, passwordValue, fieldSecret })
        {
            runtime.Should().NotContain(rawSecret,
                because: "form-encoded secrets, colon key-value secrets/passwords, and SetInstanceField assignments must be redacted in runtime logs");
            exported.RedactedContent.Should().NotContain(rawSecret,
                because: "form-encoded secrets, colon key-value secrets/passwords, and SetInstanceField assignments must be redacted in exported logs");
        }

        runtime.Should().Contain("client_secret=<REDACTED>&scope=",
            because: "form body redaction must replace only the secret value while preserving adjacent query parameters");
        runtime.Should().Contain("clientSecret: <REDACTED>, userPassword: <REDACTED>",
            because: "colon-delimited secret and password fields must be replaced with <REDACTED>");
        runtime.Should().Contain("Added/Updated field agentBlueprintClientSecret = <REDACTED>",
            because: "historical or raw SetInstanceField secret lines must be redacted with <REDACTED>");
        runtime.Should().Contain("Blueprint client secret: [displayed to terminal]",
            because: "safe terminal display status placeholders must remain readable");
        runtime.Should().Contain("Failed to decrypt secret: Keyset does not exist",
            because: "error prose after 'decrypt secret:' must not be falsely redacted");
        exported.TokensRedacted.Should().Be(4,
            because: "all four distinct generic secret/password values must be counted as redacted secrets on export");
    }

    [Theory]
    [InlineData("@")]
    [InlineData("%40")]
    public void Pathological50KbDottedEmailInput_StaysLinearTimeWithoutTimeoutInRuntimeAndExport(string atToken)
    {
        const string realEmail = "alice@contoso.com";
        const string tenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520";
        var pathological = "x" + atToken + string.Concat(Enumerable.Repeat("a.", 25_000)) + "a";
        var line = $"[INF] User {realEmail} payload={pathological} tenant={tenantId}";

        var swRuntime = Stopwatch.StartNew();
        var runtime = LogRedactionService.SanitizeRuntimeLogLine(line);
        swRuntime.Stop();

        var swExport = Stopwatch.StartNew();
        var exported = _sut.Redact(line, Source);
        swExport.Stop();

        swRuntime.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1.5),
            because: "bounded email and domain label quantifiers must process a 50KB dotted run in linear time without approaching the 2s regex timeout");
        swExport.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1.5),
            because: "logs export must process a 50KB dotted run in linear time without timing out");
        runtime.Should().NotContain(LogRedactionService.RedactionTimeoutPlaceholder,
            because: "a 50KB dotted run must not time out and drop the line in runtime sanitization");
        runtime.Should().NotContain(realEmail,
            because: "real emails on the same line as a 50KB dotted run must still be redacted");
        runtime.Should().NotContain(tenantId,
            because: "GUIDs on the same line as a 50KB dotted run must still be redacted");
        exported.RedactedContent.Should().NotContain(LogRedactionService.RedactionTimeoutPlaceholder,
            because: "a 50KB dotted run must not time out and drop the line during logs export");
        exported.RedactedContent.Should().NotContain(realEmail,
            because: "real emails on the same line as a 50KB dotted run must still be redacted on export");
        exported.RedactedContent.Should().NotContain(tenantId,
            because: "GUIDs on the same line as a 50KB dotted run must still be redacted on export");
    }

    [Fact]
    public void PerStepTimeoutIsolation_ReplacesOnlyTimedOutTokenWithPatternPlaceholderAndPreservesLine()
    {
        const string tenantId = "bc51ddf2-9c8b-45e7-8e08-c7ac238f6520";
        var line = $"[INF] User alice@contoso.com hit evil-email-token in tenant {tenantId}";

        static void ThrowOnEvilEmailToken(string stepName, string value)
        {
            if (stepName == "email" && value.Contains("evil-email-token", StringComparison.Ordinal))
                throw new RegexMatchTimeoutException(value, "email", TimeSpan.FromMilliseconds(1));
        }

        var runtime = LogRedactionService.SanitizeRuntimeLogLineCore(line, ThrowOnEvilEmailToken);
        var exported = _sut.RedactCore(line, Source, lineHook: null, stepHook: ThrowOnEvilEmailToken);

        runtime.Should().Contain("<redaction-timeout:email>",
            because: "a single-token step timeout must replace only the pathological token with a pattern-specific placeholder");
        runtime.Should().NotContain("evil-email-token",
            because: "a timed-out token must fail closed and never leak raw text");
        runtime.Should().NotContain("alice@contoso.com",
            because: "other emails on the same line must still be redacted when one token times out");
        runtime.Should().NotContain(tenantId,
            because: "subsequent redaction steps must still run on the rest of the line");
        runtime.Should().Contain($"[INF] User {LogRedactionService.RedactUserIdentifier("alice@contoso.com")} hit <redaction-timeout:email> in tenant {LogRedactionService.RedactTenantId(tenantId)}",
            because: "surrounding log prose and unaffected identifiers on the same line must be preserved");

        exported.RedactedContent.Should().Contain("# WARNING: 1 token(s) replaced with <redaction-timeout:*> due to redaction timeout",
            because: "export headers must warn operators when any token timed out");
        exported.RedactedContent.Should().Contain("[INF] User <email-1> hit <redaction-timeout:email> in tenant <id-1>",
            because: "logs export must isolate single-token regex timeouts without discarding the whole line");
        exported.RedactedContent.Should().NotContain("evil-email-token",
            because: "timed-out tokens must fail closed in exported logs");
    }

    [Fact]
    public void AttachedOptionsWithApostrophes_QuotedAndUnquoted_RedactedCompletelyInRuntimeAndExport()
    {
        var log =
            "[INF] a365 cleanup -nO'Brien\n" +
            "[INF] a365 cleanup -vnO'Brien\n" +
            "[INF] a365 cleanup -n\"O'Brien\"\n" +
            "[INF] a365 cleanup --agent-name=O'Brien\n";

        var expectedPseudonym = LogRedactionService.RedactAgentName("O'Brien");
        var runtime = LogRedactionService.SanitizeRuntimeLogLine(log);
        var exported = _sut.Redact(log, Source);

        runtime.Should().NotContain("O'Brien",
            because: "both quoted and unquoted apostrophe-containing attached options must redact completely");
        runtime.Should().NotContain("'Brien",
            because: "internal apostrophes in unquoted -nO'Brien and -vnO'Brien must not leave a trailing 'Brien suffix");
        runtime.Should().Contain($"-n{expectedPseudonym}",
            because: "unquoted -nO'Brien must produce the same deterministic pseudonym as quoted -n\"O'Brien\"");
        runtime.Should().Contain($"-vn{expectedPseudonym}",
            because: "unquoted -vnO'Brien must produce the same deterministic pseudonym");
        runtime.Should().Contain($"-n\"{expectedPseudonym}\"",
            because: "quoted -n\"O'Brien\" must preserve double quotes around the pseudonym");

        exported.RedactedContent.Should().NotContain("Brien",
            because: "logs export must scrub both quoted and unquoted apostrophe-containing attached options completely");
        exported.RedactedContent.Should().Contain("-n<agent-1>",
            because: "all occurrences of O'Brien across quoted and unquoted option forms must share one alias");
        exported.RedactedContent.Should().Contain("-vn<agent-1>",
            because: "bundled -vnO'Brien must map to the same alias");
        exported.RedactedContent.Should().Contain("-n\"<agent-1>\"",
            because: "quoted -n\"O'Brien\" must map to the same alias");
    }

    [Fact]
    public void Redact_HistoricalBulletDisplayNameAndPublishManifestNameLines_ScrubsNamesWhilePreservingDiagnostics()
    {
        var historicalLog =
            "[2026-10-01 10:00:00.000] [INF]   - Display Name: SecretAgent\n" +
            "[2026-10-01 10:00:01.000] [INF]     - Display Name: SecretAgent\n" +
            "[2026-10-01 10:00:02.000] [INF] Updated manifest name to: PrivatePayrollBot\n" +
            "[2026-10-01 10:00:03.000] [INF]   name.short           - 30 chars max, currently: \"PrivatePayrollBot\"\n" +
            "[2026-10-01 10:00:04.000] [WRN]   name.short           - EXCEEDS 30 chars (34), currently: \"VeryLongPrivatePayrollBotAgentName\" -- shorten before packaging\n" +
            "[2026-10-01 10:00:05.000] [DBG] Compact manifest: {\"name\":{\"short\":\"PrivatePayrollBot\",\"full\":\"PrivatePayrollBot Full\"},\"description\":{\"short\":\"Keep short prose\",\"full\":\"Keep full prose\"}}\n" +
            "[2026-10-01 10:00:06.000] [INF] Unrelated mode \"short\": \"ok\", \"full\": \"yes\"\n";

        var exported = _sut.Redact(historicalLog, Source);

        exported.RedactedContent.Should().NotContain("SecretAgent",
            because: "historical bullet-prefixed '- Display Name:' lines from create-instance logs must be scrubbed on export");
        exported.RedactedContent.Should().Contain("[INF]   - Display Name: <agent-1>",
            because: "the bullet prefix and label must be preserved around the redacted agent alias");
        exported.RedactedContent.Should().NotContain("PrivatePayrollBot",
            because: "historical Updated manifest name to, name.short currently, and manifest name.short/full JSON values must all be scrubbed on export");
        exported.RedactedContent.Should().NotContain("VeryLongPrivatePayrollBotAgentName",
            because: "over-length name.short warnings must scrub the raw display name");
        exported.RedactedContent.Should().Contain("Updated manifest name to: <agent-2>",
            because: "Updated manifest name to lines must replace the display name with an agent alias");
        exported.RedactedContent.Should().Contain("currently: \"<agent-2>\"",
            because: "name.short currently lines for the same display name must share the same alias");
        exported.RedactedContent.Should().Contain("currently: \"<agent-3>\" -- shorten before packaging",
            because: "over-length name.short warnings must preserve the trailing '-- shorten before packaging' diagnostic suffix");
        exported.RedactedContent.Should().Contain("\"description\":{\"short\":\"Keep short prose\",\"full\":\"Keep full prose\"}",
            because: "manifest name redaction must not mangle description.short or description.full");
        exported.RedactedContent.Should().Contain("Unrelated mode \"short\": \"ok\", \"full\": \"yes\"",
            because: "unrelated prose containing 'short' or 'full' keys must remain untouched");
    }

    [Fact]
    public void Redact_HistoricalSearchCredentialDryRunAndUserExistsLines_ScrubsNamesWhilePreservingStructure()
    {
        var historicalLog =
            "[2026-10-01 10:00:00.000] [DBG] Searching for existing blueprint by display name: ConfidentialBoardBot Blueprint...\n" +
            "[2026-10-01 10:00:01.000] [INF]   Credential Name: payroll-bot-fic\n" +
            "[2026-10-01 10:00:02.000] [INF] Federated Identity Credential already exists (name: payroll-bot-fic)\n" +
            "[2026-10-01 10:00:03.000] [INF]   2. Blueprint                    create (multi-tenant): ConfidentialBoardBot Blueprint\n" +
            "[2026-10-01 10:00:04.000] [INF]   3. Blueprint                    create (single-tenant): O'Brien (West) Blueprint\n" +
            "[2026-10-01 10:00:05.000] [INF]   2. Blueprint                    reuse: ConfidentialBoardBot Blueprint (ID: 48e7c63c-15f8-42ff-9df9-7adb43889e34)\n" +
            "[2026-10-01 10:00:06.000] [INF]   3. Blueprint                    create (multi-tenant)\n" +
            "[2026-10-01 10:00:07.000] [INF]   5. Agent identity               create: ConfidentialBoardBot Identity\n" +
            "[2026-10-01 10:00:08.000] [INF]   5. Agent identity               reuse: ConfidentialBoardBot Identity (ID: 06f722e1-3d94-471e-8758-d965ef268d5d)\n" +
            "[2026-10-01 10:00:09.000] [INF]   6. Agent Registration           register: ConfidentialBoardBot Agent\n" +
            "[2026-10-01 10:00:10.000] [INF]   6. Agent Registration           reuse: ConfidentialBoardBot Agent (ID: 77777777-8888-9999-aaaa-bbbbbbbbbbbb)\n" +
            "[2026-10-01 10:00:11.000] [INF] User already exists: Payroll Bot User (payrollbot@contoso.onmicrosoft.com)\n" +
            "[2026-10-01 10:00:12.000] [INF] User already exists: Payroll Bot (West) (payrollbot@contoso.onmicrosoft.com)\n";

        var exported = _sut.Redact(historicalLog, Source);

        exported.RedactedContent.Should().NotContain("ConfidentialBoardBot",
            because: "historical blueprint search and dry-run plan rows must be scrubbed by logs export");
        exported.RedactedContent.Should().NotContain("O'Brien",
            because: "single-tenant dry-run blueprint names with apostrophes and parentheses must be scrubbed completely");
        exported.RedactedContent.Should().NotContain("payroll-bot-fic",
            because: "both Credential Name and Federated Identity Credential already exists lines must scrub credential names");
        exported.RedactedContent.Should().NotContain("Payroll Bot",
            because: "historical User already exists display names must be scrubbed on export");
        exported.RedactedContent.Should().NotContain("payrollbot@contoso.onmicrosoft.com",
            because: "UPNs in User already exists lines must remain redacted");

        exported.RedactedContent.Should().Contain("Searching for existing blueprint by display name: <agent-1>...",
            because: "Searching for existing blueprint by display name must preserve trailing ellipsis outside the redacted alias");
        exported.RedactedContent.Should().Contain("Credential Name: <agent-2>",
            because: "Credential Name lines must preserve the label and replace the credential name");
        exported.RedactedContent.Should().Contain("Federated Identity Credential already exists (name: <agent-2>)",
            because: "Federated Identity Credential already exists lines must preserve '(name: ...)' and share the alias with Credential Name");
        exported.RedactedContent.Should().Contain("2. Blueprint                    create (multi-tenant): <agent-1>",
            because: "dry-run Blueprint create rows must preserve the '(multi-tenant)' audience label and share the blueprint alias");
        exported.RedactedContent.Should().Contain("3. Blueprint                    create (single-tenant): <agent-3>",
            because: "dry-run Blueprint create rows must preserve the '(single-tenant)' audience label");
        exported.RedactedContent.Should().Contain("2. Blueprint                    reuse: <agent-1> (ID: <id-1>)",
            because: "dry-run Blueprint reuse rows must preserve the '(ID: ...)' suffix");
        exported.RedactedContent.Should().Contain("3. Blueprint                    create (multi-tenant)\n",
            because: "dry-run Blueprint create rows without a display name must remain intact");
        exported.RedactedContent.Should().Contain("5. Agent identity               create: <agent-4>",
            because: "dry-run Agent identity create rows must redact the display name");
        exported.RedactedContent.Should().Contain("5. Agent identity               reuse: <agent-4> (ID: <id-2>)",
            because: "dry-run Agent identity reuse rows must preserve the redacted ID suffix");
        exported.RedactedContent.Should().Contain("6. Agent Registration           register: <agent-5>",
            because: "dry-run Agent Registration register rows must redact the display name");
        exported.RedactedContent.Should().Contain("6. Agent Registration           reuse: <agent-5> (ID: <id-3>)",
            because: "dry-run Agent Registration reuse rows must preserve the redacted ID suffix");
        exported.RedactedContent.Should().Contain("User already exists: <agent-6> (<email-1>)",
            because: "User already exists lines must redact the display name while preserving the redacted UPN in parentheses");
        exported.RedactedContent.Should().Contain("User already exists: <agent-7> (<email-1>)",
            because: "User already exists display names containing parentheses must still separate the name from the trailing UPN");
    }

    [Fact]
    public void ManifestNameJson_WithBracesAndEscapedQuotesInValues_RedactsCompactAndMultilineInRuntimeAndExport()
    {
        var compact =
            "{\"name\":{\"short\":\"Payroll \\\" {West}\",\"full\":\"Payroll {West} Full\"},\"description\":{\"short\":\"Keep {desc}\",\"full\":\"Keep full\"}}";
        var multiline =
            "{\n" +
            "  \"name\": {\n" +
            "    \"short\": \"Payroll {West}\",\n" +
            "    \"full\": \"Payroll {West} Full\"\n" +
            "  },\n" +
            "  \"description\": {\n" +
            "    \"short\": \"Keep {desc}\"\n" +
            "  }\n" +
            "}";

        var runtimeCompact = LogRedactionService.SanitizeRuntimeLogLine(compact);
        var runtimeMultiline = LogRedactionService.SanitizeRuntimeLogLine(multiline);
        var exported = _sut.Redact(compact + "\n" + multiline, Source);

        runtimeCompact.Should().NotContain("Payroll",
            because: "compact manifest JSON with escaped quotes and braces inside name.short/name.full must be redacted");
        runtimeCompact.Should().Contain("\"description\":{\"short\":\"Keep {desc}\",\"full\":\"Keep full\"}",
            because: "compact manifest redaction must stop at the true closing brace of the name object");
        runtimeMultiline.Should().NotContain("Payroll",
            because: "multiline manifest JSON with braces inside name.short/name.full must keep scanning until the real object closing brace");
        runtimeMultiline.Should().Contain("\"short\": \"Keep {desc}\"",
            because: "multiline manifest redaction must preserve description.short after closing the name object");

        exported.RedactedContent.Should().NotContain("Payroll",
            because: "logs export must scrub manifest names containing braces in both compact and multiline layouts");
        exported.RedactedContent.Should().Contain("Keep {desc}",
            because: "logs export must preserve description fields outside the manifest name object");
    }

    [Fact]
    public void EmailsAndUpns_WithBangCaretTildeAndPercentEncodedForms_RedactedCompletelyInRuntimeAndExport()
    {
        const string bangPlain = "alice!ops@contoso.com";
        const string bangEncoded = "alice%21ops%40contoso.com";
        const string caretPlain = "bob^ops@contoso.com";
        const string caretEncoded = "bob%5Eops%40contoso.com";
        const string tildePlain = "carol~ops@contoso.com";
        const string tildeEncoded = "carol%7Eops%40contoso.com";

        var log =
            $"[INF] Bang: {bangPlain} /users/{bangEncoded}\n" +
            $"[INF] Caret: {caretPlain} /users/{caretEncoded}\n" +
            $"[INF] Tilde: {tildePlain} /users/{tildeEncoded}\n";

        var runtime = LogRedactionService.SanitizeRuntimeLogLine(log);
        var exported = _sut.Redact(log, Source);

        foreach (var fragment in new[] { "alice", "bob", "carol", "!ops", "^ops", "~ops", "%21", "%5E", "%7E" })
        {
            runtime.Should().NotContain(fragment,
                because: "local-part characters !, ^, ~ and their percent-encoded forms must be consumed completely without leaving a surviving prefix");
            exported.RedactedContent.Should().NotContain(fragment,
                because: "logs export must consume UPNs containing !, ^, ~ and %21/%5E/%7E completely");
        }

        runtime.Should().Contain($"{LogRedactionService.RedactUserIdentifier(bangPlain)} /users/{LogRedactionService.RedactUserIdentifier(bangPlain)}",
            because: "raw and percent-encoded ! UPNs must normalize to the same deterministic pseudonym");
        runtime.Should().Contain($"{LogRedactionService.RedactUserIdentifier(caretPlain)} /users/{LogRedactionService.RedactUserIdentifier(caretPlain)}",
            because: "raw and percent-encoded ^ UPNs must normalize to the same deterministic pseudonym");
        runtime.Should().Contain($"{LogRedactionService.RedactUserIdentifier(tildePlain)} /users/{LogRedactionService.RedactUserIdentifier(tildePlain)}",
            because: "raw and percent-encoded ~ UPNs must normalize to the same deterministic pseudonym");

        exported.EmailsRedacted.Should().Be(3,
            because: "each raw/percent-encoded pair must collapse to one distinct email alias on export");
        exported.RedactedContent.Should().Contain("Bang: <email-1> /users/<email-1>",
            because: "alice!ops@contoso.com and alice%21ops%40contoso.com must share one export alias");
    }

    [Fact]
    public void Redact_HistoricalFederatedCredentialServiceMessages_ScrubsAllFourFormatsPreservingSuffixes()
    {
        var historicalLog =
            "[2026-10-01 10:00:00.000] [DBG] Creating federated credential: payroll-bot-fic for blueprint: 48e7c63c-15f8-42ff-9df9-7adb43889e34\n" +
            "[2026-10-01 10:00:01.000] [INF] Successfully created federated credential: payroll-bot-fic\n" +
            "[2026-10-01 10:00:02.000] [INF] Federated credential already exists: payroll-bot-fic\n" +
            "[2026-10-01 10:00:03.000] [DBG] Found existing federated credential: payroll-bot-fic (Subject: 06f722e1-3d94-471e-8758-d965ef268d5d)\n";

        var exported = _sut.Redact(historicalLog, Source);

        exported.RedactedContent.Should().NotContain("payroll-bot-fic",
            because: "all four historical FederatedCredentialService messages must scrub credential names on export");
        exported.RedactedContent.Should().Contain("Creating federated credential: <agent-1> for blueprint: <id-1>",
            because: "Creating federated credential must redact only the name and preserve the 'for blueprint:' suffix");
        exported.RedactedContent.Should().Contain("Successfully created federated credential: <agent-1>",
            because: "Successfully created federated credential must share the same alias for the credential name");
        exported.RedactedContent.Should().Contain("Federated credential already exists: <agent-1>",
            because: "Federated credential already exists must share the same alias for the credential name");
        exported.RedactedContent.Should().Contain("Found existing federated credential: <agent-1> (Subject: <id-2>)",
            because: "Found existing federated credential must preserve the '(Subject: ...)' diagnostic suffix");
    }

    [Fact]
    public void TenantContextDomain_PublicHostExemption_RedactsLookalikeDomainsAndPreservesExactAndSubdomains()
    {
        var log =
            "[INF] TenantId: notazure.com\n" +
            "[INF] TenantId: mygithub.com\n" +
            "[INF] TenantId: azure.com\n" +
            "[INF] TenantId: portal.azure.com\n" +
            "[INF] Tenant config.json\n";

        var runtime = LogRedactionService.SanitizeRuntimeLogLine(log);
        var exported = _sut.Redact(log, Source);

        runtime.Should().NotContain("notazure.com",
            because: "notazure.com is a distinct tenant domain and must not match the azure.com public-host exemption");
        runtime.Should().NotContain("mygithub.com",
            because: "mygithub.com must not match the github.com public-host exemption");
        runtime.Should().Contain($"TenantId: {LogRedactionService.RedactTenantId("notazure.com")}",
            because: "lookalike tenant domains must be pseudonymized deterministically in runtime logs");
        runtime.Should().Contain("TenantId: azure.com",
            because: "exact public Microsoft hosts must remain preserved");
        runtime.Should().Contain("TenantId: portal.azure.com",
            because: "dot-delimited subdomains of public Microsoft hosts must remain preserved");
        runtime.Should().Contain("Tenant config.json",
            because: "file extensions like .json must remain excluded from tenant-domain redaction");

        exported.RedactedContent.Should().NotContain("notazure.com",
            because: "logs export must redact lookalike domains such as notazure.com");
        exported.RedactedContent.Should().NotContain("mygithub.com",
            because: "logs export must redact lookalike domains such as mygithub.com");
        exported.RedactedContent.Should().Contain("TenantId: azure.com",
            because: "logs export must preserve exact public host azure.com");
        exported.RedactedContent.Should().Contain("TenantId: portal.azure.com",
            because: "logs export must preserve dot-delimited subdomain portal.azure.com");
    }

    [Fact]
    public void JsonStringEscapes_DecodedBeforeHashingAndAliasing_ProduceIdenticalPseudonymAndExportAlias()
    {
        const string plainAgentName = "O'Brien Payroll Bot";
        const string plainUpn = "o'brien@contoso.com";
        const string plainTenant = "contoso.onmicrosoft.com";

        var log =
            $"[INF]   Name: {plainAgentName}\n" +
            "[DBG] Graph: {\"displayName\":\"O\\u0027Brien Payroll Bot\",\"userPrincipalName\":\"o\\u0027brien@contoso.com\",\"tenantDefaultDomain\":\"contoso\\u002eonmicrosoft.com\"}\n" +
            "[DBG] Manifest: {\"name\":{\"short\":\"O\\u0027Brien Payroll Bot\",\"full\":\"O\\u0027Brien Payroll Bot\"}}\n" +
            $"[INF] Plain user: {plainUpn} in {plainTenant}\n" +
            "[DBG] Malformed: {\"displayName\":\"Bad\\xEscape\"}\n";

        var runtime = LogRedactionService.SanitizeRuntimeLogLine(log);
        var exported = _sut.Redact(log, Source);

        var expectedAgentPseudonym = LogRedactionService.RedactAgentName(plainAgentName);
        var expectedUpnPseudonym = LogRedactionService.RedactUserIdentifier(plainUpn);
        var expectedTenantPseudonym = LogRedactionService.RedactTenantId(plainTenant);

        runtime.Should().Contain($"\"displayName\":\"{expectedAgentPseudonym}\"",
            because: "JSON-escaped O\\u0027Brien must decode before hashing so it matches plain O'Brien");
        runtime.Should().Contain($"\"short\":\"{expectedAgentPseudonym}\",\"full\":\"{expectedAgentPseudonym}\"",
            because: "manifest name.short/name.full with JSON unicode escapes must correlate with plain-text pseudonyms");
        runtime.Should().Contain($"\"userPrincipalName\":\"{expectedUpnPseudonym}\"",
            because: "JSON-escaped user UPNs must correlate with plain-text user pseudonyms");
        runtime.Should().Contain($"\"tenantDefaultDomain\":\"{expectedTenantPseudonym}\"",
            because: "JSON-escaped tenant domains must correlate with plain-text tenant pseudonyms");
        runtime.Should().NotContain("Bad\\xEscape",
            because: "malformed JSON escape sequences must fail closed and still be redacted");

        exported.RedactedContent.Should().Contain("Name: <agent-1>",
            because: "plain-text Name establishes export alias <agent-1>");
        exported.RedactedContent.Should().Contain("\"displayName\":\"<agent-1>\"",
            because: "JSON-escaped displayName O\\u0027Brien must map to the exact same <agent-1> export alias");
        exported.RedactedContent.Should().Contain("\"short\":\"<agent-1>\",\"full\":\"<agent-1>\"",
            because: "JSON-escaped manifest name.short/name.full must map to the exact same <agent-1> export alias");
        exported.RedactedContent.Should().Contain("\"userPrincipalName\":\"<email-1>\"",
            because: "JSON-escaped UPN must map to the same email alias as plain text");
        exported.RedactedContent.Should().Contain("Plain user: <email-1> in <id-1>",
            because: "plain UPN and tenant domain must reuse the exact same aliases as their JSON-escaped counterparts");
        exported.RedactedContent.Should().NotContain("Bad\\xEscape",
            because: "malformed JSON escapes must fail closed during logs export");
    }

    [Fact]
    public void SanitizeAndRedact_ValuelessSecretOptionFollowedByAnotherSecretOption_RedactsOpaqueSecretValue()
    {
        const string opaqueSecret = "synthetic-opaque-secret-42!";
        var line = $"Executing: a365 develop-mcp --auth-token --idp-client-secret {opaqueSecret}";

        var runtime = LogRedactionService.SanitizeRuntimeLogLine(line);
        var exported = LogRedactionService.Redact(line);

        runtime.Should().NotContain(opaqueSecret,
            because: "a valueless secret flag must not consume the next secret flag and leave its opaque secret value unredacted in runtime logs");
        runtime.Should().Contain("--idp-client-secret <REDACTED>",
            because: "the following secret option must still redact its own value");
        exported.RedactedContent.Should().NotContain(opaqueSecret,
            because: "logs export must also avoid consuming a subsequent secret flag as the preceding flag's value");
    }
}
