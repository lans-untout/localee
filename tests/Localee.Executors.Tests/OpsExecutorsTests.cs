using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;
using Localee.Executors.Config;
using Localee.Executors.Deploy;
using Localee.Executors.Docker;
using Localee.Executors.Ops;
using Localee.Executors.Ssh;
using Localee.Store;
using Xunit;

namespace Localee.Executors.Tests;

public sealed class OpsExecutorsTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"localee-ops-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task DockerComposeParsesOomAndEnforcesAllowlist()
    {
        var ct = TestContext.Current.CancellationToken;
        var ssh = new ScriptedSshSession();
        ssh.OnCommand = cmd =>
        {
            if (cmd.Executable == "docker" && cmd.Arguments.Contains("ps"))
            {
                return new CommandResult
                {
                    ExitCode = 0,
                    StdOut = "{\"Service\":\"api\",\"Name\":\"k-api\",\"State\":\"exited\",\"Health\":\"unhealthy\",\"Image\":\"ghcr.io/x/api:v1\"}\n"
                };
            }

            if (cmd.Executable == "docker" && cmd.Arguments.Count > 0 && cmd.Arguments[0] == "inspect")
            {
                return new CommandResult
                {
                    ExitCode = 0,
                    StdOut = "/k-api|exited|unhealthy|4|true|137|sha256:abc123\n"
                };
            }

            return new CommandResult { ExitCode = 0, StdOut = "ok\n" };
        };

        var compose = new DockerComposeExecutor();
        var env = new EnvironmentDefinition
        {
            Id = "kissidougou@prod",
            DeployPath = "/mnt/untout/kissidougou",
            ComposeProject = "kissidougou-prod",
            AllowlistedMaintenanceCommands = ["docker compose exec -T api php artisan cache:clear"]
        };

        var statuses = await compose.GetStatusAsync(ssh, env, ct);
        Assert.Single(statuses);
        Assert.True(statuses[0].OomKilled);
        Assert.True(statuses[0].IsExit137);
        Assert.Equal(4, statuses[0].RestartCount);
        Assert.Equal("sha256:abc123", statuses[0].ImageDigest);

        // Allowlisted command succeeds; arbitrary command throws UnauthorizedAccessException
        var ok = await compose.RunAllowlistedCommandAsync(ssh, env, "docker compose exec -T api php artisan cache:clear", ct);
        Assert.True(ok.Succeeded);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            compose.RunAllowlistedCommandAsync(ssh, env, "rm -rf /", ct));
    }

    [Fact]
    public async Task DatabaseManagerRejectsMutatingSqlAndRunsReadOnlySelect()
    {
        var ct = TestContext.Current.CancellationToken;
        var ssh = new ScriptedSshSession();
        string capturedStdin = null;
        ssh.OnCommand = cmd =>
        {
            if (cmd.StdinBytes is not null)
            {
                capturedStdin = Encoding.UTF8.GetString(cmd.StdinBytes);
            }

            return new CommandResult
            {
                ExitCode = 0,
                StdOut = "BEGIN\nSET\nid\tname\n1\talpha\nCOMMIT\n"
            };
        };

        var db = new DatabaseManager();
        var env = new EnvironmentDefinition
        {
            Id = "kissidougou@prod",
            BackupPolicy = new BackupPolicy { PostgresContainer = "untout-postgres", Databases = ["kissidougou_app"] }
        };

        var blocked = await db.ExecuteReadOnlyQueryAsync(ssh, env, "kissidougou_app", "DELETE FROM users;", 10, ct);
        Assert.NotNull(blocked.Error);
        Assert.Contains("read-only", blocked.Error, StringComparison.OrdinalIgnoreCase);

        var ok = await db.ExecuteReadOnlyQueryAsync(ssh, env, "kissidougou_app", "SELECT id, name FROM items LIMIT 5;", 10, ct);
        Assert.Null(ok.Error);
        Assert.Contains("BEGIN TRANSACTION READ ONLY", capturedStdin);
        Assert.Equal(["id", "name"], ok.Columns);
        Assert.Single(ok.Rows);
        Assert.Equal("alpha", ok.Rows[0][1]);
    }

    [Fact]
    public async Task NginxApplyAutoRollsBackWhenNginxTestFails()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_tempDir);
        var snapStore = new FileConfigSnapshotStore(paths);
        var runStore = new JsonlRunStore(paths);
        var wsStore = new JsonWorkspaceStore(paths);
        using var vault = new EncryptedSecretVault(paths);
        await vault.InitializeAsync(VaultMode.DpapiOnly, ct: ct);

        var ssh = new ScriptedSshSession();
        ssh.Files["/etc/nginx/sites-available/app-prod.conf"] = Encoding.UTF8.GetBytes("server { listen 80; # good }\n");
        ssh.OnCommand = cmd =>
        {
            if (cmd.Executable == "nginx" && cmd.Arguments.Contains("-t"))
            {
                return new CommandResult { ExitCode = 1, StdErr = "nginx: invalid directive" };
            }

            return new CommandResult { ExitCode = 0 };
        };

        var sshExec = new SingleSessionExecutor(ssh);
        var redactor = new SecretRedactor();
        var cfgMgr = new ConfigManager(snapStore, runStore);
        var nginx = new NginxManager(sshExec, cfgMgr, vault, redactor, runStore, wsStore, new RemoteLockManager());

        var ws = new Workspace
        {
            Servers = [new ServerDefinition { Id = "srv-1", Host = "10.0.0.1" }],
            Apps = [new AppDefinition { Id = "app" }],
            Environments = [new EnvironmentDefinition { Id = "app@prod", AppId = "app", ServerId = "srv-1", DeployPath = "/srv/app", NginxSitePath = "/etc/nginx/sites-available/app-prod.conf" }]
        };

        var res = await nginx.ApplySiteAndReloadAsync(ws, ws.Environments[0], "server { broken_directive; }", ExecutionMode.Execute, ct: ct);
        Assert.False(res.Succeeded);

        // Compensation must have restored the original good config!
        var finalContent = Encoding.UTF8.GetString(ssh.Files["/etc/nginx/sites-available/app-prod.conf"]);
        Assert.Contains("# good", finalContent);
    }

    [Fact]
    public async Task DiagnosticsCollectorRedactsSecretsInOutputZip()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_tempDir);
        var runStore = new JsonlRunStore(paths);
        using var vault = new EncryptedSecretVault(paths);
        await vault.InitializeAsync(VaultMode.DpapiOnly, ct: ct);
        await vault.SetSecretAsync("app/prod/DB_PASS", "UltraSecretPassword!789", ct: ct);

        var ssh = new ScriptedSshSession();
        ssh.OnCommand = cmd =>
        {
            if (cmd.Executable == "docker" && cmd.Arguments.Contains("logs"))
            {
                return new CommandResult { ExitCode = 0, StdOut = "ERROR connecting postgres://u:UltraSecretPassword!789@pg/db\n" };
            }

            return new CommandResult { ExitCode = 0, StdOut = string.Empty };
        };

        var redactor = new SecretRedactor();
        var sshExec = new SingleSessionExecutor(ssh);
        var compose = new DockerComposeExecutor();
        var drift = new DriftDetector(sshExec, compose);
        var audit = new ServerAuditExecutor();
        var collector = new DiagnosticsCollector(sshExec, vault, redactor, compose, drift, runStore, audit);

        var ws = new Workspace
        {
            Servers = [new ServerDefinition { Id = "srv-1", Host = "10.0.0.1" }],
            Environments = [new EnvironmentDefinition { Id = "app@prod", AppId = "app", ServerId = "srv-1", DeployPath = "/srv/app" }]
        };

        var zipPath = Path.Combine(_tempDir, "diag.zip");
        var bundle = await collector.ExportBundleAsync(ws, ws.Environments[0], zipPath, ct);

        Assert.True(File.Exists(zipPath));
        Assert.True(bundle.FileCount >= 5);

        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            var text = await reader.ReadToEndAsync(ct);
            Assert.DoesNotContain("UltraSecretPassword!789", text);
        }
    }

    [Fact]
    public void DeployBuildsPerServiceImageEnvironmentVariables()
    {
        var env = new EnvironmentDefinition
        {
            Id = "app@prod",
            Images = new(StringComparer.OrdinalIgnoreCase)
            {
                ["backend"] = "ghcr.io/lans-untout/kissidougou-api",
                ["worker"] = "ghcr.io/lans-untout/kissidougou-worker",
                ["frontend"] = "ghcr.io/lans-untout/kissidougou-web",
                ["web"] = "ghcr.io/lans-untout/untout-web",
                ["api"] = "ghcr.io/lans-untout/silatigui-api",
                ["agent"] = "ghcr.io/lans-untout/silatigui-agent",
                ["migrator"] = "ghcr.io/lans-untout/silatigui-migrator",
                ["postgres"] = "postgres:15-alpine"
            }
        };

        var map = DeployExecutor.BuildImageEnvironment(env, "59f45da");

        Assert.Equal("59f45da", map["IMAGE_TAG"]);
        Assert.Equal("ghcr.io/lans-untout/kissidougou-api:59f45da", map["BACKEND_IMAGE"]);
        Assert.Equal("ghcr.io/lans-untout/kissidougou-worker:59f45da", map["WORKER_IMAGE"]);
        Assert.Equal("ghcr.io/lans-untout/kissidougou-web:59f45da", map["FRONTEND_IMAGE"]);
        Assert.Equal("ghcr.io/lans-untout/untout-web:59f45da", map["WEB_IMAGE"]);
        Assert.Equal("ghcr.io/lans-untout/silatigui-api:59f45da", map["API_IMAGE"]);
        Assert.Equal("ghcr.io/lans-untout/silatigui-agent:59f45da", map["AGENT_IMAGE"]);
        Assert.Equal("ghcr.io/lans-untout/silatigui-migrator:59f45da", map["MIGRATOR_IMAGE"]);
        Assert.Equal("postgres:15-alpine", map["POSTGRES_IMAGE"]);
    }

    [Fact]
    public async Task DeployDryRunPlansStepsWithoutMutating()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_tempDir);
        var runStore = new JsonlRunStore(paths);
        var wsStore = new JsonWorkspaceStore(paths);
        var snapStore = new FileConfigSnapshotStore(paths);
        using var vault = new EncryptedSecretVault(paths);
        await vault.InitializeAsync(VaultMode.DpapiOnly, ct: ct);

        var ssh = new ScriptedSshSession();
        var executedCommands = 0;
        ssh.OnCommand = _ => { executedCommands++; return new CommandResult { ExitCode = 0 }; };

        var sshExec = new SingleSessionExecutor(ssh);
        var redactor = new SecretRedactor();
        var deploy = new DeployExecutor(
            sshExec, vault, redactor, runStore, wsStore, new RemoteLockManager(),
            new DockerComposeExecutor(), new ConfigManager(snapStore, runStore),
            new Localee.Executors.Registry.GhcrRegistryClient(),
            new Localee.Executors.Registry.GitHubReleaseNotesClient(),
            new Localee.Executors.Probes.DnsProbe(),
            new Localee.Executors.Probes.HttpProbe());

        var ws = new Workspace
        {
            Servers = [new ServerDefinition { Id = "srv-1", Host = "10.0.0.1" }],
            Apps = [new AppDefinition { Id = "kissidougou", Name = "Kissidougou" }],
            Environments =
            [
                new EnvironmentDefinition
                {
                    Id = "kissidougou@prod",
                    AppId = "kissidougou",
                    ServerId = "srv-1",
                    DeployPath = "/mnt/untout/kissidougou",
                    ComposeProject = "kissidougou-prod",
                    HealthUrls = ["https://kissidougou.com/health"]
                }
            ]
        };

        var result = await deploy.DeployAsync(ws, ws.Environments[0], "v1.2.3", ExecutionMode.DryRun, ct: ct);
        Assert.True(result.Succeeded);
        Assert.True(result.Run.DryRun);
        Assert.Equal(0, executedCommands);
        Assert.True(result.Plans.Count >= 4);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class SingleSessionExecutor(ISshSession session) : ISshExecutor
    {
        public Task<ISshSession> GetSessionAsync(Workspace workspace, ServerDefinition server, CancellationToken ct = default) => Task.FromResult(session);
        public Task<(bool Ok, string Message, string ObservedFingerprint, string Algorithm)> TestConnectionAsync(Workspace workspace, ServerDefinition server, CancellationToken ct = default) => Task.FromResult((true, "OK", "SHA256:x", "ssh-ed25519"));
        public Task InvalidatePoolAsync(string serverId) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ScriptedSshSession : ISshSession
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
        public Func<RemoteCommand, CommandResult> OnCommand { get; set; }
        public ServerDefinition Server { get; } = new() { Id = "srv-1", Host = "10.0.0.1" };

        public Task<CommandResult> RunAsync(RemoteCommand command, IProgress<OutputLine> output = null, CancellationToken ct = default)
        {
            var res = OnCommand is not null ? OnCommand(command) : new CommandResult { ExitCode = 0 };
            if (!string.IsNullOrEmpty(res.StdOut))
            {
                output?.Report(new OutputLine(DateTimeOffset.UtcNow, res.StdOut, false));
            }

            return Task.FromResult(res);
        }

        public Task<byte[]> ReadFileAsync(string remotePath, CancellationToken ct = default) =>
            Task.FromResult(Files.TryGetValue(remotePath, out var b) ? b : Array.Empty<byte>());

        public Task<bool> FileExistsAsync(string remotePath, CancellationToken ct = default) =>
            Task.FromResult(Files.ContainsKey(remotePath));

        public Task WriteFileAtomicAsync(string remotePath, ReadOnlyMemory<byte> content, int unixModeOctal = 420, bool createRemoteBackup = true, CancellationToken ct = default)
        {
            Files[remotePath] = content.ToArray();
            return Task.CompletedTask;
        }

        public Task<IAsyncDisposable> OpenLocalForwardAsync(int localPort, string remoteHost, int remotePort, CancellationToken ct = default) =>
            Task.FromResult<IAsyncDisposable>(new NoopDisposable());

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        private sealed class NoopDisposable : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }
}
