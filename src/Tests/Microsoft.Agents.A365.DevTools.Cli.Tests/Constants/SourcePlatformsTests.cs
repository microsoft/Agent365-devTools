// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Constants;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Constants;

public class SourcePlatformsTests
{
    [Theory]
    [InlineData("ocid1.genaiagent.oc1.iad.amaaaaaa")]
    [InlineData("arn:aws:bedrock:us-east-1:123456789012:agent/ABCDEFGHIJ")]
    [InlineData("arn:aws:bedrock-agentcore:us-east-1:123456789012:runtime/my-agent")]
    [InlineData("projects%2fmy-proj%2flocations%2fus-central1%2freasoningEngines%2f123")]
    [InlineData("projects%2fmy-proj%2flocations%2fglobal%2fcollections%2fdefault%2fengines%2fapp%2fassistants%2fdefault%2fagents%2f456")]
    [InlineData("snowflake:cortex:db.schema.agent")]
    [InlineData("uipath:orchestrator::tenant::123")]
    [InlineData("genie-01ef1234")]
    [InlineData("databricks:unity-catalog:catalog.schema.model")]
    [InlineData("servicenow:ai-agent-studio::abc123")]
    [InlineData("salesforce:agentforce::0Xx000000000001")]
    [InlineData("anthropic:managed-agents::agent_123")]
    [InlineData("openai:agents-api::asst_123")]
    [InlineData("sap:agent-gateway::agent-1")]
    [InlineData("workday:asor::agent-1")]
    [InlineData("OCID1.GENAIAGENT.OC1.IAD.X")]
    [InlineData("ARN:AWS:BEDROCK:us-east-1:123:agent/X")]
    [InlineData("PROJECTS%2Fp%2FLOCATIONS%2Fl%2FREASONINGENGINES%2F1")]
    [InlineData("  snowflake:cortex:db.schema.agent  ")]
    public void LooksLikeKnownSourceAgentId_KnownFormat_ReturnsTrue(string value)
    {
        SourcePlatforms.LooksLikeKnownSourceAgentId(value).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("projects/my-proj/locations/us-central1/reasoningEngines/123")]
    [InlineData("projects%2fmy-proj%2flocations%2fglobal%2fengines%2fapp")]
    [InlineData("ABCDEFGHIJ")]
    [InlineData("337c3f79-b302-4a8a-adfe-37eca22ad192")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    public void LooksLikeKnownSourceAgentId_UnknownFormat_ReturnsFalse(string? value)
    {
        SourcePlatforms.LooksLikeKnownSourceAgentId(value).Should().BeFalse();
    }
}
