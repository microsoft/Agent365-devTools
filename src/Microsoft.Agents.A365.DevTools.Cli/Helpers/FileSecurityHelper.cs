// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Microsoft.Agents.A365.DevTools.Cli.Helpers;

/// <summary>
/// Applies and verifies owner-only file and directory permissions across Windows, macOS, and Linux.
/// </summary>
public static class FileSecurityHelper
{
    internal const UnixFileMode OwnerOnlyFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal const UnixFileMode OwnerOnlyDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode GroupOrOtherAccessMask =
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private const UnixFileMode GroupOrOtherWriteMask =
        UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Creates <paramref name="directoryPath"/> if missing and restricts it to owner-only access (0700 on Unix, owner + SYSTEM ACL on Windows).
    /// Rejects symbolic links and junctions before modifying permissions.
    /// </summary>
    public static void EnsureRestrictedDirectory(string directoryPath, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);

        var fullPath = Path.GetFullPath(directoryPath);
        if (IsSymbolicLinkOrJunction(fullPath))
        {
            throw new IOException($"Refusing to create or restrict directory '{fullPath}' because it is a symbolic link or junction.");
        }

        if (OperatingSystem.IsWindows())
        {
            TryCreateOrRestrictWindowsDirectory(fullPath, logger);
        }
        else
        {
            if (!Directory.Exists(fullPath))
            {
                Directory.CreateDirectory(fullPath, OwnerOnlyDirectoryMode);
            }

            TrySetUnixFileMode(fullPath, OwnerOnlyDirectoryMode, logger);
        }
    }

    /// <summary>
    /// Returns true when <paramref name="path"/> is a symbolic link or junction (including dangling links).
    /// </summary>
    internal static bool IsSymbolicLinkOrJunction(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            if (new FileInfo(path).LinkTarget is not null)
            {
                return true;
            }

            if (new DirectoryInfo(path).LinkTarget is not null)
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }

    /// <summary>
    /// Atomically writes UTF-8 text to <paramref name="path"/> with owner-only permissions and no TOCTOU exposure window.
    /// </summary>
    public static async Task WriteAllTextRestrictedAsync(
        string path,
        string content,
        ILogger? logger = null,
        Encoding? encoding = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        var bytes = (encoding ?? Utf8NoBom).GetBytes(content);
        await WriteAllBytesRestrictedAsync(path, bytes, logger, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Synchronously and atomically writes UTF-8 text to <paramref name="path"/> with owner-only permissions.
    /// </summary>
    public static void WriteAllTextRestricted(
        string path,
        string content,
        ILogger? logger = null,
        Encoding? encoding = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        var bytes = (encoding ?? Utf8NoBom).GetBytes(content);
        WriteAllBytesRestricted(path, bytes, logger);
    }

    /// <summary>
    /// Atomically writes raw bytes to <paramref name="path"/> with owner-only permissions and no TOCTOU exposure window.
    /// </summary>
    public static async Task WriteAllBytesRestrictedAsync(
        string path,
        byte[] content,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        var fullPath = Path.GetFullPath(path);
        EnsureParentDirectoryExists(fullPath);
        var tempPath = BuildTempSiblingPath(fullPath);

        try
        {
            // Write to a restricted sibling temp file before atomic replace so neither new nor existing files expose plaintext.
            await using (var stream = CreateRestrictedFileStream(tempPath, FileMode.CreateNew, FileAccess.Write, logger))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, fullPath, overwrite: true);
            RestrictFilePermissions(fullPath, logger);
        }
        catch
        {
            TryDeleteFileQuietly(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Synchronously and atomically writes raw bytes to <paramref name="path"/> with owner-only permissions.
    /// </summary>
    public static void WriteAllBytesRestricted(
        string path,
        byte[] content,
        ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        var fullPath = Path.GetFullPath(path);
        EnsureParentDirectoryExists(fullPath);
        var tempPath = BuildTempSiblingPath(fullPath);

        try
        {
            using (var stream = CreateRestrictedFileStream(tempPath, FileMode.CreateNew, FileAccess.Write, logger))
            {
                stream.Write(content, 0, content.Length);
                stream.Flush();
            }

            File.Move(tempPath, fullPath, overwrite: true);
            RestrictFilePermissions(fullPath, logger);
        }
        catch
        {
            TryDeleteFileQuietly(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Opens a <see cref="FileStream"/> with owner-only permissions applied at creation time (Unix 0600, Windows owner + SYSTEM ACL).
    /// </summary>
    public static FileStream CreateRestrictedFileStream(
        string path,
        FileMode mode,
        FileAccess access,
        ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var fullPath = Path.GetFullPath(path);
        EnsureParentDirectoryExists(fullPath);

        if (OperatingSystem.IsWindows())
        {
            return CreateRestrictedWindowsFileStream(fullPath, mode, access, logger);
        }

        if (File.Exists(fullPath) && mode is FileMode.Create or FileMode.OpenOrCreate or FileMode.Truncate)
        {
            TrySetUnixFileMode(fullPath, OwnerOnlyFileMode, logger);
        }

        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = access,
            Share = FileShare.None,
            UnixCreateMode = OwnerOnlyFileMode
        };

        return new FileStream(fullPath, options);
    }

    /// <summary>
    /// Copies <paramref name="sourcePath"/> to <paramref name="destinationPath"/> with owner-only permissions on the destination.
    /// </summary>
    public static void CopyFileRestricted(
        string sourcePath,
        string destinationPath,
        bool overwrite = false,
        ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        var fullDest = Path.GetFullPath(destinationPath);
        if (!overwrite && File.Exists(fullDest))
        {
            throw new IOException($"The file '{fullDest}' already exists.");
        }

        EnsureParentDirectoryExists(fullDest);
        var tempPath = BuildTempSiblingPath(fullDest);

        try
        {
            using (var sourceStream = File.OpenRead(sourcePath))
            using (var destStream = CreateRestrictedFileStream(tempPath, FileMode.CreateNew, FileAccess.Write, logger))
            {
                sourceStream.CopyTo(destStream);
                destStream.Flush();
            }

            File.Move(tempPath, fullDest, overwrite: overwrite);
            RestrictFilePermissions(fullDest, logger);
        }
        catch
        {
            TryDeleteFileQuietly(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Applies owner-only permissions to an existing file (0600 on Unix, owner + SYSTEM ACL on Windows).
    /// </summary>
    public static void RestrictFilePermissions(string path, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (IsSymbolicLinkOrJunction(path))
        {
            logger?.LogWarning("Refusing to modify permissions on symbolic link '{Path}'.", path);
            return;
        }

        if (!File.Exists(path))
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            TryRestrictWindowsFilePermissions(path, logger);
        }
        else
        {
            TrySetUnixFileMode(path, OwnerOnlyFileMode, logger);
        }
    }

    /// <summary>
    /// Checks whether <paramref name="path"/> grants access beyond the current owner (and SYSTEM on Windows) and logs a warning if so.
    /// </summary>
    /// <returns>True when overly permissive permissions were detected; false otherwise.</returns>
    public static bool WarnIfOverlyPermissive(string path, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (!File.Exists(path))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return CheckWindowsFilePermissions(path, logger);
        }

        return CheckUnixFilePermissions(path, logger);
    }

    /// <summary>
    /// Checks whether <paramref name="path"/> grants write access to non-owner users and logs a warning if so.
    /// Intended for permission definition files (a365.config.json, ToolingManifest.json).
    /// </summary>
    /// <returns>True when non-owner write permissions were detected; false otherwise.</returns>
    public static bool WarnIfWritableByOthers(string path, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (!File.Exists(path))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return CheckWindowsWritableByOthers(path, logger);
        }

        return CheckUnixWritableByOthers(path, logger);
    }

    /// <summary>
    /// Checks whether <paramref name="directoryPath"/> grants write access to non-owner users and logs a warning if so.
    /// </summary>
    /// <returns>True when non-owner write permissions were detected; false otherwise.</returns>
    public static bool WarnIfDirectoryWritableByOthers(string directoryPath, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);

        if (!Directory.Exists(directoryPath))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return CheckWindowsDirectoryWritableByOthers(directoryPath, logger);
        }

        return CheckUnixDirectoryWritableByOthers(directoryPath, logger);
    }

    /// <summary>
    /// Returns true when any group or other permission bit is set on a Unix mode.
    /// </summary>
    internal static bool IsUnixModeOverlyPermissive(UnixFileMode mode) =>
        (mode & GroupOrOtherAccessMask) != UnixFileMode.None;

    /// <summary>
    /// Returns true when any group or other write bit is set on a Unix mode.
    /// </summary>
    internal static bool IsUnixModeWritableByOthers(UnixFileMode mode) =>
        (mode & GroupOrOtherWriteMask) != UnixFileMode.None;

    /// <summary>
    /// Returns true when a Unix directory grants group or other write access without the sticky bit.
    /// </summary>
    internal static bool IsUnixDirectoryWritableByOthers(UnixFileMode mode) =>
        (mode & GroupOrOtherWriteMask) != UnixFileMode.None &&
        !mode.HasFlag(UnixFileMode.StickyBit);

    /// <summary>
    /// Returns true when a Unix file or directory owner UID differs from the current effective user.
    /// </summary>
    internal static bool IsUnexpectedUnixOwner(uint ownerUid, uint currentUid, bool allowRoot) =>
        ownerUid != currentUid && (!allowRoot || ownerUid != 0);

    /// <summary>
    /// Formats a <see cref="UnixFileMode"/> as a 4-digit octal string (e.g. "0600").
    /// </summary>
    internal static string FormatUnixModeOctal(UnixFileMode mode)
    {
        int value = 0;
        if (mode.HasFlag(UnixFileMode.UserRead)) value |= 0b100_000_000;
        if (mode.HasFlag(UnixFileMode.UserWrite)) value |= 0b010_000_000;
        if (mode.HasFlag(UnixFileMode.UserExecute)) value |= 0b001_000_000;
        if (mode.HasFlag(UnixFileMode.GroupRead)) value |= 0b000_100_000;
        if (mode.HasFlag(UnixFileMode.GroupWrite)) value |= 0b000_010_000;
        if (mode.HasFlag(UnixFileMode.GroupExecute)) value |= 0b000_001_000;
        if (mode.HasFlag(UnixFileMode.OtherRead)) value |= 0b000_000_100;
        if (mode.HasFlag(UnixFileMode.OtherWrite)) value |= 0b000_000_010;
        if (mode.HasFlag(UnixFileMode.OtherExecute)) value |= 0b000_000_001;
        return "0" + Convert.ToString(value, 8).PadLeft(3, '0');
    }

    [SupportedOSPlatform("windows")]
    internal static List<string> GetUnexpectedWindowsAccessPrincipals(
        FileSystemSecurity security,
        SecurityIdentifier currentUserSid)
    {
        ArgumentNullException.ThrowIfNull(security);
        ArgumentNullException.ThrowIfNull(currentUserSid);

        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var unexpected = new List<string>();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));

        foreach (AuthorizationRule rule in rules)
        {
            if (rule is not FileSystemAccessRule fsRule || fsRule.AccessControlType != AccessControlType.Allow)
            {
                continue;
            }

            if (fsRule.IdentityReference is not SecurityIdentifier sid)
            {
                continue;
            }

            if (sid.Equals(currentUserSid) || sid.Equals(systemSid))
            {
                continue;
            }

            unexpected.Add(TryTranslateSid(sid));
        }

        return unexpected.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    [SupportedOSPlatform("windows")]
    internal static List<string> GetUnexpectedWindowsWritePrincipals(
        FileSystemSecurity security,
        SecurityIdentifier currentUserSid)
    {
        ArgumentNullException.ThrowIfNull(security);
        ArgumentNullException.ThrowIfNull(currentUserSid);

        const FileSystemRights baseWriteRightsMask =
            FileSystemRights.WriteData | FileSystemRights.AppendData |
            FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes |
            FileSystemRights.Delete | FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership;
        // Include FILE_DELETE_CHILD on directories so non-owner child-delete permissions are flagged.
        var windowsWriteRightsMask = security is DirectorySecurity
            ? baseWriteRightsMask | FileSystemRights.DeleteSubdirectoriesAndFiles
            : baseWriteRightsMask;

        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var unexpected = new List<string>();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));

        foreach (AuthorizationRule rule in rules)
        {
            if (rule is not FileSystemAccessRule fsRule || fsRule.AccessControlType != AccessControlType.Allow)
            {
                continue;
            }

            if ((fsRule.FileSystemRights & windowsWriteRightsMask) == 0)
            {
                continue;
            }

            if (fsRule.IdentityReference is not SecurityIdentifier sid)
            {
                continue;
            }

            if (sid.Equals(currentUserSid) || sid.Equals(systemSid) || sid.Equals(adminsSid))
            {
                continue;
            }

            unexpected.Add(TryTranslateSid(sid));
        }

        return unexpected.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    [UnsupportedOSPlatform("windows")]
    [DllImport("libc", EntryPoint = "geteuid", SetLastError = false)]
    private static extern uint GetUnixEffectiveUserId();

    [UnsupportedOSPlatform("windows")]
    private static uint? TryGetUnixOwnerUid(string fullPath)
    {
        try
        {
            var fileName = OperatingSystem.IsMacOS() ? "/usr/bin/stat" : "stat";
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            if (OperatingSystem.IsMacOS())
            {
                startInfo.ArgumentList.Add("-f");
                startInfo.ArgumentList.Add("%u");
            }
            else
            {
                startInfo.ArgumentList.Add("-c");
                startInfo.ArgumentList.Add("%u");
            }
            startInfo.ArgumentList.Add(fullPath);

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            if (!process.WaitForExit(1500))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* best-effort */ }
                return null;
            }

            if (process.ExitCode != 0)
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEnd().Trim();
            return uint.TryParse(output, out var uid) ? uid : null;
        }
        catch
        {
            return null;
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static bool CheckUnixWritableByOthers(string path, ILogger? logger)
    {
        var issueFound = false;
        try
        {
            var fullPath = Path.GetFullPath(path);
            var mode = File.GetUnixFileMode(fullPath);
            if (IsUnixModeWritableByOthers(mode))
            {
                logger?.LogWarning(
                    "Permission definition file '{Path}' is writable by non-owner users ({Mode}). Restrict write access to the owner (chmod go-w).",
                    path, FormatUnixModeOctal(mode));
                issueFound = true;
            }

            var parentDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir))
            {
                var parentMode = File.GetUnixFileMode(parentDir);
                if (IsUnixDirectoryWritableByOthers(parentMode))
                {
                    logger?.LogWarning(
                        "Parent directory '{Dir}' of '{Path}' is writable by non-owner users ({Mode}). Restrict directory write access (chmod go-w).",
                        parentDir, path, FormatUnixModeOctal(parentMode));
                    issueFound = true;
                }
            }

            var currentUid = GetUnixEffectiveUserId();
            var fileOwnerUid = TryGetUnixOwnerUid(fullPath);
            if (fileOwnerUid.HasValue && IsUnexpectedUnixOwner(fileOwnerUid.Value, currentUid, allowRoot: false))
            {
                logger?.LogWarning(
                    "Permission definition file '{Path}' is owned by UID {OwnerUid} rather than the current user (UID {CurrentUid}).",
                    path, fileOwnerUid.Value, currentUid);
                issueFound = true;
            }

            if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir))
            {
                var parentOwnerUid = TryGetUnixOwnerUid(parentDir);
                if (parentOwnerUid.HasValue && IsUnexpectedUnixOwner(parentOwnerUid.Value, currentUid, allowRoot: true))
                {
                    logger?.LogWarning(
                        "Parent directory '{Dir}' of '{Path}' is owned by UID {OwnerUid} rather than the current user (UID {CurrentUid}).",
                        parentDir, path, parentOwnerUid.Value, currentUid);
                    issueFound = true;
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            logger?.LogDebug(ex, "Could not inspect Unix write permissions on '{Path}'", path);
        }

        return issueFound;
    }

    [UnsupportedOSPlatform("windows")]
    private static bool CheckUnixDirectoryWritableByOthers(string directoryPath, ILogger? logger)
    {
        var issueFound = false;
        try
        {
            var fullPath = Path.GetFullPath(directoryPath);
            var mode = File.GetUnixFileMode(fullPath);
            if (IsUnixDirectoryWritableByOthers(mode))
            {
                logger?.LogWarning(
                    "Directory '{Dir}' is writable by non-owner users ({Mode}). Restrict directory write access (chmod go-w).",
                    directoryPath, FormatUnixModeOctal(mode));
                issueFound = true;
            }

            var currentUid = GetUnixEffectiveUserId();
            var ownerUid = TryGetUnixOwnerUid(fullPath);
            if (ownerUid.HasValue && IsUnexpectedUnixOwner(ownerUid.Value, currentUid, allowRoot: true))
            {
                logger?.LogWarning(
                    "Directory '{Dir}' is owned by UID {OwnerUid} rather than the current user (UID {CurrentUid}).",
                    directoryPath, ownerUid.Value, currentUid);
                issueFound = true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            logger?.LogDebug(ex, "Could not inspect Unix write permissions on directory '{Dir}'", directoryPath);
        }

        return issueFound;
    }

    [SupportedOSPlatform("windows")]
    private static bool CheckWindowsDirectoryWritableByOthers(string directoryPath, ILogger? logger)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var currentUserSid = identity.User;
            if (currentUserSid is null)
            {
                return false;
            }

            var dirInfo = new DirectoryInfo(directoryPath);
            var security = dirInfo.GetAccessControl(AccessControlSections.Access);
            var unexpected = GetUnexpectedWindowsWritePrincipals(security, currentUserSid);
            if (unexpected.Count == 0)
            {
                return false;
            }

            logger?.LogWarning(
                "Directory '{Dir}' is writable by non-owner principals ({Principals}). Consider restricting NTFS write permissions.",
                directoryPath, string.Join(", ", unexpected));
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException or PrivilegeNotHeldException or InvalidOperationException)
        {
            logger?.LogDebug(ex, "Could not inspect NTFS write permissions on directory '{Dir}'", directoryPath);
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool CheckWindowsWritableByOthers(string path, ILogger? logger)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var currentUserSid = identity.User;
            if (currentUserSid is null)
            {
                return false;
            }

            var fileInfo = new FileInfo(path);
            var security = fileInfo.GetAccessControl(AccessControlSections.Access);
            var unexpected = GetUnexpectedWindowsWritePrincipals(security, currentUserSid);
            if (unexpected.Count > 0)
            {
                logger?.LogWarning(
                    "Permission definition file '{Path}' is writable by non-owner principals ({Principals}). Restrict NTFS write permissions to the current user.",
                    path, string.Join(", ", unexpected));
                return true;
            }

            // Mirror the Unix check: if the parent directory grants non-owner write or delete-child rights,
            // another user can still replace or delete an owner-only file inside it.
            var parentDir = fileInfo.DirectoryName;
            if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir))
            {
                var parentSecurity = new DirectoryInfo(parentDir).GetAccessControl(AccessControlSections.Access);
                var parentUnexpected = GetUnexpectedWindowsWritePrincipals(parentSecurity, currentUserSid);
                if (parentUnexpected.Count > 0)
                {
                    logger?.LogWarning(
                        "Parent directory '{Dir}' of '{Path}' is writable by non-owner principals ({Principals}). Restrict NTFS directory permissions.",
                        parentDir, path, string.Join(", ", parentUnexpected));
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException or PrivilegeNotHeldException or InvalidOperationException)
        {
            logger?.LogDebug(ex, "Could not inspect NTFS write permissions on '{Path}'", path);
            return false;
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static void TrySetUnixFileMode(string path, UnixFileMode mode, ILogger? logger)
    {
        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            logger?.LogWarning(
                "Could not set owner-only permissions ({Mode}) on '{Path}': {Message}",
                FormatUnixModeOctal(mode), path, ex.Message);
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static bool CheckUnixFilePermissions(string path, ILogger? logger)
    {
        try
        {
            var mode = File.GetUnixFileMode(path);
            if (!IsUnixModeOverlyPermissive(mode))
            {
                return false;
            }

            logger?.LogWarning(
                "Sensitive file '{Path}' has overly permissive permissions ({Mode}). Restrict it to owner-only access (chmod 600).",
                path, FormatUnixModeOctal(mode));
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            logger?.LogDebug(ex, "Could not inspect Unix permissions on '{Path}'", path);
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateRestrictedWindowsFileStream(
        string fullPath,
        FileMode mode,
        FileAccess access,
        ILogger? logger)
    {
        var rights = access switch
        {
            FileAccess.Read => FileSystemRights.ReadData | FileSystemRights.ReadAttributes,
            FileAccess.Write => FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes,
            _ => FileSystemRights.ReadData | FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.ReadAttributes | FileSystemRights.WriteAttributes
        };

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var currentUserSid = identity.User;
            if (currentUserSid is not null)
            {
                // Apply owner-only ACL atomically at CreateFile time so no permissive window exists.
                var security = new FileSecurity();
                ConfigureOwnerOnlyAcl(security, currentUserSid, isDirectory: false);
                var fileInfo = new FileInfo(fullPath);
                if (fileInfo.Exists)
                {
                    TryRestrictWindowsFilePermissions(fullPath, logger);
                }
                return fileInfo.Create(mode, rights, FileShare.None, bufferSize: 4096, FileOptions.None, security);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or PrivilegeNotHeldException or InvalidOperationException)
        {
            logger?.LogWarning("Could not apply owner-only NTFS permissions while creating '{Path}': {Message}", fullPath, ex.Message);
        }

        return new FileStream(fullPath, mode, access, FileShare.None);
    }

    [SupportedOSPlatform("windows")]
    private static void TryCreateOrRestrictWindowsDirectory(string directoryPath, ILogger? logger)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var currentUserSid = identity.User;
            if (currentUserSid is null)
            {
                Directory.CreateDirectory(directoryPath);
                logger?.LogWarning("Could not resolve current Windows user SID to restrict directory '{Path}'.", directoryPath);
                return;
            }

            if (!Directory.Exists(directoryPath))
            {
                EnsureParentDirectoryExists(Path.GetFullPath(directoryPath));
                var security = new DirectorySecurity();
                ConfigureOwnerOnlyAcl(security, currentUserSid, isDirectory: true);
                new DirectoryInfo(directoryPath).Create(security);
                return;
            }

            TryRestrictWindowsDirectoryPermissions(directoryPath, logger);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException or PrivilegeNotHeldException or InvalidOperationException)
        {
            Directory.CreateDirectory(directoryPath);
            logger?.LogWarning("Could not apply owner-only NTFS permissions on directory '{Path}': {Message}", directoryPath, ex.Message);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void TryRestrictWindowsFilePermissions(string path, ILogger? logger)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var currentUserSid = identity.User;
            if (currentUserSid is null)
            {
                logger?.LogWarning("Could not resolve current Windows user SID to restrict '{Path}'.", path);
                return;
            }

            var fileInfo = new FileInfo(path);
            var security = fileInfo.GetAccessControl(AccessControlSections.Access);
            ConfigureOwnerOnlyAcl(security, currentUserSid, isDirectory: false);
            fileInfo.SetAccessControl(security);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException or PrivilegeNotHeldException or InvalidOperationException)
        {
            // Non-NTFS volumes (FAT32/exFAT, network mounts, restricted containers) may not support NTFS ACLs.
            logger?.LogWarning("Could not apply owner-only NTFS permissions on '{Path}': {Message}", path, ex.Message);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void TryRestrictWindowsDirectoryPermissions(string directoryPath, ILogger? logger)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var currentUserSid = identity.User;
            if (currentUserSid is null)
            {
                logger?.LogWarning("Could not resolve current Windows user SID to restrict directory '{Path}'.", directoryPath);
                return;
            }

            var dirInfo = new DirectoryInfo(directoryPath);
            var security = dirInfo.GetAccessControl(AccessControlSections.Access);
            ConfigureOwnerOnlyAcl(security, currentUserSid, isDirectory: true);
            dirInfo.SetAccessControl(security);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException or PrivilegeNotHeldException or InvalidOperationException)
        {
            logger?.LogWarning("Could not apply owner-only NTFS permissions on directory '{Path}': {Message}", directoryPath, ex.Message);
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool CheckWindowsFilePermissions(string path, ILogger? logger)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var currentUserSid = identity.User;
            if (currentUserSid is null)
            {
                return false;
            }

            var fileInfo = new FileInfo(path);
            var security = fileInfo.GetAccessControl(AccessControlSections.Access);
            var unexpected = GetUnexpectedWindowsAccessPrincipals(security, currentUserSid);
            if (unexpected.Count == 0)
            {
                return false;
            }

            logger?.LogWarning(
                "Sensitive file '{Path}' grants access to additional principals ({Principals}). Restrict NTFS permissions to the current user and SYSTEM.",
                path, string.Join(", ", unexpected));
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException or PrivilegeNotHeldException or InvalidOperationException)
        {
            logger?.LogDebug(ex, "Could not inspect NTFS permissions on '{Path}'", path);
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ConfigureOwnerOnlyAcl(
        FileSystemSecurity security,
        SecurityIdentifier currentUserSid,
        bool isDirectory)
    {
        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

        // Disable ACL inheritance and discard inherited rules so only explicit owner + SYSTEM rules remain.
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var existingRules = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier));
        foreach (AuthorizationRule rule in existingRules)
        {
            if (rule is FileSystemAccessRule fsRule)
            {
                security.RemoveAccessRuleSpecific(fsRule);
            }
        }

        if (isDirectory)
        {
            const InheritanceFlags dirInheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(
                currentUserSid, FileSystemRights.FullControl, dirInheritance, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                systemSid, FileSystemRights.FullControl, dirInheritance, PropagationFlags.None, AccessControlType.Allow));
        }
        else
        {
            security.AddAccessRule(new FileSystemAccessRule(
                currentUserSid, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                systemSid, FileSystemRights.FullControl, AccessControlType.Allow));
        }
    }

    [SupportedOSPlatform("windows")]
    private static string TryTranslateSid(SecurityIdentifier sid)
    {
        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (IdentityNotMappedException)
        {
            return sid.Value;
        }
        catch (SystemException)
        {
            return sid.Value;
        }
    }

    private static void EnsureParentDirectoryExists(string fullPath)
    {
        var parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }
    }

    private static string BuildTempSiblingPath(string fullPath)
    {
        var dir = Path.GetDirectoryName(fullPath) ?? Environment.CurrentDirectory;
        var fileName = Path.GetFileName(fullPath);
        return Path.Combine(dir, $".{fileName}.tmp.{Guid.NewGuid():N}");
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of failed temp write.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of failed temp write.
        }
    }
}
