// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using Microsoft.Agents.A365.DevTools.Cli.Constants;

namespace Microsoft.Agents.A365.DevTools.Cli.Services.Dedup;

/// <summary>What <c>a365 dedup</c> will do with one mapping row.</summary>
public enum DedupAction
{
    /// <summary>The registration's sourceAgentId will be set to the mapped value.</summary>
    Set,

    /// <summary>The registration already has the mapped sourceAgentId (ignoring case); nothing to do.</summary>
    AlreadySet,

    /// <summary>The registration has a different, non-default sourceAgentId; skipped unless forced.</summary>
    Conflict,

    /// <summary>The registration has no agentIdentityId, so it is not an Agent 365 SDK registration.</summary>
    NotSdkRegistration,

    /// <summary>Graph reports the registration does not exist (404).</summary>
    NotFound,

    /// <summary>The registration could not be read (auth or transient error); its state is unknown.</summary>
    LookupFailed,
}

/// <summary>The planned action for one mapping row, with the registration's current values when it could be read.</summary>
public sealed record DedupPlanItem(
    DedupMappingRow Row,
    DedupAction Action,
    string? DisplayName,
    string? CurrentSourceAgentId,
    bool UnknownFormatWarning);

/// <summary>Reads each mapped agent registration from Graph and classifies the row into a <see cref="DedupAction"/>.</summary>
public static class DedupPlanner
{
    public static async Task<IReadOnlyList<DedupPlanItem>> PlanAsync(
        GraphApiService graph,
        string tenantId,
        IReadOnlyList<DedupMappingRow> rows,
        bool force,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentNullException.ThrowIfNull(rows);

        var items = new List<DedupPlanItem>(rows.Count);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            items.Add(await PlanRowAsync(graph, tenantId, row, force, ct));
        }
        return items;
    }

    private static async Task<DedupPlanItem> PlanRowAsync(
        GraphApiService graph,
        string tenantId,
        DedupMappingRow row,
        bool force,
        CancellationToken ct)
    {
        var unknownFormat = !SourcePlatforms.LooksLikeKnownSourceAgentId(row.SourceAgentId);

        using var registration = await graph.GetAgentRegistrationAsync(tenantId, row.SdkRegistrationId, ct);
        if (registration is null)
        {
            // GET returns null for both 404 and failures; only a confirmed 404 counts as not found.
            var exists = await graph.AgentRegistrationExistsAsync(tenantId, row.SdkRegistrationId, ct);
            var missingAction = exists == false ? DedupAction.NotFound : DedupAction.LookupFailed;
            return new DedupPlanItem(row, missingAction, null, null, unknownFormat);
        }

        var root = registration.RootElement;
        var displayName = GetString(root, "displayName");
        var current = GetString(root, "sourceAgentId");
        var identityId = GetString(root, "agentIdentityId");

        var action = Classify(row.SourceAgentId, current?.Trim(), identityId?.Trim(), force);
        return new DedupPlanItem(row, action, displayName, current, unknownFormat);
    }

    private static DedupAction Classify(string mapped, string? current, string? identityId, bool force)
    {
        if (string.IsNullOrEmpty(identityId))
            return DedupAction.NotSdkRegistration;

        if (string.Equals(current, mapped, StringComparison.OrdinalIgnoreCase))
            return DedupAction.AlreadySet;

        // An empty value or the SDK's default (the agent identity ID) is safe to overwrite.
        var hasOtherValue = !string.IsNullOrEmpty(current)
            && !string.Equals(current, identityId, StringComparison.OrdinalIgnoreCase);

        return hasOtherValue && !force ? DedupAction.Conflict : DedupAction.Set;
    }

    /// <summary>Returns the string value of a top-level property, or null when it is missing or not a string.</summary>
    internal static string? GetString(JsonElement root, string propertyName) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(propertyName, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
