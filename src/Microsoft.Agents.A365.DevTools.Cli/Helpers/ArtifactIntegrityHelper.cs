// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Microsoft.Agents.A365.DevTools.Cli.Helpers;

/// <summary>
/// Serialized SHA-256 integrity metadata for local manifest artifacts and bound blueprint identifiers.
/// </summary>
public sealed class ManifestChecksumMetadata
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("algorithm")]
    public string Algorithm { get; set; } = "SHA-256";

    [JsonPropertyName("agentBlueprintId")]
    public string? AgentBlueprintId { get; set; }

    [JsonPropertyName("updatedAtUtc")]
    public DateTime UpdatedAtUtc { get; set; }

    [JsonPropertyName("files")]
    public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Outcome of verifying local manifest artifacts and blueprint identifiers against recorded checksums.
/// </summary>
public sealed class ManifestIntegrityResult
{
    public bool ChecksumsPresent { get; set; }

    public bool IsValid { get; set; }

    public List<string> ModifiedFiles { get; } = new();

    public List<string> MissingFiles { get; } = new();

    public bool BlueprintIdMismatch { get; set; }

    public string? ExpectedBlueprintId { get; set; }

    public string? ActualBlueprintId { get; set; }

    public string? FailureReason { get; set; }

    public bool HasRequiredMissingFiles =>
        MissingFiles.Any(f => ArtifactIntegrityHelper.IsRequiredManifestJsonFile(f));

    /// <summary>
    /// Exact manifest source file bytes captured and verified during integrity checking,
    /// reused directly for zip packaging to eliminate verify-then-read TOCTOU races.
    /// </summary>
    internal Dictionary<string, byte[]> VerifiedFileContents { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Exact manifest source file bytes captured at the start of verification, including when
    /// an intentional modification is subsequently approved for re-baselining.
    /// </summary>
    internal Dictionary<string, byte[]> CapturedFileContents { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Computes, persists, and verifies SHA-256 integrity checksums for local manifest and blueprint artifacts.
/// </summary>
public static class ArtifactIntegrityHelper
{
    public const string ChecksumFileName = "manifest.checksums.json";
    private const string ExpectedAlgorithm = "SHA-256";

    internal static readonly string[] ManifestSourceFileNames =
    [
        "manifest.json",
        "agenticUserTemplateManifest.json",
        "color.png",
        "outline.png"
    ];

    private static readonly HashSet<string> AllowedTemplateFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "manifest.json",
        "agenticUserTemplateManifest.json",
        "color.png",
        "outline.png"
    };

    private static readonly HashSet<string> AllowedArtifactFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "manifest.json",
        "agenticUserTemplateManifest.json",
        "color.png",
        "outline.png",
        "manifest.zip"
    };

    private static readonly HashSet<string> RequiredManifestJsonFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "manifest.json",
        "agenticUserTemplateManifest.json"
    };

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Validates that <paramref name="fileName"/> is an allowlisted embedded manifest template file without path traversal.
    /// </summary>
    public static bool IsAllowedTemplateFileName(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName) &&
        fileName.IndexOfAny(['/', '\\']) < 0 &&
        !fileName.Contains("..", StringComparison.Ordinal) &&
        AllowedTemplateFiles.Contains(fileName);

    /// <summary>
    /// Validates that <paramref name="fileName"/> is an allowlisted manifest artifact file without path traversal.
    /// </summary>
    public static bool IsAllowedArtifactFileName(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName) &&
        fileName.IndexOfAny(['/', '\\']) < 0 &&
        !fileName.Contains("..", StringComparison.Ordinal) &&
        AllowedArtifactFiles.Contains(fileName);

    internal static bool IsRequiredManifestJsonFile(string fileName) =>
        RequiredManifestJsonFiles.Contains(fileName);

