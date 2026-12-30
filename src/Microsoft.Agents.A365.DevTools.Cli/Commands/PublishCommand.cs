// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Extensions.Logging;
using System.CommandLine;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Microsoft.Agents.A365.DevTools.Cli.Commands;

/// <summary>
/// Publish command – updates manifest.json IDs based on the agent blueprint ID
/// and packages the manifest files into a zip ready for manual upload.
/// </summary>
public class PublishCommand
{
    /// <summary>
    /// Gets the project directory from config, with fallback to current directory.
    /// </summary>
    private static string GetProjectDirectory(Agent365Config config, ILogger logger)
    {
        var projectPath = config.DeploymentProjectPath;

        if (string.IsNullOrWhiteSpace(projectPath))
        {
            logger.LogWarning("deploymentProjectPath not configured, using current directory. Set this in a365.config.json for portability.");
            return Environment.CurrentDirectory;
        }

        try
        {
            var absolutePath = Path.IsPathRooted(projectPath)
                ? projectPath
                : Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, projectPath));

            if (!Directory.Exists(absolutePath))
            {
                logger.LogWarning("Configured deploymentProjectPath does not exist: {Path}. Using current directory.", absolutePath);
                return Environment.CurrentDirectory;
            }

            return absolutePath;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to resolve deploymentProjectPath: {Path}. Using current directory.", projectPath);
            return Environment.CurrentDirectory;
        }
    }

    public static Command CreateCommand(
        ILogger<PublishCommand> logger,
        IConfigService configService,
        ManifestTemplateService manifestTemplateService,
        IBootstrapConfigResolver? resolver = null,
        IConfirmationProvider? confirmationProvider = null)
    {
        var command = new Command("publish", "Update manifest IDs and create a package for upload to Microsoft 365 Admin Center");

        var agentNameOption = new Option<string?>(
            ["--agent-name", "-n"],
            description: "Agent base name. When provided, no config file is required.");

        var tenantIdOption = new Option<string?>(
            "--tenant-id",
            description: "Azure AD tenant ID. Overrides auto-detection. Use with --agent-name.");

        var dryRunOption = new Option<bool>("--dry-run", "Show changes without writing files or creating the zip");

        var aiTeammateOption = new Option<bool?>(
            "--aiteammate",
            description: "true = AI Teammate agent: setup provisions blueprint and permissions only.\n" +
                        "false = blueprint-only agent: setup auto-creates agent identity SP; no Entra user (default)\n" +
                        "Overrides the aiTeammate field in a365.config.json");

        var useBlueprintOption = new Option<bool>(
            "--use-blueprint",
            description: "Identifies this as a blueprint-based non-DW agent. Registration is handled by 'a365 setup all'.\n" +
                        "Only meaningful with --aiteammate false");

        var approveManifestChangesOption = new Option<bool>(
            "--approve-manifest-changes",
            description: "Approve modified manifest files and re-baseline checksums in non-interactive runs.");

        var verboseOption = new Option<bool>(
            ["--verbose", "-v"],
            description: "Enable verbose logging");

        command.AddOption(agentNameOption);
        command.AddOption(tenantIdOption);
        command.AddOption(dryRunOption);
        command.AddOption(aiTeammateOption);
        command.AddOption(useBlueprintOption);
        command.AddOption(approveManifestChangesOption);
        command.AddOption(verboseOption);

        command.SetHandler(async (System.CommandLine.Invocation.InvocationContext context) =>
        {
            var configFile = new FileInfo("a365.config.json");
            var agentName = context.ParseResult.GetValueForOption(agentNameOption);
            var tenantIdFlag = context.ParseResult.GetValueForOption(tenantIdOption);
            var dryRun = context.ParseResult.GetValueForOption(dryRunOption);
            var aiTeammateFlag = context.ParseResult.GetValueForOption(aiTeammateOption);
            var useBlueprintFlag = context.ParseResult.GetValueForOption(useBlueprintOption);
            var approveManifestChanges = context.ParseResult.GetValueForOption(approveManifestChangesOption);
            _ = context.ParseResult.GetValueForOption(verboseOption);
            var ct = context.GetCancellationToken();
            var effectiveConfirmationProvider = confirmationProvider ?? new ConsoleConfirmationProvider();

            var isNormalExit = false;

            // Dry-run gate: load config read-only via DryRunHelper and reuse it directly so --dry-run
            // never invokes the mutating resolver path (e.g. BackupAndClearStaleConfigAsync).
            Agent365Config? dryRunConfig = null;
            if (dryRun)
            {
                // Never invoke the interactive bootstrap resolver during --dry-run (it can offer to provision a client app);
                // named-agent dry runs fall back to the read-only generic preview.
                dryRunConfig = string.IsNullOrWhiteSpace(agentName)
                    ? await DryRunHelper.TryLoadConfigForDryRunAsync(
                        agentName: null, tenantIdFlag, configFile, resolver, configService, isCleanupMode: true, ct)
                    : null;

                if (dryRunConfig is null)
                {
                    logger.LogInformation("Dry run: a365 publish --dry-run");
                    logger.LogInformation("");
                    logger.LogInformation("Would update manifest.json with blueprint and instance IDs");
                    logger.LogInformation("Would create manifest package zip");
                    logger.LogInformation("");
                    logger.LogInformation("Pass --agent-name <name> or provide a365.config.json to preview specific IDs.");
                    logger.LogInformation("No changes made. Run without --dry-run to proceed.");
                    isNormalExit = true;
                    return;
                }
            }

            try
            {
                Agent365Config config;
                if (dryRun && dryRunConfig is not null)
                {
                    config = dryRunConfig;
                }
                else if (resolver != null)
                {
                    var resolved = await resolver.ResolveAsync(agentName, tenantIdFlag, configFile, isCleanupMode: true, ct);
                    if (resolved is null) { context.ExitCode = 1; return; }
                    config = resolved;
                }
                else
                {
                    config = await configService.LoadAsync(configFile.FullName);
                }

                // Effective agent type: CLI flag > config value > default (AI Teammate agent)
                var isBlueprintAgent =
                    aiTeammateFlag == false ||
                    (!aiTeammateFlag.HasValue && config.IsBlueprintAgent);

                if (isBlueprintAgent)
                {
                    var isBlueprint = useBlueprintFlag || (isBlueprintAgent && config.UseBlueprint == true);

                    if (isBlueprint)
                    {
                        logger.LogInformation("Blueprint-based agent registration is handled by 'a365 setup all'.");
                        logger.LogInformation("Nothing to publish for blueprint-based agents. Run 'a365 setup all' to register.");
                        isNormalExit = true;
                        return;
                    }

                    if (dryRun)
                    {
                        PrintNonDwDryRunPlan(config, logger);
                        isNormalExit = true;
                        return;
                    }

                    // App-based non-DW Phase B not yet implemented — team feedback on dry-run output first.
                    logger.LogError(
                        "App-based non-DW publish (Phase B) is not yet implemented. " +
                        "Run with --dry-run to preview the manifest substitution plan.");
                    context.ExitCode = 1;
                    return;
                }

                // --- AI Teammate agent (default) path ---
                var blueprintId = config.AgentBlueprintId;
                var displayName = config.AgentBlueprintDisplayName;

                if (string.IsNullOrWhiteSpace(blueprintId))
                {
                    logger.LogError("agentBlueprintId missing in configuration. Run 'a365 setup all' first.");
                    return;
                }

                var baseDir = GetProjectDirectory(config, logger);
                var manifestDir = Path.Combine(baseDir, "manifest");
                var manifestPath = Path.Combine(manifestDir, "manifest.json");
                var agenticUserManifestPath = Path.Combine(manifestDir, "agenticUserTemplateManifest.json");

                logger.LogDebug("Project directory: {BaseDir}", baseDir);
                logger.LogDebug("Blueprint ID: {BlueprintId}", blueprintId);

                // Dry-run stays strictly read-only: never create directories, extract templates, or write checksums.
                if (dryRun)
                {
                    var dryManifestSource = File.Exists(manifestPath)
                        ? await File.ReadAllTextAsync(manifestPath, ct)
                        : manifestTemplateService.ReadEmbeddedTemplateText("manifest.json");
                    var dryAgenticSource = File.Exists(agenticUserManifestPath)
                        ? await File.ReadAllTextAsync(agenticUserManifestPath, ct)
                        : manifestTemplateService.ReadEmbeddedTemplateText("agenticUserTemplateManifest.json");

                    if (dryManifestSource is null || dryAgenticSource is null)
                    {
                        logger.LogError("Failed to read manifest templates for dry-run preview.");
                        return;
                    }

                    var dryManifest = UpdateManifestJson(displayName, blueprintId, dryManifestSource);
                    var dryAgentic = UpdateAgenticUserManifestJson(blueprintId, dryAgenticSource);
                    logger.LogInformation("DRY RUN: manifest.json (not saved):\n{Json}", dryManifest);
                    logger.LogInformation("DRY RUN: agenticUserTemplateManifest.json (not saved):\n{Json}", dryAgentic);
                    isNormalExit = true;
                    return;
                }

                Dictionary<string, byte[]> snapshotBytes;
                if (!Directory.Exists(manifestDir))
                {
                    logger.LogInformation("Extracting manifest templates...");
                    FileSecurityHelper.EnsureRestrictedDirectory(manifestDir, logger);

                    if (!manifestTemplateService.ExtractTemplates(manifestDir))
                    {
                        logger.LogError("Failed to extract manifest templates from embedded resources.");
                        return;
                    }

                    snapshotBytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                    foreach (var fileName in ArtifactIntegrityHelper.ManifestSourceFileNames)
                    {
                        var filePath = Path.Combine(manifestDir, fileName);
                        if (File.Exists(filePath))
                        {
                            snapshotBytes[fileName] = await File.ReadAllBytesAsync(filePath, ct);
                        }
                    }
                }
                else
                {
                    // Preserve pre-existing workspace directory ACLs; warn if non-owner writable while still restricting CLI-written files.
                    FileSecurityHelper.WarnIfDirectoryWritableByOthers(manifestDir, logger);
                    FileSecurityHelper.WarnIfOverlyPermissive(manifestPath, logger);
                    FileSecurityHelper.WarnIfOverlyPermissive(agenticUserManifestPath, logger);

                    var priorIntegrity = await ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(
                        manifestDir, expectedBlueprintId: null, includePackageZip: false, logger: logger, cancellationToken: ct);
                    if (priorIntegrity.ChecksumsPresent && !priorIntegrity.IsValid)
                    {
                        logger.LogWarning(
                            "Existing manifest files in '{Dir}' were modified since the last publish: {Reason}",
                            manifestDir, priorIntegrity.FailureReason);

                        var approved = await ConfirmManifestRebaselineAsync(
                            logger,
                            effectiveConfirmationProvider,
                            approveManifestChanges);
                        if (!approved)
                        {
                            return;
                        }
                    }

                    snapshotBytes = new Dictionary<string, byte[]>(priorIntegrity.CapturedFileContents, StringComparer.OrdinalIgnoreCase);
                }

                if (!snapshotBytes.ContainsKey("agenticUserTemplateManifest.json"))
                {
                    if (!manifestTemplateService.EnsureTemplateFile(manifestDir, "agenticUserTemplateManifest.json"))
                    {
                        logger.LogError("Failed to extract agenticUserTemplateManifest.json from embedded resources.");
                        return;
                    }

                    snapshotBytes["agenticUserTemplateManifest.json"] = await File.ReadAllBytesAsync(agenticUserManifestPath, ct);
                }

                if (!snapshotBytes.TryGetValue("manifest.json", out var capturedManifestBytes))
                {
                    logger.LogError("Manifest not found: {Path}", manifestPath);
                    return;
                }

                // Transform the verified/approved in-memory snapshot and hash those exact output bytes
                // so intervening edits to manifests or icons cannot slip into the baseline unapproved.
                var updatedManifest = UpdateManifestJson(displayName, blueprintId, DecodeUtf8WithoutBom(capturedManifestBytes));
                var updatedAgenticUserManifest = UpdateAgenticUserManifestJson(
                    blueprintId,
                    DecodeUtf8WithoutBom(snapshotBytes["agenticUserTemplateManifest.json"]));
                var updatedManifestNode = JsonNode.Parse(updatedManifest);
                var shortName = GetManifestStringValue(updatedManifestNode?["name"]?["short"]);

                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                var updatedManifestBytes = utf8NoBom.GetBytes(updatedManifest);
                var updatedAgenticUserBytes = utf8NoBom.GetBytes(updatedAgenticUserManifest);

                await FileSecurityHelper.WriteAllBytesRestrictedAsync(manifestPath, updatedManifestBytes, logger, ct);
                await FileSecurityHelper.WriteAllBytesRestrictedAsync(agenticUserManifestPath, updatedAgenticUserBytes, logger, ct);
                snapshotBytes["manifest.json"] = updatedManifestBytes;
                snapshotBytes["agenticUserTemplateManifest.json"] = updatedAgenticUserBytes;
                await ArtifactIntegrityHelper.WriteManifestChecksumsFromBytesAsync(
                    manifestDir, blueprintId, snapshotBytes, logger, ct);

                logger.LogInformation("Manifest updated: {Path}", manifestPath);
                logger.LogInformation("");
                logger.LogInformation("Customize before packaging:");
                logger.LogInformation("  version              - increment for republishing (e.g., 1.0.1), must be higher than previous");

                if (string.IsNullOrWhiteSpace(shortName))
                    logger.LogWarning("  name.short           - not set; edit manifest.json to provide a short name (30 chars max) before packaging");
                else if (shortName.Length > 30)
                    logger.LogWarning("  name.short           - EXCEEDS 30 chars ({Length}), currently: \"{Name}\" -- shorten before packaging", shortName.Length, shortName);
                else
                    logger.LogInformation("  name.short           - 30 chars max, currently: \"{Name}\"", shortName);

                logger.LogInformation("  name.full            - displayed in Microsoft 365");
                logger.LogInformation("  description.short    - 1-2 sentences");
                logger.LogInformation("  description.full     - detailed capabilities");
                logger.LogInformation("  developer.*          - name, websiteUrl, privacyUrl");
                logger.LogInformation("  icons                - replace color.png and outline.png with your branding");
                logger.LogInformation("");

                if (!Console.IsInputRedirected)
                {
                    Console.Write("Open manifest in your default editor now? (Y/n): ");
                    var openResponse = Console.ReadLine()?.Trim().ToLowerInvariant();
                    if (openResponse != "n" && openResponse != "no")
                        FileHelper.TryOpenFileInDefaultEditor(manifestPath, logger);

                    Console.Write("Press Enter when you have finished editing the manifest to continue: ");
                    Console.Out.Flush();
                    if (Console.ReadLine() is null)
                        throw new OperationCanceledException();
                    Console.WriteLine();

                    if (!await ValidateAndRefreshPostEditManifestAsync(
                        manifestDir, manifestPath, agenticUserManifestPath, blueprintId, logger, ct))
                    {
                        return;
                    }
                }

                var zipPath = Path.Combine(manifestDir, "manifest.zip");

                if (!await manifestTemplateService.CreateManifestZipAsync(manifestDir, zipPath, blueprintId))
                {
                    logger.LogError("Failed to create manifest package in {Dir}", manifestDir);
                    return;
                }

                var zipSha256 = ArtifactIntegrityHelper.ComputeFileSha256(zipPath);
                logger.LogInformation("Package created: {ZipPath}", zipPath);
                logger.LogInformation("Package SHA-256: {Sha256}", zipSha256);
                logger.LogInformation("");
                logger.LogInformation("To publish: https://admin.microsoft.com > Agents > All agents > Upload custom agent");
                logger.LogInformation("For details: https://learn.microsoft.com/en-us/copilot/microsoft-365/agent-essentials/agent-lifecycle/agent-upload-agents");

                isNormalExit = true;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Publish command failed: {Message}", ex.Message);
            }
            finally
            {
                if (!isNormalExit)
                {
                    context.ExitCode = 1;
                }
            }
        });

        return command;
    }

    internal static async Task<bool> ConfirmManifestRebaselineAsync(
        ILogger logger,
        IConfirmationProvider? confirmationProvider,
        bool approveManifestChanges)
    {
        if (approveManifestChanges)
        {
            logger.LogInformation("Modified manifest files approved via --approve-manifest-changes.");
            return true;
        }

        var canPrompt = confirmationProvider is not null &&
            (confirmationProvider is not ConsoleConfirmationProvider || !Console.IsInputRedirected);

        if (canPrompt)
        {
            var approved = await confirmationProvider!
                .ConfirmAsync("Existing manifest files were modified since the last publish. Re-baseline checksums and continue? [y/N]: ")
                .ConfigureAwait(false);
            if (!approved)
            {
                logger.LogError("Publish aborted because modified manifest files were not approved.");
                return false;
            }

            return true;
        }

        logger.LogError(
            "Publish aborted: existing manifest files do not match recorded checksums in non-interactive mode. " +
            "Review the modified files and re-run interactively or pass --approve-manifest-changes.");
        return false;
    }

    internal static async Task<bool> ValidateAndRefreshPostEditManifestAsync(
        string manifestDir,
        string manifestPath,
        string agenticUserManifestPath,
        string blueprintId,
        ILogger logger,
        CancellationToken ct = default)
    {
        // Re-verify required manifest JSON files, valid JSON structure, and bound blueprint IDs after interactive edits.
        var postEditIntegrity = await ArtifactIntegrityHelper.VerifyManifestIntegrityAsync(
            manifestDir,
            expectedBlueprintId: blueprintId,
            includePackageZip: false,
            logger: logger,
            cancellationToken: ct,
            verifyFileChecksums: false).ConfigureAwait(false);

        if (!postEditIntegrity.IsValid ||
            postEditIntegrity.HasRequiredMissingFiles ||
            postEditIntegrity.BlueprintIdMismatch)
        {
            logger.LogError(
                "Manifest validation failed after editing ({Reason}). Packaging aborted.",
                postEditIntegrity.FailureReason);
            return false;
        }

        FileSecurityHelper.RestrictFilePermissions(manifestPath, logger);
        FileSecurityHelper.RestrictFilePermissions(agenticUserManifestPath, logger);
        await ArtifactIntegrityHelper.WriteManifestChecksumsFromBytesAsync(
            manifestDir, blueprintId, postEditIntegrity.VerifiedFileContents, logger, ct).ConfigureAwait(false);
        return true;
    }

    private static void PrintNonDwDryRunPlan(Models.Agent365Config config, ILogger logger)
    {
        var clientAppId = !string.IsNullOrWhiteSpace(config.ClientAppId)
            ? config.ClientAppId
            : "<clientAppId — run setup first>";

        var webAppDomain = "<host>.azurewebsites.net";

        logger.LogInformation("Non-DW Publish Plan (dry run — no files will be written)");
        logger.LogInformation("");
        logger.LogInformation("  Source of truth   : ClientAppId = {ClientAppId}", clientAppId);
        logger.LogInformation("");
        logger.LogInformation("  Fields to substitute:");
        logger.LogInformation("    id                                     -> {ClientAppId}", clientAppId);
        logger.LogInformation("    bots[0].botId                          -> {ClientAppId}", clientAppId);
        logger.LogInformation("    copilotAgents.customEngineAgents[0].id -> {ClientAppId}", clientAppId);
        logger.LogInformation("    validDomains[1]                        -> {Domain}", webAppDomain);
        logger.LogInformation("    webApplicationInfo.id                  -> {ClientAppId}", clientAppId);
        logger.LogInformation("    webApplicationInfo.resource            -> api://botid-{ClientAppId}", clientAppId);
        logger.LogInformation("");
        logger.LogInformation("  Zip contents:");
        logger.LogInformation("    manifest.json");
        logger.LogInformation("    color.png");
        logger.LogInformation("    outline.png");
        logger.LogInformation("");
        logger.LogInformation("Run without --dry-run to write the manifest files and create the zip.");
    }

    private static string DecodeUtf8WithoutBom(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string UpdateManifestJson(string? displayName, string blueprintId, string manifestText)
    {
        var node = JsonNode.Parse(manifestText) ?? new JsonObject();

        node["id"] = blueprintId;

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            if (node["name"] is not JsonObject nameObj)
            {
                nameObj = new JsonObject();
                node["name"] = nameObj;
            }

            SetManifestNameDefault(nameObj, "short", "Your Agent Name", displayName);
            SetManifestNameDefault(nameObj, "full", "Your Agent Full Name", displayName);
        }

        if (node["bots"] is JsonArray bots && bots.Count > 0 && bots[0] is JsonObject botObj)
            botObj["botId"] = blueprintId;

        if (node["webApplicationInfo"] is JsonObject webInfo)
        {
            webInfo["id"] = blueprintId;
            webInfo["resource"] = $"api://{blueprintId}";
        }

        if (node["copilotAgents"] is JsonObject ca && ca["customEngineAgents"] is JsonArray cea && cea.Count > 0 && cea[0] is JsonObject ceObj)
            ceObj["id"] = blueprintId;

        return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static void SetManifestNameDefault(
        JsonObject name,
        string propertyName,
        string templateValue,
        string displayName)
    {
        var currentValue = GetManifestStringValue(name[propertyName]);

        if (string.IsNullOrWhiteSpace(currentValue) ||
            string.Equals(currentValue, templateValue, StringComparison.Ordinal))
        {
            name[propertyName] = displayName;
        }
    }

    private static string? GetManifestStringValue(JsonNode? node)
        => node is JsonValue valueNode &&
           valueNode.TryGetValue<string>(out var value)
            ? value
            : null;

    private static string UpdateAgenticUserManifestJson(string blueprintId, string contents)
    {
        var node = JsonNode.Parse(contents) ?? new JsonObject();
        node["agentIdentityBlueprintId"] = blueprintId;
        return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
