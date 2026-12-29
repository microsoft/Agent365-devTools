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
}
