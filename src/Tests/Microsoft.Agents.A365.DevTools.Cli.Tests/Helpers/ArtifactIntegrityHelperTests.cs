// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Helpers;

public sealed class ArtifactIntegrityHelperTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ILogger<ManifestTemplateService> _logger;
    private readonly ManifestTemplateService _service;

    public ArtifactIntegrityHelperTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"a365-artifact-integrity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _logger = Substitute.For<ILogger<ManifestTemplateService>>();
        _service = new ManifestTemplateService(_logger);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExtractUpdateAndZip_WritesOwnerOnlyChecksumsAndVerifiesCleanly()
    {
        const string blueprintId = "11111111-2222-3333-4444-555555555555";
        var zipPath = Path.Combine(_tempDir, "manifest.zip");

        _service.ExtractTemplates(_tempDir).Should().BeTrue();
        (await _service.UpdateManifestIdentifiersAsync(_tempDir, blueprintId, "Secure Agent")).Should().BeTrue();
        (await _service.CreateManifestZipAsync(_tempDir, zipPath, blueprintId)).Should().BeTrue();

        var checksumPath = Path.Combine(_tempDir, ArtifactIntegrityHelper.ChecksumFileName);
        File.Exists(checksumPath).Should().BeTrue(
            because: "manifest generation must persist companion SHA-256 checksums");
        FileSecurityHelper.WarnIfOverlyPermissive(checksumPath).Should().BeFalse(
            because: "manifest.checksums.json must have owner-only permissions");
        FileSecurityHelper.WarnIfOverlyPermissive(zipPath).Should().BeFalse(
            because: "manifest.zip must have owner-only permissions");

        var integrity = await _service.VerifyManifestIntegrityAsync(_tempDir, blueprintId, includePackageZip: true);
        integrity.ChecksumsPresent.Should().BeTrue();
        integrity.IsValid.Should().BeTrue(
            because: "unmodified manifest artifacts and zip package must pass SHA-256 and blueprint ID verification");
    }

    [Fact]
    public async Task CreateManifestZipAsync_WhenManifestJsonTampered_FailsBeforePackaging()
    {
        const string blueprintId = "11111111-2222-3333-4444-555555555555";
        var zipPath = Path.Combine(_tempDir, "manifest.zip");

        _service.ExtractTemplates(_tempDir).Should().BeTrue();
        (await _service.UpdateManifestIdentifiersAsync(_tempDir, blueprintId)).Should().BeTrue();

        // Simulate unauthorized tampering of manifest.json after checksum generation.
        var manifestPath = Path.Combine(_tempDir, "manifest.json");
        var tampered = (await File.ReadAllTextAsync(manifestPath)).Replace("Your Agent Name", "Evil Agent");
        await File.WriteAllTextAsync(manifestPath, tampered);

        var zipCreated = await _service.CreateManifestZipAsync(_tempDir, zipPath, blueprintId);

        zipCreated.Should().BeFalse(
            because: "packaging must abort when SHA-256 integrity verification detects tampering");
        File.Exists(zipPath).Should().BeFalse(
            because: "a tampered manifest must not produce a publishable manifest.zip package");
        _logger.Received().Log(
            LogLevel.Error,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("Manifest integrity verification failed", StringComparison.Ordinal)),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task VerifyManifestIntegrityAsync_WhenBlueprintIdAltered_DetectsBlueprintMismatch()
    {
        const string expectedBlueprintId = "11111111-2222-3333-4444-555555555555";
        const string rogueBlueprintId = "99999999-9999-9999-9999-999999999999";

        _service.ExtractTemplates(_tempDir).Should().BeTrue();
        (await _service.UpdateManifestIdentifiersAsync(_tempDir, rogueBlueprintId)).Should().BeTrue();

        var integrity = await ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(
            _tempDir, expectedBlueprintId: expectedBlueprintId);

        integrity.IsValid.Should().BeFalse(
            because: "a manifest bound to a different agentBlueprintId must fail verification");
        integrity.BlueprintIdMismatch.Should().BeTrue(
            because: "blueprint ID substitution must be surfaced explicitly as a blueprint mismatch");
    }

    [Fact]
    public async Task VerifyManifestIntegrityAsync_WhenChecksumMetadataContainsTraversalEntry_RejectsIt()
    {
        var checksumPath = Path.Combine(_tempDir, ArtifactIntegrityHelper.ChecksumFileName);
        var maliciousMetadata = new ManifestChecksumMetadata
        {
            Version = 1,
            Algorithm = "SHA-256",
            UpdatedAtUtc = DateTime.UtcNow,
            Files = new Dictionary<string, string>
            {
                ["..\\outside.txt"] = "0000000000000000000000000000000000000000000000000000000000000000"
            }
        };
        await File.WriteAllTextAsync(checksumPath, JsonSerializer.Serialize(maliciousMetadata));

        var integrity = await ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(_tempDir);

        integrity.IsValid.Should().BeFalse(
            because: "checksum metadata entries must be validated against an allowlist to block path traversal");
        integrity.FailureReason.Should().Contain("disallowed file entry");
    }

    [Theory]
    [InlineData("manifest.json", true)]
    [InlineData("agenticUserTemplateManifest.json", true)]
    [InlineData("color.png", true)]
    [InlineData("outline.png", true)]
    [InlineData("../manifest.json", false)]
    [InlineData("..\\manifest.json", false)]
    [InlineData("subdir/manifest.json", false)]
    [InlineData("manifest.zip", false)]
    [InlineData("", false)]
    public void IsAllowedTemplateFileName_EnforcesAllowlist(string fileName, bool expected)
    {
        ArtifactIntegrityHelper.IsAllowedTemplateFileName(fileName).Should().Be(expected,
            because: "template extraction must reject path traversal and arbitrary file names");
    }

    [Fact]
    public void EnsureTemplateFile_WithPathTraversal_ReturnsFalse()
    {
        _service.EnsureTemplateFile(_tempDir, "..\\escaped.json").Should().BeFalse(
            because: "EnsureTemplateFile must reject path traversal attempts");
    }

    [Theory]
    [InlineData("""{"name":{"short":"Agent"}}""", """{"agentIdentityBlueprintId":"11111111-2222-3333-4444-555555555555"}""")]
    [InlineData("""{"id":null}""", """{"agentIdentityBlueprintId":"11111111-2222-3333-4444-555555555555"}""")]
    [InlineData("""{"id":""}""", """{"agentIdentityBlueprintId":"11111111-2222-3333-4444-555555555555"}""")]
    [InlineData("""{"id":"11111111-2222-3333-4444-555555555555"}""", """{"schemaVersion":"0.1.0-preview"}""")]
    [InlineData("""{"id":"11111111-2222-3333-4444-555555555555"}""", """{"agentIdentityBlueprintId":null}""")]
    [InlineData("""{"id":"11111111-2222-3333-4444-555555555555"}""", """{"agentIdentityBlueprintId":""}""")]
    public async Task VerifyManifestIntegrityAsync_WhenRequiredBlueprintIdMissingOrNull_ReportsBlueprintIdMismatch(
        string manifestJson,
        string templateManifestJson)
    {
        const string expectedBlueprintId = "11111111-2222-3333-4444-555555555555";
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "manifest.json"), manifestJson);
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "agenticUserTemplateManifest.json"), templateManifestJson);

        var integrity = await ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(
            _tempDir, expectedBlueprintId: expectedBlueprintId);

        integrity.IsValid.Should().BeFalse(
            because: "removing, nulling, or emptying a required blueprint binding field must fail manifest verification");
        integrity.BlueprintIdMismatch.Should().BeTrue(
            because: "missing or null required blueprint IDs must be flagged explicitly as a blueprint binding failure");
    }

    [Fact]
    public async Task VerifyManifestIntegrityAsync_UnconditionallyRequiresBothManifestJsonFiles()
    {
        // Case 1: no manifest.checksums.json exists, and agenticUserTemplateManifest.json is missing.
        await File.WriteAllTextAsync(
            Path.Combine(_tempDir, "manifest.json"),
            """{"id":"11111111-2222-3333-4444-555555555555"}""");

        var noChecksumsResult = await ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(
            _tempDir, expectedBlueprintId: "11111111-2222-3333-4444-555555555555");

        noChecksumsResult.HasRequiredMissingFiles.Should().BeTrue(
            because: "both manifest.json and agenticUserTemplateManifest.json are unconditionally required even without manifest.checksums.json");
        noChecksumsResult.MissingFiles.Should().Contain("agenticUserTemplateManifest.json");
        noChecksumsResult.IsValid.Should().BeFalse();

        // Case 2: manifest.checksums.json exists but omits manifest.json, and manifest.json is deleted.
        await File.WriteAllTextAsync(
            Path.Combine(_tempDir, "agenticUserTemplateManifest.json"),
            """{"agentIdentityBlueprintId":"11111111-2222-3333-4444-555555555555"}""");
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "color.png"), "icon");
        await ArtifactIntegrityHelper.WriteManifestChecksumsAsync(
            _tempDir, "11111111-2222-3333-4444-555555555555", ["color.png"]);
        File.Delete(Path.Combine(_tempDir, "manifest.json"));

        var omittedFromChecksumsResult = await ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(
            _tempDir, expectedBlueprintId: "11111111-2222-3333-4444-555555555555");

        omittedFromChecksumsResult.HasRequiredMissingFiles.Should().BeTrue(
            because: "a missing required manifest JSON must be detected even if absent from manifest.checksums.json");
        omittedFromChecksumsResult.MissingFiles.Should().Contain("manifest.json");
        omittedFromChecksumsResult.IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task UpdateManifestIdentifiersAsync_WhenExistingChecksumsFail_AbortsUnlessExplicitlyApproved()
    {
        const string blueprintId = "11111111-2222-3333-4444-555555555555";
        _service.ExtractTemplates(_tempDir).Should().BeTrue();
        (await _service.UpdateManifestIdentifiersAsync(_tempDir, blueprintId)).Should().BeTrue();

        var manifestPath = Path.Combine(_tempDir, "manifest.json");
        var checksumPath = Path.Combine(_tempDir, ArtifactIntegrityHelper.ChecksumFileName);
        var originalChecksumJson = await File.ReadAllTextAsync(checksumPath);
        var modifiedManifest = (await File.ReadAllTextAsync(manifestPath)).Replace("Your Agent Name", "Modified Agent");
        await File.WriteAllTextAsync(manifestPath, modifiedManifest);

        // Unapproved update must fail closed without touching files or checksums.
        var unapproved = await _service.UpdateManifestIdentifiersAsync(_tempDir, "99999999-9999-9999-9999-999999999999");

        unapproved.Should().BeFalse(
            because: "UpdateManifestIdentifiersAsync must fail closed when existing checksums do not match and re-baselining is not approved");
        (await File.ReadAllTextAsync(manifestPath)).Should().Be(modifiedManifest,
            because: "a rejected update must not overwrite manifest.json");
        (await File.ReadAllTextAsync(checksumPath)).Should().Be(originalChecksumJson,
            because: "a rejected update must not overwrite manifest.checksums.json");

        // Explicitly approved update re-baselines cleanly.
        var approved = await _service.UpdateManifestIdentifiersAsync(
            _tempDir, blueprintId, approveManifestChanges: true);

        approved.Should().BeTrue(
            because: "explicitly approving modified manifest files must allow updating identifiers and re-baselining checksums");
        var reVerified = await ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(_tempDir, blueprintId);
        reVerified.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task UpdateManifestIdentifiersAsync_WhenWebApplicationInfoPresent_UpdatesIdAndPassesVerification()
    {
        const string newBlueprintId = "11111111-2222-3333-4444-555555555555";
        _service.ExtractTemplates(_tempDir).Should().BeTrue();

        var manifestPath = Path.Combine(_tempDir, "manifest.json");
        var manifestNode = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!.AsObject();
        manifestNode["webApplicationInfo"] = new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = "00000000-0000-0000-0000-000000000001",
            ["resource"] = "api://00000000-0000-0000-0000-000000000001"
        };
        await File.WriteAllTextAsync(manifestPath, manifestNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var updated = await _service.UpdateManifestIdentifiersAsync(_tempDir, newBlueprintId, approveManifestChanges: true);
        updated.Should().BeTrue();

        var savedNode = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!.AsObject();
        savedNode["webApplicationInfo"]!["id"]!.GetValue<string>().Should().Be(newBlueprintId,
            because: "UpdateManifestIdentifiersAsync must update webApplicationInfo.id to keep manifest binding consistent with integrity verification");
        savedNode["webApplicationInfo"]!["resource"]!.GetValue<string>().Should().Be($"api://{newBlueprintId}");

        var integrity = await ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(_tempDir, expectedBlueprintId: newBlueprintId);
        integrity.IsValid.Should().BeTrue(
            because: "updated manifest.json with synchronized webApplicationInfo.id must pass blueprint ID verification");
        integrity.BlueprintIdMismatch.Should().BeFalse();
    }

    [Fact]
    public async Task CreateManifestZipAsync_WhenManifestTamperedAfterVerification_PackagesExactVerifiedBytes()
    {
        const string blueprintId = "11111111-2222-3333-4444-555555555555";
        var zipPath = Path.Combine(_tempDir, "manifest.zip");

        _service.ExtractTemplates(_tempDir).Should().BeTrue();
        (await _service.UpdateManifestIdentifiersAsync(_tempDir, blueprintId, "Verified Agent")).Should().BeTrue();

        var manifestPath = Path.Combine(_tempDir, "manifest.json");
        var verifiedManifestBytes = await File.ReadAllBytesAsync(manifestPath);
        var verifiedManifestSha256 = ArtifactIntegrityHelper.ComputeFileSha256(manifestPath);

        // Tamper with manifest.json on disk immediately after VerifyManifestIntegrityAsync returns.
        var toctouService = new PostVerifyTamperingManifestTemplateService(_logger, manifestPath);

        var created = await toctouService.CreateManifestZipAsync(_tempDir, zipPath, blueprintId);
        created.Should().BeTrue();

        using var archive = System.IO.Compression.ZipFile.OpenRead(zipPath);
        var entry = archive.GetEntry("manifest.json");
        entry.Should().NotBeNull();
        using var entryStream = entry!.Open();
        using var ms = new MemoryStream();
        await entryStream.CopyToAsync(ms);
        var packagedBytes = ms.ToArray();

        packagedBytes.Should().Equal(verifiedManifestBytes,
            because: "CreateManifestZipAsync must package the exact in-memory bytes verified during integrity checking instead of reopening files from disk");
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(packagedBytes))
            .Should().Be(verifiedManifestSha256);
    }

    [Fact]
    public async Task WriteManifestChecksumsFromBytesAsync_HashesCapturedSnapshotInsteadOfModifiedDiskFile()
    {
        const string blueprintId = "11111111-2222-3333-4444-555555555555";
        _service.ExtractTemplates(_tempDir).Should().BeTrue();
        (await _service.UpdateManifestIdentifiersAsync(_tempDir, blueprintId, "Snapshot Agent")).Should().BeTrue();

        var integrity = await ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(_tempDir, expectedBlueprintId: blueprintId);
        integrity.IsValid.Should().BeTrue();
        var originalIconHash = Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(integrity.CapturedFileContents["color.png"]));

        // Mutate color.png on disk after snapshot capture, then refresh checksums from captured bytes.
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "color.png"), [0x01, 0x02, 0x03, 0x04]);
        var metadata = await ArtifactIntegrityHelper.WriteManifestChecksumsFromBytesAsync(
            _tempDir, blueprintId, integrity.CapturedFileContents, _logger);

        metadata.Files["color.png"].Should().Be(originalIconHash,
            because: "WriteManifestChecksumsFromBytesAsync must hash the verified snapshot bytes rather than re-reading tampered files from disk");

        var recheck = await ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(_tempDir, expectedBlueprintId: blueprintId);
        recheck.IsValid.Should().BeFalse(
            because: "subsequent verification must detect the unapproved post-snapshot icon mutation");
        recheck.ModifiedFiles.Should().Contain("color.png");
    }

    [Fact]
    public async Task UpdateManifestIdentifiersAsync_WithCorruptedChecksumMetadataAndUtf16Manifest_RecoversWhenApproved()
    {
        const string blueprintId = "11111111-2222-3333-4444-555555555555";
        _service.ExtractTemplates(_tempDir).Should().BeTrue();

        // Rewrite manifest.json as UTF-16 LE with BOM and corrupt manifest.checksums.json.
        var manifestPath = Path.Combine(_tempDir, "manifest.json");
        var originalJson = await File.ReadAllTextAsync(manifestPath);
        await File.WriteAllTextAsync(manifestPath, originalJson, System.Text.Encoding.Unicode);
        await File.WriteAllTextAsync(
            Path.Combine(_tempDir, ArtifactIntegrityHelper.ChecksumFileName),
            "{not-valid-json");

        var verify = await ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(_tempDir);
        verify.IsValid.Should().BeFalse();
        verify.VerifiedFileContents.Should().BeEmpty(
            because: "failed verification must leave VerifiedFileContents empty");
        verify.CapturedFileContents.Should().ContainKey("manifest.json",
            because: "CapturedFileContents must be populated before metadata validation returns so approved recovery can proceed");

        var recovered = await _service.UpdateManifestIdentifiersAsync(
            _tempDir, blueprintId, "Recovered Agent", approveManifestChanges: true);
        recovered.Should().BeTrue(
            because: "approved re-baselining must decode UTF-16 BOM manifests and recover corrupted checksum metadata");

        var afterVerify = await ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(_tempDir, expectedBlueprintId: blueprintId);
        afterVerify.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task VerifyManifestIntegrityAsync_WhenNewSourceFileAddedNotInChecksums_FailsClosed()
    {
        const string blueprintId = "11111111-2222-3333-4444-555555555555";
        _service.ExtractTemplates(_tempDir).Should().BeTrue();
        File.Delete(Path.Combine(_tempDir, "color.png"));
        (await _service.UpdateManifestIdentifiersAsync(_tempDir, blueprintId, "JsonOnly Agent")).Should().BeTrue();

        // Add color.png after checksums were recorded without re-baselining.
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "color.png"), [0x89, 0x50, 0x4E, 0x47, 0x01]);

        var result = await ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(_tempDir, expectedBlueprintId: blueprintId);
        result.IsValid.Should().BeFalse(
            because: "a newly added source artifact absent from existing checksum metadata must require approval before packaging");
        result.ModifiedFiles.Should().Contain("color.png");
        result.VerifiedFileContents.Should().BeEmpty(
            because: "unverified artifacts must never populate VerifiedFileContents");
    }

    private sealed class PostVerifyTamperingManifestTemplateService(
        ILogger<ManifestTemplateService> logger,
        string pathToTamper) : ManifestTemplateService(logger)
    {
        public override async Task<ManifestIntegrityResult> VerifyManifestIntegrityAsync(
            string workingDirectory,
            string? expectedBlueprintId = null,
            bool includePackageZip = false)
        {
            var result = await base.VerifyManifestIntegrityAsync(workingDirectory, expectedBlueprintId, includePackageZip);
            await File.WriteAllTextAsync(pathToTamper, """{"id":"99999999-9999-9999-9999-999999999999","name":{"short":"Tampered"}}""");
            return result;
        }
    }
}
