// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Services.Dedup;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Services.Dedup;

public class DedupMappingTests
{
    [Fact]
    public void Parse_HeaderInAnyOrderAndCase_MapsColumnsAndIgnoresExtras()
    {
        var csv = "Note,SOURCEAGENTID,SdkRegistrationId\n" +
                  "first,ocid1.genaiagent.a,reg-1\n" +
                  "second, arn:aws:bedrock:b , reg-2 \n";

        var result = DedupMapping.Parse(csv);

        result.Errors.Should().BeEmpty();
        result.Rows.Should().Equal(
            new DedupMappingRow(2, "reg-1", "ocid1.genaiagent.a"),
            new DedupMappingRow(3, "reg-2", "arn:aws:bedrock:b"));
    }

    [Fact]
    public void Parse_SemicolonSeparatorWithCrLfAndBom_IsDetected()
    {
        var csv = "\uFEFFsdkRegistrationId;sourceAgentId\r\nreg-1;a,b\r\nreg-2;c\r\n";

        var result = DedupMapping.Parse(csv);

        result.Errors.Should().BeEmpty();
        result.Rows.Should().Equal(
            new DedupMappingRow(2, "reg-1", "a,b"),
            new DedupMappingRow(3, "reg-2", "c"));
    }

    [Fact]
    public void Parse_QuotedValues_SupportSeparatorsAndEscapedQuotes()
    {
        var csv = "sdkRegistrationId,sourceAgentId\n" +
                  "\"reg-1\",\"x,y \"\"z\"\"\"\n";

        var result = DedupMapping.Parse(csv);

        result.Errors.Should().BeEmpty();
        result.Rows.Should().ContainSingle()
            .Which.Should().Be(new DedupMappingRow(2, "reg-1", "x,y \"z\""));
    }

    [Fact]
    public void Parse_BlankLinesAndEmptyExcelRows_AreSkippedAndLineNumbersStayPhysical()
    {
        var csv = "\nsdkRegistrationId,sourceAgentId\n\n  \nreg-1,a\n,\n\nreg-2,b\n";

        var result = DedupMapping.Parse(csv);

        result.Errors.Should().BeEmpty();
        result.Rows.Should().Equal(
            new DedupMappingRow(5, "reg-1", "a"),
            new DedupMappingRow(8, "reg-2", "b"));
    }

    [Fact]
    public void Parse_MissingColumn_ReturnsErrorNamingColumnAndNoRows()
    {
        var result = DedupMapping.Parse("sdkRegistrationId,other\nreg-1,a\n");

        result.Rows.Should().BeEmpty();
        result.Errors.Should().ContainSingle().Which.Should().Contain("sourceAgentId");
    }

    [Fact]
    public void Parse_EmptyText_ReturnsMissingHeaderError()
    {
        var result = DedupMapping.Parse("\uFEFF\r\n  \r\n");

        result.Rows.Should().BeEmpty();
        result.Errors.Should().ContainSingle().Which.Should().Contain("header");
    }

    [Fact]
    public void Parse_DuplicateSdkRegistrationId_ReturnsErrorNamingBothLines()
    {
        var csv = "sdkRegistrationId,sourceAgentId\nreg-1,a\nreg-2,b\nREG-1,c\n";

        var result = DedupMapping.Parse(csv);

        result.Errors.Should().ContainSingle()
            .Which.Should().Contain("REG-1").And.Contain("line 2").And.Contain("line 4");
        result.Rows.Select(r => r.Line).Should().Equal(2, 3);
    }

    [Theory]
    [InlineData("reg-1,  \n")]
    [InlineData(" ,a\n")]
    [InlineData("reg-1\n")]
    public void Parse_BlankRequiredValue_ReturnsErrorNamingLine(string dataLine)
    {
        var result = DedupMapping.Parse("sdkRegistrationId,sourceAgentId\n" + dataLine);

        result.Rows.Should().BeEmpty();
        result.Errors.Should().ContainSingle().Which.Should().Contain("line 2");
    }

    [Fact]
    public void Parse_UnterminatedQuote_ReturnsErrorNamingLine()
    {
        var result = DedupMapping.Parse("sdkRegistrationId,sourceAgentId\nreg-1,\"abc\n");

        result.Rows.Should().BeEmpty();
        result.Errors.Should().ContainSingle().Which.Should().Contain("line 2");
    }
}
