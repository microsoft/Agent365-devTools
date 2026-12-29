// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Extensions.Logging;

namespace Microsoft.Agents.A365.DevTools.Cli.Services;

/// <summary>
/// Service for managing manifest templates embedded in the CLI binary.
/// Handles extraction, customization, and packaging of manifest files.
/// </summary>
public class ManifestTemplateService
{
    private readonly ILogger<ManifestTemplateService> _logger;
    private const string ResourcePrefix = "Microsoft.Agents.A365.DevTools.Cli.Templates.";

    public ManifestTemplateService(ILogger<ManifestTemplateService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Extracts embedded manifest templates to a working directory.
    /// </summary>
    /// <param name="workingDirectory">Directory to extract templates to</param>
    /// <returns>True if extraction succeeded</returns>
    public bool ExtractTemplates(string workingDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        try
        {
            FileSecurityHelper.EnsureRestrictedDirectory(workingDirectory, _logger);

            var assembly = Assembly.GetExecutingAssembly();
            var resourceNames = ArtifactIntegrityHelper.ManifestSourceFileNames;

            foreach (var resourceName in resourceNames)
            {
                var fullResourceName = $"{ResourcePrefix}{resourceName}";
                using var stream = assembly.GetManifestResourceStream(fullResourceName);
                
                if (stream == null)
                {
                    _logger.LogError("Embedded resource not found: {Resource}", fullResourceName);
                    return false;
                }

                var targetPath = Path.Combine(workingDirectory, resourceName);
                using var fileStream = FileSecurityHelper.CreateRestrictedFileStream(targetPath, FileMode.Create, FileAccess.Write, _logger);
                stream.CopyTo(fileStream);
                
                _logger.LogDebug("Extracted template: {File}", resourceName);
            }

            ArtifactIntegrityHelper.WriteManifestChecksums(workingDirectory, agentBlueprintId: null, resourceNames, _logger);
            _logger.LogInformation("Extracted manifest templates to {Directory}", workingDirectory);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to extract manifest templates");
            return false;
        }
    }

    /// <summary>
    /// Reads an allowlisted embedded template file into memory without writing to disk (used for dry-run previews).
    /// </summary>
    public string? ReadEmbeddedTemplateText(string fileName)
    {
        if (!ArtifactIntegrityHelper.IsAllowedTemplateFileName(fileName))
        {
            _logger.LogError("Invalid manifest template file name: {File}", fileName);
            return null;
        }

        var fullResourceName = $"{ResourcePrefix}{fileName}";
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(fullResourceName);
        if (stream == null)
        {
            _logger.LogError("Embedded resource not found: {Resource}", fullResourceName);
            return null;
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Extracts a single embedded template file to the working directory only if it does not already exist.
    /// Existing files are not overwritten, preserving any user customizations or previously applied blueprint IDs.
    /// Use this method to recover missing files from a manifest directory created by an older CLI version
    /// or a partial previous run, without disturbing other files in the directory.
    /// </summary>
    /// <param name="workingDirectory">Directory to extract the template to</param>
    /// <param name="fileName">Name of the embedded template file (e.g., "agenticUserTemplateManifest.json")</param>
    /// <returns>True if the file already exists or was successfully extracted</returns>
    public bool EnsureTemplateFile(string workingDirectory, string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        if (!ArtifactIntegrityHelper.IsAllowedTemplateFileName(fileName))
        {
            _logger.LogError("Invalid manifest template file name: {File}", fileName);
            return false;
        }

        var targetPath = Path.Combine(workingDirectory, fileName);
        if (File.Exists(targetPath))
        {
            return true;
        }

        try
        {
            if (!Directory.Exists(workingDirectory))
            {
                FileSecurityHelper.EnsureRestrictedDirectory(workingDirectory, _logger);
            }

            var fullResourceName = $"{ResourcePrefix}{fileName}";
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(fullResourceName);

            if (stream == null)
            {
                _logger.LogError("Embedded resource not found: {Resource}", fullResourceName);
                return false;
            }

            using (var fileStream = FileSecurityHelper.CreateRestrictedFileStream(targetPath, FileMode.Create, FileAccess.Write, _logger))
            {
                stream.CopyTo(fileStream);
            }

            if (File.Exists(Path.Combine(workingDirectory, ArtifactIntegrityHelper.ChecksumFileName)))
            {
                ArtifactIntegrityHelper.RecordArtifactChecksum(workingDirectory, fileName, logger: _logger);
            }

            _logger.LogDebug("Extracted template: {File}", fileName);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to extract template file {File}", fileName);
            return false;
        }
    }

    /// <summary>
    /// Updates manifest files with agent-specific identifiers.
    /// Returns false without modifying files when existing checksums fail verification and <paramref name="approveManifestChanges"/> is false.
    /// </summary>
    /// <param name="workingDirectory">Directory containing extracted templates</param>
    /// <param name="blueprintId">Agent blueprint ID to inject</param>
    /// <param name="agentDisplayName">Display name for the agent (optional)</param>
    /// <param name="approveManifestChanges">True to allow re-baselining when existing checksums do not match</param>
    /// <returns>True if update succeeded</returns>
    public async Task<bool> UpdateManifestIdentifiersAsync(
        string workingDirectory,
        string blueprintId,
        string? agentDisplayName = null,
        bool approveManifestChanges = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(blueprintId);

        try
        {
            if (!Directory.Exists(workingDirectory))
            {
                FileSecurityHelper.EnsureRestrictedDirectory(workingDirectory, _logger);
            }
            else
            {
                FileSecurityHelper.WarnIfDirectoryWritableByOthers(workingDirectory, _logger);
            }

            // Update manifest.json
            var manifestPath = Path.Combine(workingDirectory, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                _logger.LogError("Manifest file not found at {Path}", manifestPath);
                return false;
            }

            var priorIntegrity = await ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(
                workingDirectory, expectedBlueprintId: null, includePackageZip: false, logger: _logger);
            if (priorIntegrity.ChecksumsPresent && !priorIntegrity.IsValid)
            {
                if (!approveManifestChanges)
                {
                    _logger.LogError(
                        "Manifest integrity verification failed before updating identifiers ({Reason}). " +
                        "Approve the modified manifest files (for example via 'a365 publish --approve-manifest-changes') to re-baseline.",
                        priorIntegrity.FailureReason);
                    return false;
                }

                _logger.LogWarning(
                    "Existing manifest files were modified since the last CLI write ({Reason}); re-baselining because changes were approved.",
                    priorIntegrity.FailureReason);
            }

            var snapshotBytes = new Dictionary<string, byte[]>(priorIntegrity.CapturedFileContents, StringComparer.OrdinalIgnoreCase);
            if (!snapshotBytes.TryGetValue("manifest.json", out var capturedManifestBytes))
            {
                _logger.LogError("Manifest file not found at {Path}", manifestPath);
                return false;
            }

            var manifestText = DecodeUtf8WithoutBom(capturedManifestBytes);
            var manifestNode = JsonNode.Parse(manifestText) ?? new JsonObject();

            // Update top-level id
            manifestNode["id"] = blueprintId;

            // Update name if provided
            if (!string.IsNullOrWhiteSpace(agentDisplayName))
            {
                if (manifestNode["name"] is not JsonObject nameObj)
                {
                    nameObj = new JsonObject();
                    manifestNode["name"] = nameObj;
                }
                else
                {
                    nameObj = (JsonObject)manifestNode["name"]!;
                }

                nameObj["short"] = agentDisplayName;
                nameObj["full"] = agentDisplayName;
                _logger.LogInformation("Updated manifest name to: {Name}", agentDisplayName);
            }

            // Update bots[0].botId
            if (manifestNode["bots"] is JsonArray bots && bots.Count > 0 && bots[0] is JsonObject botObj)
            {
                botObj["botId"] = blueprintId;
            }

            // Update copilotAgents.customEngineAgents[0].id
            if (manifestNode["copilotAgents"] is JsonObject ca && 
                ca["customEngineAgents"] is JsonArray cea && 
                cea.Count > 0 && 
                cea[0] is JsonObject ceObj)
            {
                ceObj["id"] = blueprintId;
            }

            // Update webApplicationInfo.id (and resource) when present so binding checks stay consistent with PublishCommand.
            if (manifestNode["webApplicationInfo"] is JsonObject webInfo)
            {
                webInfo["id"] = blueprintId;
                webInfo["resource"] = $"api://{blueprintId}";
            }

            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var updatedManifest = manifestNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            var updatedManifestBytes = utf8NoBom.GetBytes(updatedManifest);
            await FileSecurityHelper.WriteAllBytesRestrictedAsync(manifestPath, updatedManifestBytes, _logger);
            snapshotBytes["manifest.json"] = updatedManifestBytes;
            _logger.LogInformation("Updated manifest.json with blueprint ID: {Id}", blueprintId);

            // Update agenticUserTemplateManifest.json from the captured snapshot
            var templateManifestPath = Path.Combine(workingDirectory, "agenticUserTemplateManifest.json");
            if (!snapshotBytes.TryGetValue("agenticUserTemplateManifest.json", out var capturedTemplateBytes))
            {
                _logger.LogError("Template manifest file not found at {Path}", templateManifestPath);
                return false;
            }

            var templateText = DecodeUtf8WithoutBom(capturedTemplateBytes);
            var templateNode = JsonNode.Parse(templateText) ?? new JsonObject();

            // Update agentIdentityBlueprintId (this replaces the old webApplicationInfo.id logic)
            templateNode["agentIdentityBlueprintId"] = blueprintId;

            var updatedTemplate = templateNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            var updatedTemplateBytes = utf8NoBom.GetBytes(updatedTemplate);
            await FileSecurityHelper.WriteAllBytesRestrictedAsync(templateManifestPath, updatedTemplateBytes, _logger);
            snapshotBytes["agenticUserTemplateManifest.json"] = updatedTemplateBytes;
            _logger.LogInformation("Updated agenticUserTemplateManifest.json with agentIdentityBlueprintId: {Id}", blueprintId);

            await ArtifactIntegrityHelper.WriteManifestChecksumsFromBytesAsync(
                workingDirectory, blueprintId, snapshotBytes, _logger);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update manifest identifiers");
            return false;
        }
    }

    private static string DecodeUtf8WithoutBom(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Verifies manifest artifact SHA-256 checksums and blueprint ID consistency.
    /// </summary>
    public virtual Task<ManifestIntegrityResult> VerifyManifestIntegrityAsync(
        string workingDirectory,
        string? expectedBlueprintId = null,
        bool includePackageZip = false) =>
        ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(
            workingDirectory, expectedBlueprintId, includePackageZip, _logger);

    /// <summary>
    /// Creates a zip archive containing all manifest files after verifying artifact integrity.
    /// </summary>
    /// <param name="workingDirectory">Directory containing manifest files</param>
    /// <param name="outputZipPath">Path where zip file should be created</param>
    /// <returns>True if zip creation succeeded</returns>
    public virtual Task<bool> CreateManifestZipAsync(string workingDirectory, string outputZipPath) =>
        CreateManifestZipAsync(workingDirectory, outputZipPath, expectedBlueprintId: null);

    /// <summary>
    /// Creates a zip archive containing all manifest files after verifying artifact integrity and blueprint ID binding.
    /// </summary>
    public virtual async Task<bool> CreateManifestZipAsync(
        string workingDirectory,
        string outputZipPath,
        string? expectedBlueprintId)
    {
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
            ArgumentException.ThrowIfNullOrWhiteSpace(outputZipPath);

            var integrity = await VerifyManifestIntegrityAsync(
                workingDirectory,
                expectedBlueprintId: expectedBlueprintId,
                includePackageZip: false);

            if (!integrity.IsValid)
            {
                _logger.LogError(
                    "Manifest integrity verification failed before packaging: {Reason} Re-run 'a365 publish' to regenerate trusted manifest artifacts.",
                    integrity.FailureReason);
                return false;
            }

            if (integrity.MissingFiles.Count > 0)
            {
                _logger.LogWarning(
                    "Recorded manifest asset(s) are missing: {Files}",
                    string.Join(", ", integrity.MissingFiles));
            }

            if (File.Exists(outputZipPath))
            {
                File.Delete(outputZipPath);
            }

            var filesToZip = ArtifactIntegrityHelper.ManifestSourceFileNames;

            await using (var zipStream = FileSecurityHelper.CreateRestrictedFileStream(
                outputZipPath, FileMode.Create, FileAccess.ReadWrite, _logger))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                foreach (var fileName in filesToZip)
                {
                    // Write the exact bytes verified above instead of reopening from disk to prevent verify-then-zip TOCTOU.
                    if (!integrity.VerifiedFileContents.TryGetValue(fileName, out var verifiedBytes))
                    {
                        _logger.LogWarning("Skipping missing file: {File}", fileName);
                        continue;
                    }

                    var entry = archive.CreateEntry(fileName, CompressionLevel.Optimal);
                    await using var entryStream = entry.Open();
                    await entryStream.WriteAsync(verifiedBytes);

                    _logger.LogDebug("Added {File} to manifest.zip", fileName);
                }
            }

            var zipSha256 = ArtifactIntegrityHelper.ComputeFileSha256(outputZipPath);
            var fullWorkingDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory));
            var fullZipDir = Path.TrimEndingDirectorySeparator(
                Path.GetDirectoryName(Path.GetFullPath(outputZipPath)) ?? string.Empty);

            if (string.Equals(fullWorkingDir, fullZipDir, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFileName(outputZipPath), "manifest.zip", StringComparison.OrdinalIgnoreCase))
            {
                await ArtifactIntegrityHelper.RecordArtifactChecksumAsync(
                    workingDirectory, "manifest.zip", expectedBlueprintId, _logger);
            }

            _logger.LogDebug("Created manifest archive: {ZipPath} (SHA-256: {Sha256})", outputZipPath, zipSha256);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create manifest zip");
            return false;
        }
    }

