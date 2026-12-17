// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.A365.DevTools.Cli.Commands.SetupSubcommands;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Agents.A365.DevTools.Cli.Models;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Dedup;
using Microsoft.Extensions.Logging;

namespace Microsoft.Agents.A365.DevTools.Cli.Commands;

/// <summary>
/// <c>a365 dedup</c>: sets <c>sourceAgentId</c> on Agent 365 SDK agent registrations from a mapping file so
/// connected-platform sync can remove the duplicate record it created for the same agent (#540).
/// </summary>
public class DedupCommand
{
    public const string NextStepText =
        "Sync each connection in the Microsoft 365 admin center (or wait for its next scheduled sync). " +
        "With duplicate cleanup turned on for your tenant, the sync removes each connected-platform duplicate and keeps the SDK agent.";

    private const string ConfigFileName = "a365.config.json";

    public static Command CreateCommand(
        ILogger logger,
        IConfigService configService,
        GraphApiService graphApiService,
        IDedupBackupWriter? backupWriter = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(configService);
        ArgumentNullException.ThrowIfNull(graphApiService);
        var writer = backupWriter ?? new FileDedupBackupWriter();

        var command = new Command(
            CommandNames.Dedup,
            "Set sourceAgentId on Agent 365 SDK agent registrations from a mapping file so connected-platform sync removes their duplicates. Dry run unless --apply is passed.");

        var mappingOption = new Option<string>(
            "--mapping",
            description: "CSV file with 'sdkRegistrationId' and 'sourceAgentId' columns mapping each SDK agent registration to its platform agent ID.")
        {
            IsRequired = true,
        };

        var applyOption = new Option<bool>(
            "--apply",
            description: "Update the registrations. Without it, only the plan is shown and nothing is changed.");

        var forceOption = new Option<bool>(
            "--force",
            description: "Overwrite a registration's sourceAgentId even when it already has a different value.");

        var tenantIdOption = new Option<string?>(
            "--tenant-id",
            description: $"Microsoft Entra tenant ID. Defaults to 'tenantId' in {ConfigFileName} in the current directory.");

        command.AddOption(mappingOption);
        command.AddOption(applyOption);
        command.AddOption(forceOption);
        command.AddOption(tenantIdOption);

        command.SetHandler(async (System.CommandLine.Invocation.InvocationContext context) =>
        {
            var options = new DedupOptions(
                context.ParseResult.GetValueForOption(mappingOption),
                context.ParseResult.GetValueForOption(tenantIdOption),
                context.ParseResult.GetValueForOption(applyOption),
                context.ParseResult.GetValueForOption(forceOption));

            context.ExitCode = await RunAsync(options, logger, configService, graphApiService, writer, context.GetCancellationToken());
        });

        return command;
    }

    private sealed record DedupOptions(string? MappingPath, string? TenantId, bool Apply, bool Force);

    private sealed record BackupEntry(DedupPlanItem Item, JsonElement Registration);