    /// <summary>
    /// Computes the lowercase hex SHA-256 digest of a file on disk.
    /// </summary>
    public static string ComputeFileSha256(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        using var stream = File.OpenRead(filePath);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Computes the lowercase hex SHA-256 digest of UTF-8 text.
    /// </summary>
    public static string ComputeStringSha256(string content)
    {
        ArgumentNullException.ThrowIfNull(content);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Compares two hex digest strings in constant time (case-insensitive).
    /// </summary>
    public static bool ConstantTimeEqualsHex(string? expectedHex, string? actualHex)
    {
        if (string.IsNullOrWhiteSpace(expectedHex) || string.IsNullOrWhiteSpace(actualHex))
        {
            return false;
        }

        var expectedBytes = Encoding.ASCII.GetBytes(expectedHex.Trim().ToLowerInvariant());
        var actualBytes = Encoding.ASCII.GetBytes(actualHex.Trim().ToLowerInvariant());
        return expectedBytes.Length == actualBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    /// <summary>
    /// Synchronously writes owner-only SHA-256 checksum metadata for all existing allowlisted files in <paramref name="manifestDirectory"/>.
    /// </summary>
    public static ManifestChecksumMetadata WriteManifestChecksums(
        string manifestDirectory,
        string? agentBlueprintId,
        IEnumerable<string> fileNames,
        ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestDirectory);
        ArgumentNullException.ThrowIfNull(fileNames);

        var metadata = BuildChecksumMetadata(manifestDirectory, agentBlueprintId, fileNames);
        var checksumPath = Path.Combine(manifestDirectory, ChecksumFileName);
        var json = JsonSerializer.Serialize(metadata, SerializerOptions);
        FileSecurityHelper.WriteAllTextRestricted(checksumPath, json, logger);
        return metadata;
    }

    /// <summary>
    /// Writes owner-only SHA-256 checksum metadata for all existing allowlisted files in <paramref name="manifestDirectory"/>.
    /// </summary>
    public static async Task<ManifestChecksumMetadata> WriteManifestChecksumsAsync(
        string manifestDirectory,
        string? agentBlueprintId,
        IEnumerable<string> fileNames,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestDirectory);
        ArgumentNullException.ThrowIfNull(fileNames);

        var metadata = BuildChecksumMetadata(manifestDirectory, agentBlueprintId, fileNames);
        var checksumPath = Path.Combine(manifestDirectory, ChecksumFileName);
        var json = JsonSerializer.Serialize(metadata, SerializerOptions);
        await FileSecurityHelper.WriteAllTextRestrictedAsync(checksumPath, json, logger, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return metadata;
    }

    /// <summary>
    /// Writes owner-only SHA-256 checksum metadata directly from an in-memory snapshot of allowlisted
    /// artifact bytes, avoiding re-reading files from disk after verification or approval.
    /// </summary>
    internal static async Task<ManifestChecksumMetadata> WriteManifestChecksumsFromBytesAsync(
        string manifestDirectory,
        string? agentBlueprintId,
        IReadOnlyDictionary<string, byte[]> fileContents,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestDirectory);
        ArgumentNullException.ThrowIfNull(fileContents);

        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fileName, bytes) in fileContents)
        {
            if (!IsAllowedArtifactFileName(fileName))
            {
                throw new ArgumentException($"Artifact file name '{fileName}' is not an allowed manifest artifact.", nameof(fileContents));
            }

            files[fileName] = Convert.ToHexStringLower(SHA256.HashData(bytes));
        }

        var metadata = new ManifestChecksumMetadata
        {
            Algorithm = ExpectedAlgorithm,
            AgentBlueprintId = agentBlueprintId,
            UpdatedAtUtc = DateTime.UtcNow,
            Files = files
        };

        var checksumPath = Path.Combine(manifestDirectory, ChecksumFileName);
        var json = JsonSerializer.Serialize(metadata, SerializerOptions);
        await FileSecurityHelper.WriteAllTextRestrictedAsync(checksumPath, json, logger, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return metadata;
    }

    /// <summary>
    /// Synchronously updates or records the SHA-256 digest of a single allowlisted artifact in manifest.checksums.json.
    /// </summary>
    public static ManifestChecksumMetadata RecordArtifactChecksum(
        string manifestDirectory,
        string fileName,
        string? agentBlueprintId = null,
        ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        if (!IsAllowedArtifactFileName(fileName))
        {
            throw new ArgumentException($"Artifact file name '{fileName}' is not an allowed manifest artifact.", nameof(fileName));
        }

        var checksumPath = Path.Combine(manifestDirectory, ChecksumFileName);
        ManifestChecksumMetadata metadata = new();

        if (File.Exists(checksumPath))
        {
            try
            {
                var existingJson = File.ReadAllText(checksumPath);
                metadata = JsonSerializer.Deserialize<ManifestChecksumMetadata>(existingJson, SerializerOptions)
                    ?? new ManifestChecksumMetadata();
                metadata.Files = new Dictionary<string, string>(metadata.Files, StringComparer.OrdinalIgnoreCase);
            }
            catch (JsonException ex)
            {
                logger?.LogWarning(ex, "Existing checksum metadata at '{Path}' was unreadable and will be regenerated.", checksumPath);
                metadata = new ManifestChecksumMetadata();
            }
        }

        if (!string.IsNullOrWhiteSpace(agentBlueprintId))
        {
            metadata.AgentBlueprintId = agentBlueprintId.Trim();
        }

        var filePath = Path.Combine(manifestDirectory, fileName);
        if (File.Exists(filePath))
        {
            metadata.Files[fileName] = ComputeFileSha256(filePath);
        }

        metadata.Algorithm = ExpectedAlgorithm;
        metadata.UpdatedAtUtc = DateTime.UtcNow;

        var updatedJson = JsonSerializer.Serialize(metadata, SerializerOptions);
        FileSecurityHelper.WriteAllTextRestricted(checksumPath, updatedJson, logger);
        return metadata;
    }

