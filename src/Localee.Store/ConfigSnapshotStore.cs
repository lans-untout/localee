using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Diff;
using Localee.Core.Models;
using Localee.Core.Shell;

namespace Localee.Store;

public sealed class FileConfigSnapshotStore : IConfigSnapshotStore
{
    private readonly LocaleePaths _paths;

    public FileConfigSnapshotStore(LocaleePaths paths)
    {
        _paths = paths;
    }

    public async Task<ConfigSnapshotMeta> SaveSnapshotAsync(string environmentId, string remotePath, string content, CancellationToken ct = default)
    {
        _paths.EnsureDirectories();
        var envToken = PosixShell.SanitizeUnitToken(environmentId);
        var envDir = Path.Combine(_paths.BackupsDirectory, envToken);
        Directory.CreateDirectory(envDir);

        var now = DateTimeOffset.UtcNow;
        var ts = now.UtcDateTime.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
        var shortId = Guid.NewGuid().ToString("N")[..6];
        var snapshotId = $"{ts}_{shortId}";
        var fileName = Path.GetFileName(remotePath.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = "config.txt";
        }

        var localPath = Path.Combine(envDir, $"{snapshotId}_{fileName}");
        await AtomicFileStore.WriteAllTextAtomicAsync(localPath, content ?? string.Empty, ct).ConfigureAwait(false);

        var meta = new ConfigSnapshotMeta
        {
            SnapshotId = snapshotId,
            EnvironmentId = environmentId,
            RemotePath = remotePath,
            LocalPath = localPath,
            Sha256 = DotEnvDocument.ComputeSha256(content ?? string.Empty),
            CreatedAtUtc = now
        };

        var indexPath = Path.Combine(envDir, "index.json");
        using (CrossProcessLock.Acquire(_paths.RootDirectory, $"snap-{envToken}"))
        {
            var list = await ReadIndexAsync(indexPath, ct).ConfigureAwait(false);
            list.Add(meta);
            var json = JsonSerializer.Serialize(list, StoreJson.Indented);
            await AtomicFileStore.WriteAllTextAtomicAsync(indexPath, json, ct).ConfigureAwait(false);
        }

        return meta;
    }

    public async Task<IReadOnlyList<ConfigSnapshotMeta>> ListSnapshotsAsync(string environmentId, CancellationToken ct = default)
    {
        var envToken = PosixShell.SanitizeUnitToken(environmentId);
        var indexPath = Path.Combine(_paths.BackupsDirectory, envToken, "index.json");
        var list = await ReadIndexAsync(indexPath, ct).ConfigureAwait(false);
        return [.. list.OrderByDescending(m => m.CreatedAtUtc)];
    }

    public async Task<string> ReadSnapshotContentAsync(string snapshotId, CancellationToken ct = default)
    {
        if (!Directory.Exists(_paths.BackupsDirectory))
        {
            return null;
        }

        foreach (var indexPath in Directory.GetFiles(_paths.BackupsDirectory, "index.json", SearchOption.AllDirectories))
        {
            var list = await ReadIndexAsync(indexPath, ct).ConfigureAwait(false);
            var match = list.FirstOrDefault(m => string.Equals(m.SnapshotId, snapshotId, StringComparison.OrdinalIgnoreCase));
            if (match is not null && File.Exists(match.LocalPath))
            {
                return await File.ReadAllTextAsync(match.LocalPath, ct).ConfigureAwait(false);
            }
        }

        return null;
    }

    private static async Task<List<ConfigSnapshotMeta>> ReadIndexAsync(string indexPath, CancellationToken ct)
    {
        if (!File.Exists(indexPath))
        {
            return [];
        }

        var json = await File.ReadAllTextAsync(indexPath, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<List<ConfigSnapshotMeta>>(json, StoreJson.Indented) ?? [];
    }
}
