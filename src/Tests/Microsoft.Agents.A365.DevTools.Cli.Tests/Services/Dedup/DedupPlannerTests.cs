// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Dedup;
using NSubstitute;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Services.Dedup;

public class DedupPlannerTests
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string RegId = "reg-1";
    private const string IdentityId = "22222222-2222-2222-2222-222222222222";
    private const string Mapped = "ocid1.genaiagent.oc1.abc";

    private readonly GraphApiService _graph = Substitute.For<GraphApiService>();

    private static DedupMappingRow Row(string sourceAgentId = Mapped) => new(2, RegId, sourceAgentId);

    private void SetupRegistration(object registration) =>
        _graph.GetAgentRegistrationAsync(Tenant, RegId, Arg.Any<CancellationToken>())
            .Returns(_ => JsonDocument.Parse(JsonSerializer.Serialize(registration)));

    private async Task<DedupPlanItem> PlanSingleAsync(DedupMappingRow row, bool force = false)
    {
        var plan = await DedupPlanner.PlanAsync(_graph, Tenant, [row], force, CancellationToken.None);
        return plan.Should().ContainSingle().Subject;
    }

    [Fact]
    public async Task PlanAsync_SourceAgentIdEmpty_IsSet()
    {
        SetupRegistration(new { id = RegId, displayName = "My agent", agentIdentityId = IdentityId, sourceAgentId = (string?)null });

        var item = await PlanSingleAsync(Row());

        item.Action.Should().Be(DedupAction.Set);
        item.DisplayName.Should().Be("My agent");
        item.CurrentSourceAgentId.Should().BeNull();
        item.UnknownFormatWarning.Should().BeFalse();
        item.Row.Should().Be(Row());
    }

    [Fact]
    public async Task PlanAsync_SourceAgentIdEqualsIdentityId_IsSet()
    {
        SetupRegistration(new { id = RegId, displayName = "My agent", agentIdentityId = IdentityId, sourceAgentId = IdentityId.ToUpperInvariant() });

        var item = await PlanSingleAsync(Row());

        item.Action.Should().Be(DedupAction.Set);
        item.CurrentSourceAgentId.Should().Be(IdentityId.ToUpperInvariant());
    }

    [Fact]
    public async Task PlanAsync_SourceAgentIdAlreadyMappedIgnoringCase_IsAlreadySet()
    {
        SetupRegistration(new { id = RegId, displayName = "My agent", agentIdentityId = IdentityId, sourceAgentId = Mapped.ToUpperInvariant() });

        var item = await PlanSingleAsync(Row());

        item.Action.Should().Be(DedupAction.AlreadySet);
    }

    [Fact]
    public async Task PlanAsync_SourceAgentIdDiffers_IsConflict()
    {
        SetupRegistration(new { id = RegId, displayName = "My agent", agentIdentityId = IdentityId, sourceAgentId = "arn:aws:bedrock:other" });

        var item = await PlanSingleAsync(Row());

        item.Action.Should().Be(DedupAction.Conflict);
        item.CurrentSourceAgentId.Should().Be("arn:aws:bedrock:other");
    }

    [Fact]
    public async Task PlanAsync_SourceAgentIdDiffersWithForce_IsSet()
    {
        SetupRegistration(new { id = RegId, displayName = "My agent", agentIdentityId = IdentityId, sourceAgentId = "arn:aws:bedrock:other" });

        var item = await PlanSingleAsync(Row(), force: true);

        item.Action.Should().Be(DedupAction.Set);
        item.CurrentSourceAgentId.Should().Be("arn:aws:bedrock:other");
    }

    [Fact]
    public async Task PlanAsync_NoAgentIdentityId_IsNotSdkRegistration()
    {
        SetupRegistration(new { id = RegId, displayName = "Synced agent", sourceAgentId = "arn:aws:bedrock:x", originatingStore = "AmazonBedrock" });

        var item = await PlanSingleAsync(Row());

        item.Action.Should().Be(DedupAction.NotSdkRegistration);
        item.DisplayName.Should().Be("Synced agent");
    }

    [Fact]
    public async Task PlanAsync_GetReturnsNullAndRegistrationDoesNotExist_IsNotFound()
    {
        _graph.GetAgentRegistrationAsync(Tenant, RegId, Arg.Any<CancellationToken>()).Returns((JsonDocument?)null);
        _graph.AgentRegistrationExistsAsync(Tenant, RegId, Arg.Any<CancellationToken>()).Returns(false);

        var item = await PlanSingleAsync(Row());

        item.Action.Should().Be(DedupAction.NotFound);
        item.DisplayName.Should().BeNull();
        item.CurrentSourceAgentId.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public async Task PlanAsync_GetReturnsNullAndExistenceUnknownOrTrue_IsLookupFailed(bool? exists)
    {
        _graph.GetAgentRegistrationAsync(Tenant, RegId, Arg.Any<CancellationToken>()).Returns((JsonDocument?)null);
        _graph.AgentRegistrationExistsAsync(Tenant, RegId, Arg.Any<CancellationToken>()).Returns(exists);

        var item = await PlanSingleAsync(Row());

        item.Action.Should().Be(DedupAction.LookupFailed);
    }

    [Fact]
    public async Task PlanAsync_UnknownSourceAgentIdFormat_SetsWarning()
    {
        SetupRegistration(new { id = RegId, displayName = "My agent", agentIdentityId = IdentityId });

        var item = await PlanSingleAsync(Row("ABCDEFGHIJ"));

        item.Action.Should().Be(DedupAction.Set);
        item.UnknownFormatWarning.Should().BeTrue();
    }

    [Fact]
    public async Task PlanAsync_MultipleRows_ReturnsItemsInRowOrder()
    {
        _graph.GetAgentRegistrationAsync(Tenant, "reg-a", Arg.Any<CancellationToken>())
            .Returns(_ => JsonDocument.Parse($"{{\"id\":\"reg-a\",\"agentIdentityId\":\"{IdentityId}\"}}"));
        _graph.GetAgentRegistrationAsync(Tenant, "reg-b", Arg.Any<CancellationToken>()).Returns((JsonDocument?)null);
        _graph.AgentRegistrationExistsAsync(Tenant, "reg-b", Arg.Any<CancellationToken>()).Returns(false);

        var plan = await DedupPlanner.PlanAsync(_graph, Tenant,
            [new DedupMappingRow(2, "reg-a", Mapped), new DedupMappingRow(3, "reg-b", Mapped)], false, CancellationToken.None);

        plan.Select(p => (p.Row.SdkRegistrationId, p.Action)).Should().Equal(
            ("reg-a", DedupAction.Set),
            ("reg-b", DedupAction.NotFound));
    }
}
