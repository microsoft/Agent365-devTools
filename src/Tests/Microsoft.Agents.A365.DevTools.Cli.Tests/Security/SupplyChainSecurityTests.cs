// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Security;

/// <summary>
/// Guards supply-chain security invariants across build props, tool manifests, and GitHub workflows.
/// </summary>
public class SupplyChainSecurityTests
{
    private static readonly Regex UsesActionRegex = new(
        @"^\s*-?\s*uses:\s*(?<ref>[^\s#]+)",
        RegexOptions.Compiled);

    private static readonly Regex PinnedShaActionRegex = new(
        @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_./-]+@[0-9a-f]{40}$",
        RegexOptions.Compiled);

    private static readonly Regex ExactSemVerRegex = new(
        @"^\d+\.\d+\.\d+([-.][A-Za-z0-9.]+)?$",
        RegexOptions.Compiled);

    [Fact]
    public void DirectoryBuildProps_EnablesDeterministicReproducibleBuildsAndSourceLink()
    {
        var propsPath = Path.Combine(GetRepoRoot(), "src", "Directory.Build.props");
        var document = XDocument.Load(propsPath);
        var properties = document.Root?.Elements("PropertyGroup").Elements().ToList() ?? [];

        GetPropertyValue(properties, "Deterministic").Should().Be(
            "true",
            because: "deterministic compilation is required for reproducible CLI release binaries");

        var ciBuild = properties.FirstOrDefault(e => e.Name.LocalName == "ContinuousIntegrationBuild");
        ciBuild.Should().NotBeNull(
            because: "ContinuousIntegrationBuild normalizes source paths so binaries match across build machines");
        ciBuild!.Value.Trim().Should().Be(
            "true",
            because: "CI builds must enable deterministic source path mapping");
        var condition = ciBuild.Attribute("Condition")?.Value ?? string.Empty;
        condition.Should().Contain(
            "$(CI)",
            because: "local CI=true verification must activate ContinuousIntegrationBuild");
        condition.Should().Contain(
            "$(GITHUB_ACTIONS)",
            because: "GitHub Actions workflows must activate ContinuousIntegrationBuild");

        GetPropertyValue(properties, "PublishRepositoryUrl").Should().Be(
            "true",
            because: "SourceLink provenance requires publishing the Git repository URL");
        GetPropertyValue(properties, "EmbedUntrackedSources").Should().Be(
            "true",
            because: "generated sources must be embedded for deterministic SourceLink verification");
        GetPropertyValue(properties, "DebugType").Should().Be(
            "embedded",
            because: "embedding portable PDB metadata keeps SourceLink bound inside the compiled assembly");
    }

    [Fact]
    public void DotNetToolManifest_PinsMicrosoftSbomToolWithRollForward()
    {
        var manifestPath = Path.Combine(GetRepoRoot(), "src", ".config", "dotnet-tools.json");
        File.Exists(manifestPath).Should().BeTrue(
            because: "SBOM generation must use a version-pinned local .NET tool manifest");

        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        doc.RootElement.TryGetProperty("tools", out var tools).Should().BeTrue(
            because: "dotnet-tools.json must define the pinned tools map");
        tools.TryGetProperty("microsoft.sbom.dotnettool", out var sbomTool).Should().BeTrue(
            because: "CI releases generate SPDX 2.2 SBOMs using Microsoft.Sbom.DotNetTool");

        var version = sbomTool.GetProperty("version").GetString();
        version.Should().NotBeNullOrWhiteSpace(
            because: "the SBOM generator version must be explicitly pinned");
        ExactSemVerRegex.IsMatch(version!).Should().BeTrue(
            because: "floating or wildcard tool versions violate supply-chain pinning");

        sbomTool.GetProperty("rollForward").GetBoolean().Should().BeTrue(
            because: "Microsoft.Sbom.DotNetTool targets net8.0 and must roll forward on .NET 10 CI runners");
    }

    [Fact]
    public void DependabotConfig_MonitorsNuGetDependenciesUnderSrc()
    {
        var dependabotPath = Path.Combine(GetRepoRoot(), ".github", "dependabot.yml");
        var content = File.ReadAllText(dependabotPath);

        content.Should().MatchRegex(
            @"package-ecosystem:\s*[""']?nuget[""']?",
            because: "Dependabot must monitor CLI NuGet dependencies for updates and vulnerabilities");
        content.Should().MatchRegex(
            @"directory:\s*[""']?/src[""']?",
            because: "Directory.Packages.props and CLI project files live under /src");
    }

    [Fact]
    public void DependencyReviewWorkflow_GatesPullRequestsOnHighSeverityWithoutWarnOnly()
    {
        var workflowPath = Path.Combine(GetRepoRoot(), ".github", "workflows", "dependency-review.yml");
        var content = File.ReadAllText(workflowPath);

        content.Should().Contain(
            "actions/dependency-review-action@",
            because: "PRs must run GitHub dependency review");
        content.Should().MatchRegex(
            @"fail-on-severity:\s*(high|moderate|low)",
            because: "dependency review must fail PR checks on high-severity vulnerabilities");
        content.Should().NotMatchRegex(
            @"warn-only:\s*true",
            because: "dependency review must be a blocking gate, not warning-only");
    }

    [Fact]
    public void Repository_DoesNotDefineCustomCodeQlWorkflowConflictingWithDefaultSetup()
    {
        var workflowPath = Path.Combine(GetRepoRoot(), ".github", "workflows", "codeql.yml");
        File.Exists(workflowPath).Should().BeFalse(
            because: "GitHub CodeQL Default Setup already scans C#, Actions, and Python on main, and a custom codeql.yml conflicts with Default Setup SARIF uploads");
    }

    [Fact]
    public void CiWorkflow_EnforcesSbomReproducibleBuildsAndScopedAttestationPermissions()
    {
        var workflowPath = Path.Combine(GetRepoRoot(), ".github", "workflows", "ci.yml");
        var content = File.ReadAllText(workflowPath);

        content.Should().Contain(
            "mkdir -p ../sbom",
            because: "sbom-tool fails on clean runners when ManifestDirPath does not exist");
        content.Should().Contain(
            "dotnet sbom-tool generate",
            because: "CI builds must generate an SPDX 2.2 SBOM for packaged CLI artifacts");
        content.Should().Contain(
            "--DirectoryExclusionList **/Tests/**",
            because: "test-only dependencies must be excluded from the shipped CLI SBOM");
        content.Should().Contain(
            "SPDX:2.2",
            because: "SBOM manifests must use SPDX 2.2 format");
        content.Should().Contain(
            "dotnet sbom-tool validate",
            because: "generated SBOM manifests must be validated against the build drop");
        content.Should().Contain(
            "SHA256SUMS.txt",
            because: "packaged NuGet artifacts must publish verifiable SHA-256 checksums");
        content.Should().Contain(
            "normalize-nupkg.py",
            because: "CI must canonicalize .nupkg archives so full-package SHA-256 hashes are reproducible across .NET 10 and 11");
        content.Should().Contain(
            "needs.dotnet-sdk.outputs.dotnet_version",
            because: "verify-reproducible-build must pin the exact .NET SDK patch version used by dotnet-sdk");
        Regex.Matches(content, @"DOTNET_INSTALL_DIR:\s*\$\{\{\s*runner\.temp\s*\}\}/dotnet").Count.Should().Be(
            2,
            because: "both dotnet-sdk and verify-reproducible-build must isolate .NET SDK installation from preinstalled runner SDKs");
        Regex.Matches(content, @"DOTNET_MULTILEVEL_LOOKUP:\s*'0'").Count.Should().Be(
            2,
            because: "both jobs must disable multi-level SDK lookup so rollForward cannot select a different preinstalled SDK");
        content.Should().Contain(
            "Assert exact .NET SDK version",
            because: "verify-reproducible-build must fail fast if the resolved dotnet --version differs from dotnet-sdk");
        content.Should().Contain(
            "verify-reproducible-build:",
            because: "CI must verify bit-identical reproducible builds before release");
        content.Should().Contain(
            "actions/attest-build-provenance@",
            because: "release builds must generate signed SLSA build provenance attestations");
        content.Should().Contain(
            "sbom-path:",
            because: "release builds must generate signed SBOM attestations bound to the package");
        content.Should().NotContain(
            "contents: write",
            because: "CI build, verification, and attestation jobs must not hold contents: write");

        // Attestation write permissions must only appear inside the dedicated attest-artifacts job.
        var attestJobIndex = content.IndexOf("  attest-artifacts:", StringComparison.Ordinal);
        attestJobIndex.Should().BeGreaterThan(
            0,
            because: "attestation must run in a dedicated job with isolated OIDC permissions");

        var beforeAttestJob = content[..attestJobIndex];
        beforeAttestJob.Should().NotContain(
            "id-token: write",
            because: "id-token: write must be scoped exclusively to the attestation job");
        beforeAttestJob.Should().NotContain(
            "attestations: write",
            because: "attestations: write must be scoped exclusively to the attestation job");

        var attestJobSection = content[attestJobIndex..];
        attestJobSection.Should().Contain(
            "id-token: write",
            because: "Sigstore OIDC signing requires id-token: write on the attestation job");
        attestJobSection.Should().Contain(
            "attestations: write",
            because: "persisting GitHub attestations requires attestations: write on the attestation job");
        attestJobSection.Should().Contain(
            "artifact-metadata: write",
            because: "recording artifact attestation metadata requires artifact-metadata: write");
        attestJobSection.Should().Contain(
            "if: github.event_name == 'push'",
            because: "untrusted pull request builds must never receive signed repository attestations");
    }

    [Fact]
    public void AllWorkflows_PinExternalGitHubActionsToFullCommitShas()
    {
        var workflowsDir = Path.Combine(GetRepoRoot(), ".github", "workflows");
        var workflowFiles = Directory.GetFiles(workflowsDir, "*.yml")
            .Concat(Directory.GetFiles(workflowsDir, "*.yaml"))
            .ToList();

        workflowFiles.Should().NotBeEmpty(
            because: "repository CI/security workflows must exist under .github/workflows");

        foreach (var file in workflowFiles)
        {
            var fileName = Path.GetFileName(file);
            foreach (var line in File.ReadLines(file))
            {
                var match = UsesActionRegex.Match(line);
                if (!match.Success)
                {
                    continue;
                }

                var actionRef = match.Groups["ref"].Value.Trim('\'', '"');
                if (actionRef.StartsWith("./", StringComparison.Ordinal))
                {
                    continue;
                }

                PinnedShaActionRegex.IsMatch(actionRef).Should().BeTrue(
                    because: $"workflow '{fileName}' must pin external action '{actionRef}' to a 40-char commit SHA to prevent tag-hijacking attacks");
            }
        }
    }

    private static string? GetPropertyValue(IEnumerable<XElement> properties, string name) =>
        properties.FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();

    private static string GetRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src")) &&
                Directory.Exists(Path.Combine(dir.FullName, ".github")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException(
            "Could not locate the repository root containing src and .github.");
    }
}