    /// <summary>
    /// Validates that all required embedded resources are present in the assembly.
    /// </summary>
    /// <returns>True if all resources are present</returns>
    public bool ValidateEmbeddedResources()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var requiredResources = new[]
        {
            $"{ResourcePrefix}manifest.json",
            $"{ResourcePrefix}agenticUserTemplateManifest.json",
            $"{ResourcePrefix}color.png",
            $"{ResourcePrefix}outline.png"
        };

        var allResources = assembly.GetManifestResourceNames();
        var missingResources = requiredResources.Where(r => !allResources.Contains(r)).ToList();

        if (missingResources.Any())
        {
            _logger.LogError("Missing embedded resources: {Resources}", string.Join(", ", missingResources));
            return false;
        }

        _logger.LogDebug("All required embedded resources validated");
        return true;
    }

    /// <summary>
    /// Checks if a manifest directory exists and validates its format.
    /// </summary>
    /// <param name="projectPath">Project root path</param>
    /// <param name="manifestDirectory">Output parameter with manifest directory path if found</param>
    /// <returns>True if valid manifest directory exists</returns>
    public bool TryGetExistingManifestDirectory(string projectPath, out string? manifestDirectory)
    {
        manifestDirectory = null;

        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
        {
            return false;
        }

        var manifestDir = Path.Combine(projectPath, "manifest");
        if (!Directory.Exists(manifestDir))
        {
            return false;
        }

        manifestDirectory = manifestDir;
        return true;
    }

    /// <summary>
    /// Validates that existing manifest files have required structure for updates.
    /// </summary>
    /// <param name="manifestDirectory">Directory containing manifest files</param>
    /// <returns>True if manifest is compatible with CLI updates</returns>
    public async Task<bool> ValidateManifestFormatAsync(string manifestDirectory)
    {
        try
        {
            var manifestPath = Path.Combine(manifestDirectory, "manifest.json");
            var templatePath = Path.Combine(manifestDirectory, "agenticUserTemplateManifest.json");

            // Check manifest.json exists
            if (!File.Exists(manifestPath))
            {
                _logger.LogError("manifest.json not found in {Directory}", manifestDirectory);
                return false;
            }

            // Validate manifest.json structure
            var manifestText = await File.ReadAllTextAsync(manifestPath);
            var manifestDoc = JsonDocument.Parse(manifestText);
            var root = manifestDoc.RootElement;

            // Check for required top-level properties
            if (!root.TryGetProperty("id", out _))
            {
                _logger.LogError("manifest.json missing required 'id' property");
                return false;
            }

            // Check agenticUserTemplateManifest.json if it exists
            if (File.Exists(templatePath))
            {
                var templateText = await File.ReadAllTextAsync(templatePath);
                var templateDoc = JsonDocument.Parse(templateText);
                var templateRoot = templateDoc.RootElement;

                if (!templateRoot.TryGetProperty("agentIdentityBlueprintId", out _))
                {
                    _logger.LogError("agenticUserTemplateManifest.json missing required 'agentIdentityBlueprintId' property");
                    return false;
                }
            }
            else
            {
                _logger.LogWarning("agenticUserTemplateManifest.json not found. Will be created from template.");
            }

            _logger.LogInformation("Manifest format validation passed");
            return true;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Invalid JSON format in manifest files");
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to validate manifest format");
            return false;
        }
    }

    /// <summary>
    /// Copies existing manifest files to working directory, supplementing with templates as needed.
    /// </summary>
    /// <param name="sourceManifestDirectory">Source manifest directory</param>
    /// <param name="workingDirectory">Destination working directory</param>
    /// <returns>True if copy succeeded</returns>
    public async Task<bool> CopyAndSupplementManifestAsync(string sourceManifestDirectory, string workingDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceManifestDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        try
        {
            FileSecurityHelper.EnsureRestrictedDirectory(workingDirectory, _logger);

            var assembly = Assembly.GetExecutingAssembly();

            // Copy or extract each required file
            var files = ArtifactIntegrityHelper.ManifestSourceFileNames;

            foreach (var fileName in files)
            {
                var sourcePath = Path.Combine(sourceManifestDirectory, fileName);
                var destPath = Path.Combine(workingDirectory, fileName);

                if (File.Exists(sourcePath))
                {
                    FileSecurityHelper.CopyFileRestricted(sourcePath, destPath, overwrite: true, _logger);
                    _logger.LogInformation("Copied existing file: {File}", fileName);
                }
                else
                {
                    // Extract from embedded resources
                    var fullResourceName = $"{ResourcePrefix}{fileName}";
                    using var stream = assembly.GetManifestResourceStream(fullResourceName);

                    if (stream == null)
                    {
                        _logger.LogError("Embedded resource not found: {Resource}", fullResourceName);
                        return false;
                    }

                    using var fileStream = FileSecurityHelper.CreateRestrictedFileStream(destPath, FileMode.Create, FileAccess.Write, _logger);
                    await stream.CopyToAsync(fileStream);
                    _logger.LogInformation("Created from template: {File}", fileName);
                }
            }

            await ArtifactIntegrityHelper.WriteManifestChecksumsAsync(workingDirectory, agentBlueprintId: null, files, _logger);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to copy and supplement manifest files");
            return false;
        }
    }
}
