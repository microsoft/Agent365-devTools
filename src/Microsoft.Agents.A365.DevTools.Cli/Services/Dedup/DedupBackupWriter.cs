// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Agents.A365.DevTools.Cli.Services.Dedup;

/// <summary>Writes the <c>a365 dedup --apply</c> backup file; injectable so tests can verify it happens before any PATCH.</summary>
public interface IDedupBackupWriter
{
    Task WriteAsync(string path, string content, CancellationToken ct);
}

/// <summary>Writes the backup to disk, refusing to overwrite an existing file.</summary>
public sealed class FileDedupBackupWriter : IDedupBackupWriter
{
    public async Task WriteAsync(string path, string content, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(content.AsMemory(), ct);
    }
}