    private static async Task<int> RunAsync(
        DedupOptions options,
        ILogger logger,
        IConfigService configService,
        GraphApiService graph,
        IDedupBackupWriter backupWriter,
        CancellationToken ct)
    {
        var mappingPath = options.MappingPath?.Trim();
        if (string.IsNullOrEmpty(mappingPath))
        {
            logger.LogError("--mapping requires the path of a CSV mapping file.");
            return 1;
        }

        var rows = await ReadMappingAsync(mappingPath, logger, ct);
        if (rows is null)
            return 1;

        var tenantId = await ResolveTenantIdAsync(options.TenantId, logger, configService, graph);
        if (tenantId is null)
            return 1;

        if (string.IsNullOrWhiteSpace(graph.CustomClientAppId))
        {
            // Same resolution as the config-free setup/cleanup flows: a matching local config's app, else the
            // first-party Agent 365 CLI app (which holds AgentRegistration.ReadWrite.All), else a tenant-owned one.
            var clientAppId = await SetupHelpers.ResolveBootstrapClientAppIdAsync(tenantId, graph, logger, ct, preferLocalConfig: true);
            if (string.IsNullOrWhiteSpace(clientAppId))
            {
                logger.LogError("Couldn't determine the client app to sign in with for tenant {TenantId}.", tenantId);
                return 1;
            }
            graph.CustomClientAppId = clientAppId;
        }

        IReadOnlyList<DedupPlanItem> plan;
        try
        {
            plan = await DedupPlanner.PlanAsync(graph, tenantId, rows, options.Force, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError("Couldn't read the agent registrations: {Message}", ex.Message);
            return 1;
        }

        LogPlan(plan, tenantId, logger);

        var skipped = plan.Count(p => p.Action is not (DedupAction.Set or DedupAction.AlreadySet));
        var toSet = plan.Where(p => p.Action == DedupAction.Set).ToList();

        if (!options.Apply)
        {
            logger.LogInformation("");
            logger.LogInformation("Dry run: no changes made. {Count} registration(s) would be updated.", toSet.Count);
            logger.LogInformation("Run again with --apply to update the registrations.");
            return skipped > 0 ? 1 : 0;
        }

        var failed = 0;
        if (toSet.Count == 0)
        {
            logger.LogInformation("");
            logger.LogInformation("No registrations need updating.");
        }
        else
        {
            var applied = await ApplyAsync(toSet, tenantId, Path.GetFullPath(mappingPath), options.Force, logger, graph, backupWriter, ct);
            if (applied is null)
                return 1;
            failed = applied.Value;
        }

        if (skipped > 0)
        {
            logger.LogWarning("{Count} row(s) were skipped; see the plan above for what to fix.", skipped);
        }

        logger.LogInformation("");
        logger.LogInformation("Next step:");
        logger.LogInformation("{NextStep}", NextStepText);

        return skipped > 0 || failed > 0 ? 1 : 0;
    }

    private static async Task<IReadOnlyList<DedupMappingRow>?> ReadMappingAsync(string mappingPath, ILogger logger, CancellationToken ct)
    {
        string text;
        try
        {
            if (!File.Exists(mappingPath))
            {
                logger.LogError("Mapping file not found: {Path}", mappingPath);
                return null;
            }
            text = await File.ReadAllTextAsync(mappingPath, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            logger.LogError("Couldn't read the mapping file {Path}: {Message}", mappingPath, ex.Message);
            return null;
        }

        var parsed = DedupMapping.Parse(text);
        if (parsed.Errors.Count > 0)
        {
            logger.LogError("The mapping file {Path} has {Count} problem(s). Fix them and run again:", mappingPath, parsed.Errors.Count);
            foreach (var error in parsed.Errors)
            {
                logger.LogError("  {Error}", error);
            }
            return null;
        }

        if (parsed.Rows.Count == 0)
        {
            logger.LogError("No mapping rows found in {Path}.", mappingPath);
            return null;
        }

        return parsed.Rows;
    }

    private static async Task<string?> ResolveTenantIdAsync(string? tenantIdFlag, ILogger logger, IConfigService configService, GraphApiService graph)
    {
        if (!string.IsNullOrWhiteSpace(tenantIdFlag))
            return tenantIdFlag.Trim();

        Agent365Config? config = null;
        try
        {
            config = await configService.LoadAsync(new FileInfo(ConfigFileName).FullName);
        }
        catch (ConfigFileNotFoundException)
        {
            // Reported below together with the blank-tenant case.
        }
        catch (Exception ex)
        {
            logger.LogError("Failed to load configuration: {Message}", ex.Message);
            return null;
        }

        if (config is null || string.IsNullOrWhiteSpace(config.TenantId))
        {
            logger.LogError("Tenant ID required. Pass --tenant-id <tenant-id>, or run from a folder whose {ConfigFile} has 'tenantId'.", ConfigFileName);
            return null;
        }

        // Use the project's cloud endpoints and client app, as the other commands do when they load the config.
        graph.ConfigureCloudEndpoints(config);
        return config.TenantId.Trim();
    }

    private static void LogPlan(IReadOnlyList<DedupPlanItem> plan, string tenantId, ILogger logger)
    {
        logger.LogInformation("Plan for {Count} mapping row(s) in tenant {TenantId}:", plan.Count, tenantId);
        logger.LogInformation("");

        string[] header = ["Line", "SDK registration ID", "Display name", "Current sourceAgentId", "New sourceAgentId", "Action"];
        var table = plan.Select(p => new[]
        {
            p.Row.Line.ToString(CultureInfo.InvariantCulture),
            p.Row.SdkRegistrationId,
            string.IsNullOrWhiteSpace(p.DisplayName) ? "-" : p.DisplayName,
            string.IsNullOrWhiteSpace(p.CurrentSourceAgentId) ? "(empty)" : p.CurrentSourceAgentId,
            p.Row.SourceAgentId,
            DescribeAction(p.Action),
        }).ToList();

        var widths = header.Select((h, i) => Math.Max(h.Length, table.Count == 0 ? 0 : table.Max(r => r[i].Length))).ToArray();
        logger.LogInformation("  {Row}", FormatRow(header, widths));
        logger.LogInformation("  {Row}", FormatRow(widths.Select(w => new string('-', w)).ToArray(), widths));
        foreach (var row in table)
        {
            logger.LogInformation("  {Row}", FormatRow(row, widths));
        }

        var warnings = plan.Where(p => p.UnknownFormatWarning).ToList();
        if (warnings.Count > 0)
            logger.LogInformation("");
        foreach (var item in warnings)
        {
            logger.LogWarning(
                "Line {Line}: sourceAgentId '{SourceAgentId}' doesn't match a known connected-platform ID format. Make sure it's the exact ID the platform's sync uses, or the duplicate won't be removed.",
                item.Row.Line, item.Row.SourceAgentId);
        }
    }

    private static string FormatRow(string[] cells, int[] widths)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < cells.Length; i++)
        {
            if (i > 0) sb.Append("  ");
            sb.Append(i == cells.Length - 1 ? cells[i] : cells[i].PadRight(widths[i]));
        }
        return sb.ToString();
    }