    private static ManifestChecksumMetadata BuildChecksumMetadata(
        string manifestDirectory,
        string? agentBlueprintId,
        IEnumerable<string> fileNames)
    {
        var metadata = new ManifestChecksumMetadata
        {
            Version = 1,
            Algorithm = ExpectedAlgorithm,
            AgentBlueprintId = string.IsNullOrWhiteSpace(agentBlueprintId) ? null : agentBlueprintId.Trim(),
            UpdatedAtUtc = DateTime.UtcNow
        };

        foreach (var fileName in fileNames)
        {
            if (!IsAllowedArtifactFileName(fileName))
            {
                throw new ArgumentException($"Artifact file name '{fileName}' is not an allowed manifest artifact.", nameof(fileNames));
            }

            var filePath = Path.Combine(manifestDirectory, fileName);
            if (File.Exists(filePath))
            {
                metadata.Files[fileName] = ComputeFileSha256(filePath);
            }
        }

        return metadata;
    }

    /// <summary>
    /// Updates or records the SHA-256 digest of a single allowlisted artifact in manifest.checksums.json.
    /// </summary>
    public static async Task<ManifestChecksumMetadata> RecordArtifactChecksumAsync(
        string manifestDirectory,
        string fileName,
        string? agentBlueprintId = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        if (!IsAllowedArtifactFileName(fileName))
        {
            throw new ArgumentException($"Artifact file name '{fileName}' is not an allowed manifest artifact.", nameof(fileName));
        }

        var checksumPath = Path.Combine(manifestDirectory, ChecksumFileName);
        ManifestChecksumMetadata metadata = new();

        if (File.Exists(checksumPath))
        {
            try
            {
                var existingJson = await File.ReadAllTextAsync(checksumPath, cancellationToken).ConfigureAwait(false);
                metadata = JsonSerializer.Deserialize<ManifestChecksumMetadata>(existingJson, SerializerOptions)
                    ?? new ManifestChecksumMetadata();
                metadata.Files = new Dictionary<string, string>(metadata.Files, StringComparer.OrdinalIgnoreCase);
            }
            catch (JsonException ex)
            {
                logger?.LogWarning(ex, "Existing checksum metadata at '{Path}' was unreadable and will be regenerated.", checksumPath);
                metadata = new ManifestChecksumMetadata();
            }
        }

        if (!string.IsNullOrWhiteSpace(agentBlueprintId))
        {
            metadata.AgentBlueprintId = agentBlueprintId.Trim();
        }

        var filePath = Path.Combine(manifestDirectory, fileName);
        if (File.Exists(filePath))
        {
            metadata.Files[fileName] = ComputeFileSha256(filePath);
        }

        metadata.Algorithm = ExpectedAlgorithm;
        metadata.UpdatedAtUtc = DateTime.UtcNow;

        var updatedJson = JsonSerializer.Serialize(metadata, SerializerOptions);
        await FileSecurityHelper.WriteAllTextRestrictedAsync(checksumPath, updatedJson, logger, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return metadata;
    }

    /// <summary>
    /// Verifies manifest artifact SHA-256 digests and blueprint ID consistency against manifest.checksums.json.
    /// </summary>
    public static async Task<ManifestIntegrityResult> VerifyManifestIntegrityAsync(
        string manifestDirectory,
        string? expectedBlueprintId = null,
        bool includePackageZip = false,
        ILogger? logger = null,
        CancellationToken cancellationToken = default,
        bool verifyFileChecksums = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestDirectory);

        var result = new ManifestIntegrityResult { IsValid = true };
        var checksumPath = Path.Combine(manifestDirectory, ChecksumFileName);
        ManifestChecksumMetadata? metadata = null;

        // Read each existing manifest source file once into memory so hashing, blueprint-ID checks,
        // and downstream zip packaging all operate on the exact same verified bytes.
        var capturedFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var sourceFileName in ManifestSourceFileNames)
        {
            var sourcePath = Path.Combine(manifestDirectory, sourceFileName);
            if (File.Exists(sourcePath))
            {
                var bytes = await File.ReadAllBytesAsync(sourcePath, cancellationToken)
                    .ConfigureAwait(false);
                capturedFiles[sourceFileName] = bytes;
                result.CapturedFileContents[sourceFileName] = bytes;
            }
        }

