using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Diff;
using Localee.Core.Models;
using Localee.Core.Shell;
using Localee.Store;

namespace Localee.Executors.Config;

public sealed class ConfigManager : IConfigManager
{
    private readonly IConfigSnapshotStore _snapshotStore;
    private readonly IRunStore _auditStore;

    public ConfigManager(IConfigSnapshotStore snapshotStore, IRunStore auditStore = null)
    {
        _snapshotStore = snapshotStore;
        _auditStore = auditStore;
    }

    public async Task<string> ReadRemoteFileAsync(ISshSession session, string remotePath, CancellationToken ct = default)
    {
        var bytes = await session.ReadFileAsync(remotePath, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    public async Task<ConfigDiffResult> PreviewUpdateAsync(
        ISshSession session,
        string remotePath,
        string newContent,
        CancellationToken ct = default)
    {
        var existing = string.Empty;
        if (await session.FileExistsAsync(remotePath, ct).ConfigureAwait(false))
        {
            existing = await ReadRemoteFileAsync(session, remotePath, ct).ConfigureAwait(false);
        }

        return UnifiedDiffBuilder.Build(remotePath, existing, newContent ?? string.Empty);
    }

    public async Task<ConfigSnapshotMeta> ApplyRemoteFileAsync(
        ISshSession session,
        EnvironmentDefinition env,
        string remotePath,
        string newContent,
        int unixModeOctal,
        bool dryRun,
        CancellationToken ct = default)
    {
        if (remotePath.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) ||
            remotePath.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
        {
            if (!SettingsSchemaValidator.TryValidateComposeYaml(newContent, out var yamlError))
            {
                throw new InvalidOperationException($"Compose YAML validation failed: {yamlError}");
            }
        }

        var existing = string.Empty;
        if (await session.FileExistsAsync(remotePath, ct).ConfigureAwait(false))
        {
            existing = await ReadRemoteFileAsync(session, remotePath, ct).ConfigureAwait(false);
        }

        if (dryRun)
        {
            return new ConfigSnapshotMeta
            {
                SnapshotId = "dry-run",
                EnvironmentId = env.Id,
                RemotePath = remotePath,
                Sha256 = DotEnvDocument.ComputeSha256(newContent ?? string.Empty),
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
        }

        var snapshot = await _snapshotStore.SaveSnapshotAsync(env.Id, remotePath, existing, ct).ConfigureAwait(false);
        var bytes = Encoding.UTF8.GetBytes(newContent ?? string.Empty);
        await session.WriteFileAtomicAsync(remotePath, bytes, unixModeOctal, createRemoteBackup: true, ct).ConfigureAwait(false);

        if (_auditStore is not null)
        {
            await _auditStore.AppendAuditAsync(new AuditEntry
            {
                Action = "RemoteConfigUpdated",
                AppId = env.AppId,
                EnvironmentId = env.Id,
                ServerId = env.ServerId,
                Success = true,
                Details = $"Updated {remotePath} (snapshot {snapshot.SnapshotId})"
            }, ct).ConfigureAwait(false);
        }

        return snapshot;
    }

    public async Task<ConfigSnapshotMeta> RollbackRemoteFileAsync(
        ISshSession session,
        EnvironmentDefinition env,
        string snapshotId,
        bool dryRun,
        CancellationToken ct = default)
    {
        var snapshots = await _snapshotStore.ListSnapshotsAsync(env.Id, ct).ConfigureAwait(false);
        var target = snapshots.FirstOrDefault(s => string.Equals(s.SnapshotId, snapshotId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Config snapshot '{snapshotId}' not found for environment '{env.Id}'.");

        var content = await _snapshotStore.ReadSnapshotContentAsync(snapshotId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Snapshot content missing for '{snapshotId}'.");

        var mode = target.RemotePath.Contains(".env", StringComparison.OrdinalIgnoreCase) ? 0x180 /* 0600 */ : 0x1A4 /* 0644 */;
        return await ApplyRemoteFileAsync(session, env, target.RemotePath, content, mode, dryRun, ct).ConfigureAwait(false);
    }
}

public sealed class DriftDetector : IDriftDetector
{
    private readonly ISshExecutor _sshExecutor;
    private readonly IDockerComposeExecutor _compose;
    private readonly ITimerManager _timerManager;

    public DriftDetector(
        ISshExecutor sshExecutor,
        IDockerComposeExecutor compose,
        ITimerManager timerManager = null)
    {
        _sshExecutor = sshExecutor;
        _compose = compose;
        _timerManager = timerManager;
    }

    public async Task<DriftReport> CheckDriftAsync(Workspace workspace, EnvironmentDefinition env, CancellationToken ct = default)
    {
        var server = workspace.FindServer(env.ServerId)
            ?? throw new InvalidOperationException($"Server '{env.ServerId}' not found.");

        var session = await _sshExecutor.GetSessionAsync(workspace, server, ct).ConfigureAwait(false);

        ReleaseRecord recordedRelease = env.CurrentRelease;
        var releasePath = PosixShell.GetReleasePath(env.DeployPath);
        if (await session.FileExistsAsync(releasePath, ct).ConfigureAwait(false))
        {
            try
            {
                var raw = Encoding.UTF8.GetString(await session.ReadFileAsync(releasePath, ct).ConfigureAwait(false));
                var remoteRelease = JsonSerializer.Deserialize<ReleaseRecord>(raw, StoreJson.Indented);
                if (remoteRelease is not null)
                {
                    recordedRelease = remoteRelease;
                }
            }
            catch
            {
                // Fall back to local CurrentRelease
            }
        }

        var liveContainers = await _compose.GetStatusAsync(session, env, ct).ConfigureAwait(false);
        var liveHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        await TryHashFileAsync(session, PosixShell.CombineUnixPath(env.DeployPath, env.EnvFile), env.EnvFile, liveHashes, ct).ConfigureAwait(false);
        await TryHashFileAsync(session, PosixShell.CombineUnixPath(env.DeployPath, env.ComposeFile), "compose", liveHashes, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(env.NginxSitePath))
        {
            await TryHashFileAsync(session, env.NginxSitePath, "nginx", liveHashes, ct).ConfigureAwait(false);
        }

        IReadOnlyList<TimerStatus> timerStatuses = null;
        if (_timerManager is not null)
        {
            timerStatuses = await _timerManager.AuditTimersAsync(session, env, ct).ConfigureAwait(false);
        }

        return DriftAnalyzer.Analyze(env, recordedRelease, liveContainers, liveHashes, timerStatuses);
    }

    private static async Task TryHashFileAsync(
        ISshSession session,
        string remotePath,
        string key,
        Dictionary<string, string> hashes,
        CancellationToken ct)
    {
        if (await session.FileExistsAsync(remotePath, ct).ConfigureAwait(false))
        {
            var bytes = await session.ReadFileAsync(remotePath, ct).ConfigureAwait(false);
            hashes[key] = DotEnvDocument.ComputeSha256(Encoding.UTF8.GetString(bytes));
        }
    }
}
