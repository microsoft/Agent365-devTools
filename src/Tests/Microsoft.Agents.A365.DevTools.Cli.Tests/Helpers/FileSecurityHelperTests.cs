// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Security.AccessControl;
using System.Security.Principal;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Helpers;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Helpers;

public sealed class FileSecurityHelperTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ILogger _logger;

    public FileSecurityHelperTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"a365-filesec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _logger = Substitute.For<ILogger>();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task WriteAllTextRestrictedAsync_WritesContentAndRestrictsPermissions()
    {
        var path = Path.Combine(_tempDir, "a365.generated.config.json");

        await FileSecurityHelper.WriteAllTextRestrictedAsync(path, "{\"agentBlueprintId\":\"123\"}", _logger);

        File.Exists(path).Should().BeTrue();
        (await File.ReadAllTextAsync(path)).Should().Be("{\"agentBlueprintId\":\"123\"}");
        Directory.GetFiles(_tempDir, "*.tmp.*").Should().BeEmpty(
            because: "atomic restricted writes must not leave temporary sibling files behind");
        FileSecurityHelper.WarnIfOverlyPermissive(path, _logger).Should().BeFalse(
            because: "files written by WriteAllTextRestrictedAsync must satisfy owner-only permission checks");

        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            security.AreAccessRulesProtected.Should().BeTrue(
                because: "Windows NTFS ACLs on sensitive files must disable inheritance");
            FileSecurityHelper.GetUnexpectedWindowsAccessPrincipals(security, identity.User!).Should().BeEmpty(
                because: "only the current user SID and local SYSTEM may have Allow rules on sensitive files");
        }
        else
        {
            File.GetUnixFileMode(path).Should().Be(FileSecurityHelper.OwnerOnlyFileMode,
                because: "Unix sensitive files must have mode 0600 (owner read/write only)");
        }
    }

    [Fact]
    public void EnsureRestrictedDirectory_CreatesAndTightensPermissions()
    {
        var dirPath = Path.Combine(_tempDir, "private-dir", "nested");

        FileSecurityHelper.EnsureRestrictedDirectory(dirPath, _logger);

        Directory.Exists(dirPath).Should().BeTrue();

        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var security = new DirectoryInfo(dirPath).GetAccessControl(AccessControlSections.Access);
            security.AreAccessRulesProtected.Should().BeTrue(
                because: "restricted directories on Windows must disable ACL inheritance");
            FileSecurityHelper.GetUnexpectedWindowsAccessPrincipals(security, identity.User!).Should().BeEmpty(
                because: "restricted directories on Windows must only grant access to current user and local SYSTEM");
        }
        else
        {
            File.GetUnixFileMode(dirPath).Should().Be(FileSecurityHelper.OwnerOnlyDirectoryMode,
                because: "Unix sensitive directories must have mode 0700");
        }
    }

    [Fact]
    public void CopyFileRestricted_CopiesBytesWithOwnerOnlyPermissionsAndRespectsOverwrite()
    {
        var source = Path.Combine(_tempDir, "source.json");
        var dest = Path.Combine(_tempDir, "backup.json");
        File.WriteAllText(source, "{\"secret\":\"protected\"}");

        FileSecurityHelper.CopyFileRestricted(source, dest, overwrite: false, _logger);

        File.ReadAllText(dest).Should().Be("{\"secret\":\"protected\"}");
        FileSecurityHelper.WarnIfOverlyPermissive(dest, _logger).Should().BeFalse(
            because: "restricted backups must never inherit permissive ACLs or modes");

        var act = () => FileSecurityHelper.CopyFileRestricted(source, dest, overwrite: false, _logger);
        act.Should().Throw<IOException>(
            because: "CopyFileRestricted with overwrite=false must refuse to clobber an existing backup");
    }

    [Fact]
    public void WarnIfOverlyPermissive_DetectsPermissiveFileAndClearsAfterRestrict()
    {
        var path = Path.Combine(_tempDir, "permissive.json");
        File.WriteAllText(path, "{}");

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        else
        {
            // Explicitly add BuiltinUsersSid to guarantee an overly permissive ACL even on hardened test hosts.
            var fileInfo = new FileInfo(path);
            var security = fileInfo.GetAccessControl(AccessControlSections.Access);
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.Read,
                AccessControlType.Allow));
            fileInfo.SetAccessControl(security);
        }

        FileSecurityHelper.WarnIfOverlyPermissive(path, _logger).Should().BeTrue(
            because: "files readable by non-owner principals must trigger a security warning on load");
        _logger.Received().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());

        FileSecurityHelper.RestrictFilePermissions(path, _logger);

        FileSecurityHelper.WarnIfOverlyPermissive(path, _logger).Should().BeFalse(
            because: "RestrictFilePermissions must remove all non-owner permissions");
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite, false, "0600")]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, false, "0700")]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, true, "0640")]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead, true, "0644")]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherWrite, true, "0602")]
    public void UnixModeHelpers_EvaluateAndFormatOctalAccurately(
        UnixFileMode mode,
        bool expectedOverlyPermissive,
        string expectedOctal)
    {
        FileSecurityHelper.IsUnixModeOverlyPermissive(mode).Should().Be(expectedOverlyPermissive,
            because: "any group or other access bit on a sensitive file is overly permissive");
        FileSecurityHelper.FormatUnixModeOctal(mode).Should().Be(expectedOctal,
            because: "security warnings must display accurate octal permissions for operator remediation");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GuardClauses_RejectWhitespacePaths(string invalidPath)
    {
        var writeAct = () => FileSecurityHelper.WriteAllTextRestrictedAsync(invalidPath, "{}");
        await writeAct.Should().ThrowAsync<ArgumentException>(
            because: "empty or whitespace file paths must be rejected before reaching the file system");

        var dirAct = () => FileSecurityHelper.EnsureRestrictedDirectory(invalidPath);
        dirAct.Should().Throw<ArgumentException>(
            because: "empty or whitespace directory paths must be rejected before reaching the file system");
    }

    [Fact]
    public void WarnIfWritableByOthers_DetectsNonOwnerWriteAndClearsAfterRestrict()
    {
        var path = Path.Combine(_tempDir, "a365.config.json");
        File.WriteAllText(path, "{}");

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherRead);
        }
        else
        {
            var fileInfo = new FileInfo(path);
            var security = fileInfo.GetAccessControl(AccessControlSections.Access);
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.Write,
                AccessControlType.Allow));
            fileInfo.SetAccessControl(security);
        }

        FileSecurityHelper.WarnIfWritableByOthers(path, _logger).Should().BeTrue(
            because: "permission definition files writable by non-owner users must emit a security warning on load");
        _logger.Received().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("writable by non-owner", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());

        FileSecurityHelper.RestrictFilePermissions(path, _logger);

        FileSecurityHelper.WarnIfWritableByOthers(path, _logger).Should().BeFalse(
            because: "restricted permission definition files must not be writable by non-owner users");
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite, false)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead, false)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupWrite, true)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherWrite, true)]
    public void IsUnixModeWritableByOthers_EvaluatesWriteBitsAccurately(UnixFileMode mode, bool expectedWritable)
    {
        FileSecurityHelper.IsUnixModeWritableByOthers(mode).Should().Be(expectedWritable,
            because: "group or other write bits on permission definition files allow unauthorized scope edits");
    }

    [Fact]
    public async Task ManifestHelper_WriteManifestAsync_AppliesOwnerOnlyPermissions()
    {
        var manifestPath = Path.Combine(_tempDir, "ToolingManifest.json");
        await ManifestHelper.WriteManifestAsync(manifestPath, [ManifestHelper.CreateServerObject("mcp_MailTools")]);

        FileSecurityHelper.WarnIfWritableByOthers(manifestPath, _logger).Should().BeFalse(
            because: "ToolingManifest.json written by the CLI must not be writable by non-owner users");
        FileSecurityHelper.WarnIfOverlyPermissive(manifestPath, _logger).Should().BeFalse(
            because: "ToolingManifest.json written by the CLI must use owner-only permissions");
    }
}
