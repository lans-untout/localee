using System;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Shell;
using Localee.Store;

namespace Localee.Executors.Ssh;

/// <summary>
/// Atomic remote per-environment lock (.localee.lock) shared across WPF App, CLI, and multiple workstations.
/// Uses atomic mkdir (.localee.lock.d) to prevent races across SSH sessions, storing lock metadata JSON inside.
/// </summary>
public sealed class RemoteLockManager : IRemoteLockManager
{
    private readonly IRunStore _auditStore;

    public RemoteLockManager(IRunStore auditStore = null)
    {
        _auditStore = auditStore;
    }

    public async Task<IAsyncDisposable> AcquireAsync(
        ISshSession session,
        EnvironmentDefinition env,
        string runId,
        TimeSpan ttl,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(env);

        var lockPath = PosixShell.GetLockPath(env.DeployPath);
        var lockDir = lockPath + ".d";
        var now = DateTimeOffset.UtcNow;

        var info = new RemoteLockInfo
        {
            EnvironmentId = env.Id,
            LockPath = lockPath,
            Host = Environment.MachineName,
            User = Environment.UserName,
            Pid = Environment.ProcessId,
            RunId = runId,
            AcquiredAtUtc = now,
            ExpiresAtUtc = now + ttl
        };

        var payloadJson = JsonSerializer.Serialize(info, StoreJson.Compact);
        var acquireScript = $"""
            mkdir -p {PosixShell.Quote(env.DeployPath)}
            if mkdir {PosixShell.Quote(lockDir)} 2>/dev/null; then
              printf '%s\n' {PosixShell.Quote(payloadJson)} > {PosixShell.Quote(lockPath)}
              exit 0
            else
              exit 42
            fi
            """;

        var res = await session.RunAsync(new RemoteCommand
        {
            RawScript = acquireScript,
            Timeout = TimeSpan.FromSeconds(15)
        }, null, ct).ConfigureAwait(false);

        if (res.ExitCode == 42)
        {
            var existing = await InspectAsync(session, env, ct).ConfigureAwait(false);
            if (existing is not null && existing.IsStale)
            {
                await ForceUnlockAsync(session, env, $"Auto-cleared stale lock expired at {existing.ExpiresAtUtc:u}", ct).ConfigureAwait(false);
                var retry = await session.RunAsync(new RemoteCommand
                {
                    RawScript = acquireScript,
                    Timeout = TimeSpan.FromSeconds(15)
                }, null, ct).ConfigureAwait(false);

                if (retry.Succeeded)
                {
                    return new RemoteLockLease(session, env, lockPath, lockDir, info, ttl);
                }
            }

            throw new RemoteLockHeldException(existing ?? new RemoteLockInfo
            {
                EnvironmentId = env.Id,
                LockPath = lockPath,
                Host = "unknown",
                User = "unknown",
                RunId = "unknown",
                AcquiredAtUtc = now,
                ExpiresAtUtc = now + ttl
            });
        }

        if (!res.Succeeded)
        {
            throw new InvalidOperationException($"Failed to acquire remote lock '{lockPath}' (exit {res.ExitCode}): {res.StdErr}");
        }

        return new RemoteLockLease(session, env, lockPath, lockDir, info, ttl);
    }

    public async Task<RemoteLockInfo> InspectAsync(ISshSession session, EnvironmentDefinition env, CancellationToken ct = default)
    {
        var lockPath = PosixShell.GetLockPath(env.DeployPath);
        var lockDir = lockPath + ".d";

        var res = await session.RunAsync(new RemoteCommand
        {
            RawScript = $"if [ -d {PosixShell.Quote(lockDir)} ] && [ -f {PosixShell.Quote(lockPath)} ]; then cat {PosixShell.Quote(lockPath)}; fi",
            Timeout = TimeSpan.FromSeconds(10)
        }, null, ct).ConfigureAwait(false);

        if (!res.Succeeded || string.IsNullOrWhiteSpace(res.StdOut))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RemoteLockInfo>(res.StdOut.Trim(), StoreJson.Compact);
        }
        catch
        {
            return new RemoteLockInfo
            {
                EnvironmentId = env.Id,
                LockPath = lockPath,
                Host = "unparseable",
                User = "unknown",
                RunId = "unknown",
                AcquiredAtUtc = DateTimeOffset.UtcNow,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5)
            };
        }
    }

    public async Task ForceUnlockAsync(ISshSession session, EnvironmentDefinition env, string reason, CancellationToken ct = default)
    {
        var lockPath = PosixShell.GetLockPath(env.DeployPath);
        var lockDir = lockPath + ".d";

        await session.RunAsync(new RemoteCommand
        {
            RawScript = $"rm -rf {PosixShell.Quote(lockDir)} {PosixShell.Quote(lockPath)}",
            Timeout = TimeSpan.FromSeconds(15)
        }, null, ct).ConfigureAwait(false);

        if (_auditStore is not null)
        {
            await _auditStore.AppendAuditAsync(new AuditEntry
            {
                Action = "RemoteLockForceUnlocked",
                EnvironmentId = env.Id,
                ServerId = env.ServerId,
                Success = true,
                Details = $"Force-unlocked {lockPath}. Reason: {reason}"
            }, ct).ConfigureAwait(false);
        }
    }

    private sealed class RemoteLockLease : IAsyncDisposable
    {
        private readonly ISshSession _session;
        private readonly string _lockPath;
        private readonly string _lockDir;
        private readonly RemoteLockInfo _info;
        private readonly TimeSpan _ttl;
        private readonly CancellationTokenSource _renewCts = new();
        private readonly Task _renewLoop;
        private bool _disposed;

        public RemoteLockLease(
            ISshSession session,
            EnvironmentDefinition env,
            string lockPath,
            string lockDir,
            RemoteLockInfo info,
            TimeSpan ttl)
        {
            _session = session;
            _lockPath = lockPath;
            _lockDir = lockDir;
            _info = info;
            _ttl = ttl;
            _renewLoop = RunRenewLoopAsync(env.Id, _renewCts.Token);
        }

        private async Task RunRenewLoopAsync(string envId, CancellationToken ct)
        {
            var interval = TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(30).Ticks, _ttl.Ticks / 3));
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(interval, ct).ConfigureAwait(false);
                    _info.ExpiresAtUtc = DateTimeOffset.UtcNow + _ttl;
                    var json = JsonSerializer.Serialize(_info, StoreJson.Compact);
                    await _session.RunAsync(new RemoteCommand
                    {
                        RawScript = $"if [ -d {PosixShell.Quote(_lockDir)} ]; then printf '%s\\n' {PosixShell.Quote(json)} > {PosixShell.Quote(_lockPath)}; fi",
                        Timeout = TimeSpan.FromSeconds(10)
                    }, null, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Best-effort lease renewal
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await _renewCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await _renewLoop.ConfigureAwait(false);
            }
            catch
            {
                // Ignore cancelled renewal
            }

            _renewCts.Dispose();

            try
            {
                await _session.RunAsync(new RemoteCommand
                {
                    RawScript = $"rm -rf {PosixShell.Quote(_lockDir)} {PosixShell.Quote(_lockPath)}",
                    Timeout = TimeSpan.FromSeconds(10)
                }, null, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort unlock on dispose
            }
        }
    }
}
