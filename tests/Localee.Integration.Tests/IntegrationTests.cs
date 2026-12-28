using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Localee.Cli;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;
using Localee.Core.Shell;
using Localee.Executors.Config;
using Localee.Executors.Ops;
using Localee.Executors.Ssh;
using Localee.Store;
using Xunit;

namespace Localee.Integration.Tests;

public sealed class SshIntegrationTests : IClassFixture<OpenSshDockerFixture>, IDisposable
{
    private readonly OpenSshDockerFixture _fixture;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"localee-it-home-{Guid.NewGuid():N}");

    public SshIntegrationTests(OpenSshDockerFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<(EncryptedSecretVault Vault, SecretRedactor Redactor, SshNetExecutor Executor, ServerDefinition PinnedServer)> ConnectPinnedAsync(CancellationToken ct)
    {
        var paths = new LocaleePaths(_tempDir);
        var vault = new EncryptedSecretVault(paths);
        await vault.InitializeAsync(VaultMode.DpapiOnly, ct: ct);
        var redactor = new SecretRedactor();
        var executor = new SshNetExecutor(vault, redactor);
        var ws = new Workspace();
        var server = _fixture.CreateServer();

        var unpinned = await Assert.ThrowsAsync<HostKeyUnpinnedException>(() =>
            executor.GetSessionAsync(ws, server, ct));
        Assert.StartsWith("SHA256:", unpinned.Fingerprint, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(unpinned.Algorithm));

        server.HostKeyFingerprintSha256 = unpinned.Fingerprint;
        server.HostKeyAlgorithm = unpinned.Algorithm;
        return (vault, redactor, executor, server);
    }

    [Fact]
    public async Task SshToFuHostKeyPinningMismatchAndPoolingWorkOverRealSsh()
    {
        if (!_fixture.Available)
        {
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var (vault, _, executor, server) = await ConnectPinnedAsync(ct);
        using var _v = vault;
        await using var _e = executor;

        var ws = new Workspace { Servers = [server] };
        var (ok, message, _, _) = await executor.TestConnectionAsync(ws, server, ct);
        Assert.True(ok, message);

        var session = await executor.GetSessionAsync(ws, server, ct);
        var res = await session.RunAsync(new RemoteCommand { Executable = "uname", Arguments = ["-s"] }, null, ct);
        Assert.True(res.Succeeded);
        Assert.Contains("Linux", res.StdOut);

        // Host key mismatch must hard-fail
        var mismatchSrv = _fixture.CreateServer("it-ssh-mismatch");
        mismatchSrv.HostKeyFingerprintSha256 = "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        await Assert.ThrowsAsync<HostKeyMismatchException>(() => executor.GetSessionAsync(ws, mismatchSrv, ct));
    }

    [Fact]
    public async Task SecretEnvIsRedactedTempCleanedUpAndAtomicWriteBacksUp()
    {
        if (!_fixture.Available)
        {
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var (vault, redactor, executor, server) = await ConnectPinnedAsync(ct);
        using var _v = vault;
        await using var _e = executor;

        var ws = new Workspace { Servers = [server] };
        var session = await executor.GetSessionAsync(ws, server, ct);

        const string secretValue = "UltraSecretStreamedValue!987654321";
        var res = await session.RunAsync(new RemoteCommand
        {
            Executable = "sh",
            Arguments = ["-c", "echo \"SECRET=$MY_TEST_SECRET\""],
            TempEnvSecrets = new Dictionary<string, string> { ["MY_TEST_SECRET"] = secretValue }
        }, null, ct);

        Assert.True(res.Succeeded, res.StdErr);
        Assert.DoesNotContain(secretValue, res.StdOut);
        Assert.Contains("[REDACTED:MY_TEST_SECRET]", res.StdOut);

        // No leftover temp env files
        var leftover = await session.RunAsync(new RemoteCommand
        {
            Executable = "sh",
            Arguments = ["-c", "ls -1 /tmp 2>/dev/null | grep -c '^localee-env-' || true"]
        }, null, ct);
        var leftoverCount = int.Parse(leftover.StdOut.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);
        Assert.Equal(0, leftoverCount);

        // Atomic write with 0600 mode and timestamped backup on second write
        var dir = $"/tmp/localee-atom-{Guid.NewGuid():N}";
        var file = dir + "/app.env";
        await session.WriteFileAtomicAsync(file, Encoding.UTF8.GetBytes("A=1\n"), 0x180, createRemoteBackup: true, ct);
        await session.WriteFileAtomicAsync(file, Encoding.UTF8.GetBytes("A=2\n"), 0x180, createRemoteBackup: true, ct);

        var content = Encoding.UTF8.GetString(await session.ReadFileAsync(file, ct));
        Assert.Equal("A=2\n", content);

        var modeRes = await session.RunAsync(new RemoteCommand { Executable = "stat", Arguments = ["-c", "%a", file] }, null, ct);
        Assert.Equal("600", modeRes.StdOut.Trim());

        var bakRes = await session.RunAsync(new RemoteCommand
        {
            Executable = "sh",
            Arguments = ["-c", $"ls -1 {dir} | grep -c '\\.localee\\..*\\.bak$' || true"]
        }, null, ct);
        Assert.True(int.Parse(bakRes.StdOut.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture) >= 1);
    }

    [Fact]
    public async Task RemoteLockContentionStaleClearAndReleaseWorkOverRealSsh()
    {
        if (!_fixture.Available)
        {
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var (vault, _, executor, server) = await ConnectPinnedAsync(ct);
        using var _v = vault;
        await using var _e = executor;

        var ws = new Workspace { Servers = [server] };
        var session = await executor.GetSessionAsync(ws, server, ct);
        var env = new EnvironmentDefinition { Id = "locktest@prod", DeployPath = $"/tmp/localee-lock-{Guid.NewGuid():N}" };
        var lockMgr = new RemoteLockManager();

        var lease = await lockMgr.AcquireAsync(session, env, "real-run-1", TimeSpan.FromMinutes(5), ct);
        var info = await lockMgr.InspectAsync(session, env, ct);
        Assert.NotNull(info);
        Assert.Equal("real-run-1", info.RunId);
        Assert.Equal(Environment.MachineName, info.Host);

        await Assert.ThrowsAsync<RemoteLockHeldException>(() =>
            lockMgr.AcquireAsync(session, env, "real-run-2", TimeSpan.FromMinutes(5), ct));

        await lease.DisposeAsync();
        Assert.Null(await lockMgr.InspectAsync(session, env, ct));

        // Stale lock auto-clear
        var lockPath = PosixShell.GetLockPath(env.DeployPath);
        var staleJson = "{\"environmentId\":\"locktest@prod\",\"lockPath\":\"" + lockPath + "\",\"host\":\"dead-host\",\"user\":\"ops\",\"pid\":1,\"runId\":\"stale-run\",\"acquiredAtUtc\":\"2020-01-01T00:00:00Z\",\"expiresAtUtc\":\"2020-01-01T00:01:00Z\"}";
        await session.RunAsync(new RemoteCommand
        {
            RawScript = $"mkdir -p {PosixShell.Quote(env.DeployPath)} {PosixShell.Quote(lockPath + ".d")} && printf '%s' {PosixShell.Quote(staleJson)} > {PosixShell.Quote(lockPath)}"
        }, null, ct);

        await using var lease2 = await lockMgr.AcquireAsync(session, env, "real-run-3", TimeSpan.FromMinutes(5), ct);
        var info2 = await lockMgr.InspectAsync(session, env, ct);
        Assert.Equal("real-run-3", info2.RunId);
    }

    [Fact]
    public async Task TunnelManagerForwardsLoopbackTcpThroughRealSsh()
    {
        if (!_fixture.Available)
        {
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var (vault, _, executor, server) = await ConnectPinnedAsync(ct);
        using var _v = vault;
        await using var _e = executor;

        var ws = new Workspace { Servers = [server] };
        await using var tunnels = new TunnelManager(executor);
        var info = await tunnels.OpenTunnelAsync(ws, server, "sshd-loopback", "127.0.0.1", _fixture.Port, 0, null, ct);

        Assert.True(info.LocalPort > 0);
        using var tcp = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await tcp.ConnectAsync("127.0.0.1", info.LocalPort, timeout.Token);
        var stream = tcp.GetStream();
        var buffer = new byte[64];
        var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), timeout.Token);
        var banner = Encoding.ASCII.GetString(buffer, 0, read);
        Assert.StartsWith("SSH-", banner, StringComparison.Ordinal);

        await tunnels.CloseTunnelAsync(info.Id, ct);
        Assert.Empty(tunnels.ActiveTunnels);
    }

    [Fact]
    public async Task ConfigManagerSnapshotDiffAndRollbackWorkOverRealSsh()
    {
        if (!_fixture.Available)
        {
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var (vault, _, executor, server) = await ConnectPinnedAsync(ct);
        using var _v = vault;
        await using var _e = executor;

        var paths = new LocaleePaths(_tempDir);
        var runStore = new JsonlRunStore(paths);
        var snapStore = new FileConfigSnapshotStore(paths);
        var cfgMgr = new ConfigManager(snapStore, runStore);

        var ws = new Workspace { Servers = [server] };
        var session = await executor.GetSessionAsync(ws, server, ct);

        var env = new EnvironmentDefinition { Id = "cfgtest@prod", DeployPath = $"/tmp/localee-cfg-{Guid.NewGuid():N}" };
        var envPath = PosixShell.CombineUnixPath(env.DeployPath, env.EnvFile);
        await session.WriteFileAtomicAsync(envPath, Encoding.UTF8.GetBytes("A=1\n"), 0x180, createRemoteBackup: false, ct);

        var diff = await cfgMgr.PreviewUpdateAsync(session, envPath, "A=2\nB=3\n", ct);
        Assert.True(diff.HasChanges);
        Assert.Contains("-A=1", diff.UnifiedDiff);
        Assert.Contains("+B=3", diff.UnifiedDiff);

        var snapshot = await cfgMgr.ApplyRemoteFileAsync(session, env, envPath, "A=2\nB=3\n", 0x180, dryRun: false, ct);
        var updated = Encoding.UTF8.GetString(await session.ReadFileAsync(envPath, ct));
        Assert.Equal("A=2\nB=3\n", updated);

        await cfgMgr.RollbackRemoteFileAsync(session, env, snapshot.SnapshotId, dryRun: false, ct);
        var restored = Encoding.UTF8.GetString(await session.ReadFileAsync(envPath, ct));
        Assert.Equal("A=1\n", restored);
    }

    [Fact]
    public async Task CliDryRunDeployStatusDriftBootstrapMaintenanceAndAuditOverRealSsh()
    {
        if (!_fixture.Available)
        {
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_tempDir);
        var wsStore = new JsonWorkspaceStore(paths);
        var server = _fixture.CreateServer();

        // Pin host key using real SSH first
        using (var vaultPin = new EncryptedSecretVault(paths))
        {
            await vaultPin.InitializeAsync(VaultMode.DpapiOnly, ct: ct);
            var redactorPin = new SecretRedactor();
            await using var execPin = new SshNetExecutor(vaultPin, redactorPin);
            var probeWs = new Workspace { Servers = [server] };
            var unpinned = await Assert.ThrowsAsync<HostKeyUnpinnedException>(() => execPin.GetSessionAsync(probeWs, server, ct));
            server.HostKeyFingerprintSha256 = unpinned.Fingerprint;
            server.HostKeyAlgorithm = unpinned.Algorithm;
        }

        var env = new EnvironmentDefinition
        {
            Id = "itapp@prod",
            AppId = "itapp",
            ServerId = server.Id,
            Name = "prod",
            DeployPath = $"/tmp/localee-cli-{Guid.NewGuid():N}",
            ComposeProject = "itapp-prod",
            ComposeFile = "docker-compose.yml",
            EnvFile = ".env.prod",
            GhcrTokenSecretRef = "${secret:it/GHCR_PAT}",
            Services = [new ServiceDefinition { Name = "api", ContainerName = "itapp-api" }]
        };
        var ws = new Workspace
        {
            Servers = [server],
            Apps = [new AppDefinition { Id = "itapp", Name = "IT App" }],
            Environments = [env]
        };
        await wsStore.SaveAsync(ws, ct: ct);

        using (var vault = new EncryptedSecretVault(paths))
        {
            await vault.InitializeAsync(VaultMode.DpapiOnly, ct: ct);
            await vault.SetSecretAsync("it/GHCR_PAT", "ghp_dryRunTestToken0123456789abcdef", ct: ct);
        }

        // Deploy dry-run
        var (deployCode, deployOut, deployErr) = await InvokeCliAsync(["deploy", "itapp@prod", "--tag", "v1.2.3", "--dry-run"], ct);
        Assert.Equal(0, deployCode);
        Assert.Contains("Dry-run", deployOut);
        Assert.DoesNotContain("ghp_dryRunTestToken", deployOut + deployErr);

        // Status
        var (statusCode, statusOut, _) = await InvokeCliAsync(["status"], ct);
        Assert.Equal(0, statusCode);
        Assert.Contains("itapp@prod", statusOut);

        // Drift detects missing container (docker absent => zero live containers) -> exit code 3
        var (driftCode, _, driftErr) = await InvokeCliAsync(["drift", "itapp@prod"], ct);
        Assert.Equal(3, driftCode);
        Assert.Contains("DRIFT", driftErr);
        Assert.Contains("MissingContainer", driftErr);

        // Bootstrap dry-run
        var (bootCode, bootOut, _) = await InvokeCliAsync(["bootstrap", "itapp@prod", "--dry-run"], ct);
        Assert.Equal(0, bootCode);
        Assert.Contains("Dry-run", bootOut);

        // Maintenance enable dry-run
        var (maintCode, maintOut, _) = await InvokeCliAsync(["maintenance", "itapp@prod", "--enable", "--dry-run"], ct);
        Assert.Equal(0, maintCode);
        Assert.Contains("Dry-run", maintOut);

        // Audit export
        var auditPath = Path.Combine(_tempDir, "audit-export.json");
        var (auditCode, _, _) = await InvokeCliAsync(["audit", "--export", auditPath], ct);
        Assert.Equal(0, auditCode);
        Assert.True(File.Exists(auditPath));

        // All local persisted logs/audit must not contain raw secrets
        var runFiles = Directory.GetFiles(paths.RunsDirectory, "*.jsonl", SearchOption.AllDirectories);
        Assert.NotEmpty(runFiles);
        foreach (var f in runFiles)
        {
            var text = await File.ReadAllTextAsync(f, ct);
            Assert.DoesNotContain("ghp_dryRunTestToken", text);
        }
    }

    private async Task<(int ExitCode, string StdOut, string StdErr)> InvokeCliAsync(string[] args, CancellationToken ct)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await CliApplication.RunAsync(args, stdout, stderr, _tempDir, ct);
        return (code, stdout.ToString(), stderr.ToString());
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }
    }
}