    private static string DescribeAction(DedupAction action) => action switch
    {
        DedupAction.Set => "set",
        DedupAction.AlreadySet => "already set — no change",
        DedupAction.Conflict => "conflict — has a different sourceAgentId; use --force to overwrite",
        DedupAction.NotSdkRegistration => "not an Agent 365 SDK registration (no agentIdentityId) — skipped",
        DedupAction.NotFound => "not found — check the registration ID",
        DedupAction.LookupFailed => "lookup failed — check your sign-in/permissions and retry",
        _ => action.ToString(),
    };

    /// <summary>Backs up, PATCHes and verifies each Set item. Returns the number of failed rows, or null when nothing was changed because the backup failed.</summary>
    private static async Task<int?> ApplyAsync(
        IReadOnlyList<DedupPlanItem> toSet,
        string tenantId,
        string mappingFullPath,
        bool force,
        ILogger logger,
        GraphApiService graph,
        IDedupBackupWriter backupWriter,
        CancellationToken ct)
    {
        logger.LogInformation("");
        var failed = 0;
        var backup = new List<BackupEntry>(toSet.Count);
        foreach (var item in toSet)
        {
            var registration = await TryGetRegistrationAsync(graph, tenantId, item, logger, ct);
            if (registration is null)
            {
                logger.LogError("Line {Line}: couldn't read {RegistrationId} to back it up; it was not changed.", item.Row.Line, item.Row.SdkRegistrationId);
                failed++;
                continue;
            }

            if (!force && ChangedSincePlan(item, registration.Value, out var current))
            {
                logger.LogError(
                    "Line {Line}: {RegistrationId} changed since the plan; re-run. Its sourceAgentId is now '{Current}'; it was not changed.",
                    item.Row.Line, item.Row.SdkRegistrationId, current);
                failed++;
                continue;
            }
            backup.Add(new BackupEntry(item, registration.Value));
        }

        if (backup.Count > 0)
        {
            var backupPath = Path.Combine(
                Path.GetDirectoryName(mappingFullPath) ?? Directory.GetCurrentDirectory(),
                $"{Path.GetFileNameWithoutExtension(mappingFullPath)}.backup-{DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}.json");
            try
            {
                await backupWriter.WriteAsync(backupPath, BuildBackupJson(tenantId, mappingFullPath, backup), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError("Couldn't write the backup file {Path}: {Message}. No registrations were changed.", backupPath, ex.Message);
                return null;
            }
            logger.LogInformation("Backed up {Count} registration(s) to {Path}", backup.Count, backupPath);
        }

        var updated = 0;
        foreach (var entry in backup)
        {
            if (await TryUpdateAsync(graph, tenantId, entry.Item, logger, ct))
                updated++;
            else
                failed++;
        }

        logger.LogInformation("");
        logger.LogInformation("Updated {Updated} of {Total} registration(s).", updated, toSet.Count);
        if (failed > 0)
        {
            logger.LogError("{Failed} registration(s) failed to update; see the errors above. Run the command again to retry them.", failed);
        }
        return failed;
    }

    private static async Task<JsonElement?> TryGetRegistrationAsync(GraphApiService graph, string tenantId, DedupPlanItem item, ILogger logger, CancellationToken ct)
    {
        try
        {
            using var doc = await graph.GetAgentRegistrationAsync(tenantId, item.Row.SdkRegistrationId, ct);
            return doc?.RootElement.Clone();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Line {Line}: reading {RegistrationId} failed: {Message}", item.Row.Line, item.Row.SdkRegistrationId, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// True when the registration now has a sourceAgentId the plan didn't see and that isn't safe to overwrite:
    /// not empty, not the agent identity ID (the SDK default), and not the mapped value.
    /// </summary>
    private static bool ChangedSincePlan(DedupPlanItem item, JsonElement registration, out string? current)
    {
        current = DedupPlanner.GetString(registration, "sourceAgentId")?.Trim();
        if (string.IsNullOrEmpty(current)
            || string.Equals(current, item.CurrentSourceAgentId?.Trim(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(current, item.Row.SourceAgentId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var identityId = DedupPlanner.GetString(registration, "agentIdentityId")?.Trim();
        return !string.Equals(current, identityId, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> TryUpdateAsync(GraphApiService graph, string tenantId, DedupPlanItem item, ILogger logger, CancellationToken ct)
    {
        var row = item.Row;
        try
        {
            if (!await graph.UpdateAgentRegistrationSourceAgentIdAsync(tenantId, row.SdkRegistrationId, row.SourceAgentId, ct))
            {
                logger.LogError("Line {Line}: updating {RegistrationId} failed.", row.Line, row.SdkRegistrationId);
                return false;
            }

            using var after = await graph.GetAgentRegistrationAsync(tenantId, row.SdkRegistrationId, ct);
            var actual = after is null ? null : DedupPlanner.GetString(after.RootElement, "sourceAgentId")?.Trim();
            if (!string.Equals(actual, row.SourceAgentId, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogError(
                    "Line {Line}: couldn't confirm the update of {RegistrationId}; sourceAgentId reads back as '{Actual}'.",
                    row.Line, row.SdkRegistrationId, actual ?? "(unreadable)");
                return false;
            }

            logger.LogInformation("Line {Line}: {RegistrationId} sourceAgentId set to {SourceAgentId}", row.Line, row.SdkRegistrationId, row.SourceAgentId);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // An HttpClient timeout surfaces as TaskCanceledException; count the row as failed and carry on.
            logger.LogError("Line {Line}: updating {RegistrationId} failed: {Message}", row.Line, row.SdkRegistrationId, ex.Message);
            return false;
        }
    }

    private static string BuildBackupJson(string tenantId, string mappingFullPath, IReadOnlyList<BackupEntry> entries)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("tenantId", tenantId);
            json.WriteString("mappingFile", mappingFullPath);
            json.WriteString("createdUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            json.WriteStartArray("registrations");
            foreach (var entry in entries)
            {
                json.WriteStartObject();
                json.WriteNumber("line", entry.Item.Row.Line);
                json.WriteString("sdkRegistrationId", entry.Item.Row.SdkRegistrationId);
                json.WriteString("newSourceAgentId", entry.Item.Row.SourceAgentId);
                json.WritePropertyName("registration");
                entry.Registration.WriteTo(json);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