        if (File.Exists(checksumPath))
        {
            result.ChecksumsPresent = true;
            FileSecurityHelper.WarnIfOverlyPermissive(checksumPath, logger);

            try
            {
                var json = await File.ReadAllTextAsync(checksumPath, cancellationToken).ConfigureAwait(false);
                metadata = JsonSerializer.Deserialize<ManifestChecksumMetadata>(json, SerializerOptions);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                result.IsValid = false;
                result.FailureReason = $"Integrity metadata '{ChecksumFileName}' is corrupted or unreadable: {ex.Message}";
                return result;
            }

            if (metadata is null ||
                !string.Equals(metadata.Algorithm, ExpectedAlgorithm, StringComparison.OrdinalIgnoreCase) ||
                metadata.Files is null)
            {
                result.IsValid = false;
                result.FailureReason = $"Integrity metadata '{ChecksumFileName}' has an unsupported format or algorithm.";
                return result;
            }

            foreach (var (fileName, recordedHash) in metadata.Files)
            {
                if (!IsAllowedArtifactFileName(fileName))
                {
                    result.IsValid = false;
                    result.FailureReason = $"Integrity metadata contains a disallowed file entry '{fileName}'.";
                    return result;
                }

                if (!verifyFileChecksums)
                {
                    continue;
                }

                if (!includePackageZip && string.Equals(fileName, "manifest.zip", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string actualHash;
                if (capturedFiles.TryGetValue(fileName, out var capturedBytes))
                {
                    actualHash = Convert.ToHexStringLower(SHA256.HashData(capturedBytes));
                }
                else
                {
                    var artifactPath = Path.Combine(manifestDirectory, fileName);
                    if (!File.Exists(artifactPath))
                    {
                        result.MissingFiles.Add(fileName);
                        continue;
                    }

                    actualHash = ComputeFileSha256(artifactPath);
                }

                if (!ConstantTimeEqualsHex(recordedHash, actualHash))
                {
                    result.ModifiedFiles.Add(fileName);
                }
            }

            if (verifyFileChecksums)
            {
                // Treat newly added manifest source files absent from existing checksum metadata as unapproved modifications.
                var recordedFiles = new HashSet<string>(metadata.Files.Keys, StringComparer.OrdinalIgnoreCase);
                foreach (var sourceFileName in capturedFiles.Keys)
                {
                    if (!recordedFiles.Contains(sourceFileName) &&
                        !result.ModifiedFiles.Contains(sourceFileName, StringComparer.OrdinalIgnoreCase))
                    {
                        result.ModifiedFiles.Add(sourceFileName);
                    }
                }
            }

            if (result.ModifiedFiles.Count > 0 || result.HasRequiredMissingFiles)
            {
                result.IsValid = false;
            }
        }

        // Unconditionally require both manifest JSON files even if omitted from manifest.checksums.json or when no checksum file exists.
        foreach (var requiredFile in RequiredManifestJsonFiles)
        {
            if (!capturedFiles.ContainsKey(requiredFile) &&
                !result.MissingFiles.Contains(requiredFile, StringComparer.OrdinalIgnoreCase))
            {
                result.MissingFiles.Add(requiredFile);
            }
        }

        if (result.HasRequiredMissingFiles)
        {
            result.IsValid = false;
        }

        // Verify blueprint ID consistency across checksum metadata and manifest JSON files whenever a blueprint ID is known.
        var authoritativeBlueprintId = !string.IsNullOrWhiteSpace(expectedBlueprintId)
            ? expectedBlueprintId.Trim()
            : metadata?.AgentBlueprintId;

        if (!string.IsNullOrWhiteSpace(authoritativeBlueprintId))
        {
            if (!string.IsNullOrWhiteSpace(expectedBlueprintId) &&
                !string.IsNullOrWhiteSpace(metadata?.AgentBlueprintId) &&
                !string.Equals(metadata.AgentBlueprintId, authoritativeBlueprintId, StringComparison.OrdinalIgnoreCase))
            {
                result.BlueprintIdMismatch = true;
                result.ExpectedBlueprintId = authoritativeBlueprintId;
                result.ActualBlueprintId = metadata.AgentBlueprintId;
                result.IsValid = false;
                result.FailureReason ??=
                    $"Recorded blueprint ID '{metadata.AgentBlueprintId}' in {ChecksumFileName} does not match expected '{authoritativeBlueprintId}'.";
            }

            VerifyManifestBlueprintIds(capturedFiles, authoritativeBlueprintId, result);
        }

        if (result.IsValid)
        {
            foreach (var (fileName, bytes) in capturedFiles)
            {
                result.VerifiedFileContents[fileName] = bytes;
            }
        }

        if (!result.IsValid && string.IsNullOrWhiteSpace(result.FailureReason))
        {
            var reasons = new List<string>();
            if (result.ModifiedFiles.Count > 0)
            {
                reasons.Add($"modified files: {string.Join(", ", result.ModifiedFiles)}");
            }
            if (result.HasRequiredMissingFiles)
            {
                reasons.Add($"missing required files: {string.Join(", ", result.MissingFiles.Where(IsRequiredManifestJsonFile))}");
            }
            if (result.BlueprintIdMismatch)
            {
                reasons.Add($"blueprint ID mismatch (expected '{result.ExpectedBlueprintId}', found '{result.ActualBlueprintId}')");
            }

            result.FailureReason = $"Manifest integrity check failed ({string.Join("; ", reasons)}).";
        }

        return result;
    }

    private static void VerifyManifestBlueprintIds(
        IReadOnlyDictionary<string, byte[]> capturedFiles,
        string expectedBlueprintId,
        ManifestIntegrityResult result)
    {
        if (capturedFiles.TryGetValue("manifest.json", out var manifestBytes))
        {
            try
            {
                var node = JsonNode.Parse(ReadUtf8Text(manifestBytes));
                CheckBlueprintField(node?["id"], expectedBlueprintId, "manifest.json (id)", result);

                if (node?["bots"] is JsonArray bots && bots.Count > 0 && bots[0] is JsonObject botObj)
                {
                    CheckBlueprintField(botObj["botId"], expectedBlueprintId, "manifest.json (bots[0].botId)", result);
                }

                if (node?["copilotAgents"] is JsonObject ca &&
                    ca["customEngineAgents"] is JsonArray cea &&
                    cea.Count > 0 &&
                    cea[0] is JsonObject ceObj)
                {
                    CheckBlueprintField(ceObj["id"], expectedBlueprintId, "manifest.json (copilotAgents.customEngineAgents[0].id)", result);
                }

                if (node?["webApplicationInfo"] is JsonObject webInfo)
                {
                    CheckBlueprintField(webInfo["id"], expectedBlueprintId, "manifest.json (webApplicationInfo.id)", result);
                }
            }
            catch (JsonException ex)
            {
                result.IsValid = false;
                result.FailureReason ??= $"manifest.json is not valid JSON: {ex.Message}";
            }
        }

        if (capturedFiles.TryGetValue("agenticUserTemplateManifest.json", out var templateBytes))
        {
            try
            {
                var node = JsonNode.Parse(ReadUtf8Text(templateBytes));
                CheckBlueprintField(
                    node?["agentIdentityBlueprintId"],
                    expectedBlueprintId,
                    "agenticUserTemplateManifest.json (agentIdentityBlueprintId)",
                    result);
            }
            catch (JsonException ex)
            {
                result.IsValid = false;
                result.FailureReason ??= $"agenticUserTemplateManifest.json is not valid JSON: {ex.Message}";
            }
        }
    }

    private static string ReadUtf8Text(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static void CheckBlueprintField(
        JsonNode? fieldNode,
        string expectedBlueprintId,
        string fieldLabel,
        ManifestIntegrityResult result)
    {
        if (fieldNode is null)
        {
            result.BlueprintIdMismatch = true;
            result.ExpectedBlueprintId ??= expectedBlueprintId;
            result.ActualBlueprintId ??= "(missing)";
            result.IsValid = false;
            result.FailureReason ??=
                $"Required blueprint ID field is missing or null in {fieldLabel}: expected '{expectedBlueprintId}'.";
            return;
        }

        var actual = fieldNode is JsonValue val && val.TryGetValue<string>(out var str) ? str : fieldNode.ToJsonString();
        if (string.IsNullOrWhiteSpace(actual) ||
            !string.Equals(actual, expectedBlueprintId, StringComparison.OrdinalIgnoreCase))
        {
            result.BlueprintIdMismatch = true;
            result.ExpectedBlueprintId ??= expectedBlueprintId;
            result.ActualBlueprintId ??= string.IsNullOrWhiteSpace(actual) ? "(empty)" : actual;
            result.IsValid = false;
            result.FailureReason ??=
                $"Blueprint ID mismatch in {fieldLabel}: expected '{expectedBlueprintId}', found '{result.ActualBlueprintId}'.";
        }
    }
}
