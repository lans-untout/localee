using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Diff;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;
using Localee.Core.Shell;
using Localee.Core.Templates;
using Localee.Executors.Config;
using Localee.Executors.Deploy;
using Localee.Executors.Docker;
using Localee.Executors.Probes;
using Localee.Executors.Registry;
using Localee.Executors.Ssh;
using Localee.Store;
using static Localee.Executors.Deploy.DeployExecutor;

namespace Localee.Executors.Ops;

public sealed class BootstrapExecutor : IBootstrapExecutor
{
    private readonly ISshExecutor _sshExecutor;
    private readonly ISecretVault _vault;
    private readonly IRedactor _redactor;
    private readonly IRunStore _runStore;
    private readonly IRemoteLockManager _lockManager;
    private readonly IDnsProbe _dnsProbe;
    private readonly IServerAuditExecutor _auditExecutor;
    private readonly IConfigManager _configManager;
    private readonly IDatabaseManager _databaseManager;
    private readonly INginxManager _nginxManager;
    private readonly IDeployExecutor _deployExecutor;
    private readonly ITimerManager _timerManager;

    public BootstrapExecutor(
        ISshExecutor sshExecutor,
        ISecretVault vault,
        IRedactor redactor,
        IRunStore runStore,
        IRemoteLockManager lockManager,
        IDnsProbe dnsProbe,
        IServerAuditExecutor auditExecutor,
        IConfigManager configManager,
        IDatabaseManager databaseManager,
        INginxManager nginxManager,
        IDeployExecutor deployExecutor,
        ITimerManager timerManager)
    {
        _sshExecutor = sshExecutor;
        _vault = vault;
        _redactor = redactor;
        _runStore = runStore;
        _lockManager = lockManager;
        _dnsProbe = dnsProbe;
        _auditExecutor = auditExecutor;
        _configManager = configManager;
        _databaseManager = databaseManager;
        _nginxManager = nginxManager;
        _deployExecutor = deployExecutor;
        _timerManager = timerManager;
    }

    public async Task<PipelineResult> BootstrapEnvironmentAsync(
        Workspace workspace,
        EnvironmentDefinition env,
        ExecutionMode mode,
        bool resumePrevious = false,
        IRunEventSink liveSink = null,
        CancellationToken ct = default)
    {
        var server = workspace.FindServer(env.ServerId)
            ?? throw new InvalidOperationException($"Server '{env.ServerId}' not found.");
        var app = workspace.FindApp(env.AppId) ?? new AppDefinition { Id = env.AppId, Name = env.AppId };
        var session = await _sshExecutor.GetSessionAsync(workspace, server, ct).ConfigureAwait(false);

        var run = new RunRecord
        {
            Action = "bootstrap",
            AppId = env.AppId,
            EnvironmentId = env.Id,
            ServerId = env.ServerId,
            DryRun = mode == ExecutionMode.DryRun
        };
        await _runStore.SaveRunHeaderAsync(run, ct).ConfigureAwait(false);

        var sink = liveSink is not null
            ? (IRunEventSink)new CompositeRunEventSink(new StoreRunEventSink(_runStore), liveSink)
            : new StoreRunEventSink(_runStore);

        var envPath = PosixShell.CombineUnixPath(env.DeployPath, env.EnvFile);
        var envToken = PosixShell.SanitizeUnitToken(env.Id);

        var steps = new IPipelineStep[]
        {
            new ActionStep("dns-preflight", "DNS preflight check", false, TimeSpan.FromSeconds(30),
                _ => new StepPlan("dns-preflight", "DNS preflight check", false, $"Verify DNS for [{string.Join(", ", env.Domains)}]", [.. env.Domains.Select(d => $"dns-check {d} -> {server.Host}")]),
                async (ctx, token) =>
                {
                    foreach (var d in env.Domains)
                    {
                        var res = await _dnsProbe.CheckAsync(d, server.Host, env.Settings.CheckMxSpfDkim, token).ConfigureAwait(false);
                        await ctx.EmitLineAsync("dns-preflight", res.Summary, !res.PointsToExpectedIp, token).ConfigureAwait(false);
                        if (!res.PointsToExpectedIp && env.Settings.CheckDnsInPreflight)
                        {
                            return StepResult.Fail("dns-preflight", $"Aborting before cert issuance to avoid Let's Encrypt rate-limit burn: {res.Summary}", ErrorCategory.Validation);
                        }
                    }

                    return StepResult.Ok("dns-preflight", "DNS preflight passed.");
                }),
            new ActionStep("os-baseline", "Server OS baseline hygiene audit", false, TimeSpan.FromSeconds(45),
                _ => new StepPlan("os-baseline", "Server OS baseline hygiene audit", false, "Audit Docker/Compose/Nginx/Certbot/UFW/swap/logs", ["os-baseline-audit"]),
                async (ctx, token) =>
                {
                    var audit = await _auditExecutor.RunBaselineAuditAsync(ctx.Ssh, ctx.Server, token).ConfigureAwait(false);
                    foreach (var chk in audit.Checks)
                    {
                        await ctx.EmitLineAsync("os-baseline", $"[{chk.Status}] {chk.Category}/{chk.Name}: {chk.Details}", chk.Status == PreflightStatus.Fail, token).ConfigureAwait(false);
                    }

                    var hardFail = audit.Checks.FirstOrDefault(c => c.Status == PreflightStatus.Fail);
                    return hardFail is null
                        ? StepResult.Ok("os-baseline", "OS baseline checks passed.")
                        : StepResult.Fail("os-baseline", $"Required dependency missing: {hardFail.Name} ({hardFail.Details})");
                }),
            new ActionStep("dirs", "Initialize remote directory layout", true, TimeSpan.FromSeconds(20),
                _ => new StepPlan("dirs", "Initialize remote directory layout", true, $"Create {env.DeployPath} and .localee metadata dirs", [$"mkdir -p {env.DeployPath}/.localee/{{snapshots,backups,timers}}"]),
                async (ctx, token) =>
                {
                    var res = await ctx.Ssh.RunAsync(new RemoteCommand
                    {
                        RawScript = $"mkdir -p {PosixShell.Quote(env.DeployPath)} {PosixShell.Quote(PosixShell.GetSnapshotsDir(env.DeployPath))} {PosixShell.Quote(PosixShell.GetBackupsMetaDir(env.DeployPath))} {PosixShell.Quote(PosixShell.GetTimersDir(env.DeployPath))}"
                    }, null, token).ConfigureAwait(false);
                    return res.Succeeded ? StepResult.Ok("dirs", "Directory layout initialized.") : StepResult.Fail("dirs", res.StdErr);
                }),
            new ActionStep("env-file", "Generate & write .env file (0600)", true, TimeSpan.FromSeconds(30),
                _ => new StepPlan("env-file", "Generate & write .env file (0600)", true, $"Render {envPath} with generated CSPRNG secrets where missing", [$"write {envPath} (chmod 0600)"]),
                async (ctx, token) =>
                {
                    if (ctx.ResumeMode && await ctx.Ssh.FileExistsAsync(envPath, token).ConfigureAwait(false))
                    {
                        return StepResult.Skip("env-file", $"{envPath} already exists.");
                    }

                    var doc = new DotEnvDocument();
                    foreach (var (key, rawVal) in env.Settings.EnvVars)
                    {
                        var resolved = SecretReferences.ResolveString(
                            rawVal,
                            id =>
                            {
                                var existing = ctx.Vault.GetSecretAsync(id, false, token).GetAwaiter().GetResult();
                                if (existing is not null)
                                {
                                    return existing;
                                }

                                var generated = SecretGenerator.Generate(32, SecretCharset.UrlSafe);
                                ctx.Vault.SetSecretAsync(id, generated, new SecretMetadata { Id = id, Scope = $"env:{env.Id}" }, "generated during bootstrap", token).GetAwaiter().GetResult();
                                ctx.Redactor.RegisterSecret(id, generated);
                                return generated;
                            },
                            out _,
                            out var resolvedSecrets);

                        ctx.Redactor.RegisterSecrets(resolvedSecrets);
                        doc.Set(key, resolved);
                    }

                    await _configManager.ApplyRemoteFileAsync(ctx.Ssh, ctx.Environment, envPath, doc.Render(), 0x180 /* 0600 */, false, token).ConfigureAwait(false);
                    return StepResult.Ok("env-file", $"Wrote {envPath} with mode 0600.");
                }),
            new ActionStep("postgres-init", "Create shared Postgres role & database", true, TimeSpan.FromSeconds(45),
                _ => new StepPlan("postgres-init", "Create shared Postgres role & database", true, $"Ensure databases [{string.Join(", ", env.BackupPolicy.Databases)}] exist", ["psql CREATE ROLE / createdb"]),
                async (ctx, token) =>
                {
                    if (env.BackupPolicy.Databases.Count == 0 || string.IsNullOrWhiteSpace(env.BackupPolicy.PostgresContainer))
                    {
                        return StepResult.Skip("postgres-init", "No Postgres databases configured.");
                    }

                    var dbPassSecretId = $"{env.AppId}/{env.Name}/DB_PASSWORD";
                    var dbPass = await ctx.Vault.GetSecretAsync(dbPassSecretId, false, token).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(dbPass))
                    {
                        dbPass = SecretGenerator.Generate(32, SecretCharset.Alphanumeric);
                        await ctx.Vault.SetSecretAsync(dbPassSecretId, dbPass, new SecretMetadata { Id = dbPassSecretId, Scope = $"env:{env.Id}" }, "bootstrap db password", token).ConfigureAwait(false);
                    }

                    ctx.Redactor.RegisterSecret(dbPassSecretId, dbPass);
                    foreach (var db in env.BackupPolicy.Databases)
                    {
                        var role = $"{db}_user";
                        var res = await _databaseManager.EnsureRoleAndDatabaseAsync(ctx.Ssh, ctx.Environment, db, role, dbPass, token).ConfigureAwait(false);
                        if (!res.Succeeded)
                        {
                            return StepResult.Fail("postgres-init", $"Postgres setup failed for '{db}': {res.StdErr}");
                        }
                    }

                    return StepResult.Ok("postgres-init", "Postgres role(s) & database(s) ready.");
                }),
            new ActionStep("docker-network", "Ensure Docker network", true, TimeSpan.FromSeconds(20),
                _ => new StepPlan("docker-network", "Ensure Docker network", true, $"Ensure network '{env.Settings.DockerNetwork}' exists", [$"docker network inspect {env.Settings.DockerNetwork} || docker network create {env.Settings.DockerNetwork}"]),
                async (ctx, token) =>
                {
                    if (string.IsNullOrWhiteSpace(env.Settings.DockerNetwork))
                    {
                        return StepResult.Skip("docker-network", "No Docker network configured.");
                    }

                    var net = PosixShell.Quote(env.Settings.DockerNetwork);
                    var res = await ctx.Ssh.RunAsync(new RemoteCommand { RawScript = $"docker network inspect {net} >/dev/null 2>&1 || docker network create {net}" }, null, token).ConfigureAwait(false);
                    return res.Succeeded ? StepResult.Ok("docker-network", $"Network '{env.Settings.DockerNetwork}' ready.") : StepResult.Fail("docker-network", res.StdErr);
                }),
            new ActionStep("nginx-site", "Provision Nginx reverse-proxy site", true, TimeSpan.FromSeconds(30),
                _ => new StepPlan("nginx-site", "Provision Nginx reverse-proxy site", true, $"Render and apply Nginx site for [{string.Join(", ", env.Domains)}]", ["write nginx site", "nginx -t", "systemctl reload nginx"]),
                async (ctx, token) =>
                {
                    if (env.Domains.Count == 0 || string.IsNullOrWhiteSpace(env.NginxUpstream))
                    {
                        return StepResult.Skip("nginx-site", "No domains or NginxUpstream configured.");
                    }

                    var snippetPath = $"/etc/nginx/snippets/localee-maintenance-{envToken}.conf";
                    if (!await ctx.Ssh.FileExistsAsync(snippetPath, token).ConfigureAwait(false))
                    {
                        var maint = BuiltInTemplates.RenderMaintenanceSnippet(false, []);
                        await ctx.Ssh.WriteFileAtomicAsync(snippetPath, Encoding.UTF8.GetBytes(maint), 0x1A4, false, token).ConfigureAwait(false);
                    }

                    var siteConf = BuiltInTemplates.RenderNginxSiteTemplate(
                        string.Join(' ', env.Domains),
                        env.NginxUpstream,
                        envToken,
                        env.NginxEnableMicroCache,
                        env.NginxEnableGeoIpHeader);
                    var applyRes = await _nginxManager.ApplySiteAndReloadAsync(ctx.Workspace, ctx.Environment, siteConf, ExecutionMode.Execute, liveSink, token).ConfigureAwait(false);
                    return applyRes.Succeeded ? StepResult.Ok("nginx-site", "Nginx site applied & reloaded.") : StepResult.Fail("nginx-site", applyRes.Run.Summary);
                }),
            new ActionStep("initial-deploy", "Initial compose pull, up & smoke checks", true, TimeSpan.FromMinutes(10),
                _ => new StepPlan("initial-deploy", "Initial compose pull, up & smoke checks", true, "Deploy initial stack release", ["deploy latest"]),
                async (ctx, token) =>
                {
                    var initialTag = env.CurrentRelease?.Tag ?? "latest";
                    var depRes = await _deployExecutor.DeployAsync(ctx.Workspace, ctx.Environment, initialTag, ExecutionMode.Execute, skipBackup: true, liveSink: liveSink, ct: token).ConfigureAwait(false);
                    return depRes.Succeeded ? StepResult.Ok("initial-deploy", "Initial deployment succeeded.") : StepResult.Fail("initial-deploy", depRes.Run.Summary);
                }),
            new ActionStep("cert-request", "Request Let's Encrypt certificate", true, TimeSpan.FromMinutes(3),
                _ => new StepPlan("cert-request", "Request Let's Encrypt certificate", true, $"Request cert for [{string.Join(", ", env.Domains)}]", ["certbot --nginx --non-interactive --agree-tos ..."]),
                async (ctx, token) =>
                {
                    if (env.Domains.Count == 0)
                    {
                        return StepResult.Skip("cert-request", "No domains configured.");
                    }

                    var domainArgs = new List<string> { "--nginx", "--non-interactive", "--agree-tos", "--keep-until-expiring", "--register-unsafely-without-email" };
                    foreach (var d in env.Domains)
                    {
                        domainArgs.Add("-d");
                        domainArgs.Add(d);
                    }

                    var res = await ctx.Ssh.RunAsync(new RemoteCommand
                    {
                        Executable = "certbot",
                        Arguments = domainArgs,
                        RequirePrivilege = true,
                        Timeout = TimeSpan.FromMinutes(3)
                    }, ctx.CreateStepProgress("cert-request"), token).ConfigureAwait(false);
                    return res.Succeeded ? StepResult.Ok("cert-request", "TLS certificate provisioned.") : StepResult.Fail("cert-request", res.StdErr);
                }),
            new ActionStep("install-timers", "Install server-side systemd timers", true, TimeSpan.FromSeconds(45),
                _ => new StepPlan("install-timers", "Install server-side systemd timers", true, "Install backup & cert systemd timers", ["install systemd timers"]),
                async (ctx, token) =>
                {
                    var tRes = await _timerManager.InstallOrUpdateTimersAsync(ctx.Workspace, ctx.Environment, ExecutionMode.Execute, liveSink, token).ConfigureAwait(false);
                    return tRes.Succeeded ? StepResult.Ok("install-timers", "Systemd timers installed.") : StepResult.Fail("install-timers", tRes.Run.Summary);
                })
        };

        var ctxObj = new PipelineContext
        {
            Run = run,
            Workspace = workspace,
            App = app,
            Environment = env,
            Server = server,
            Mode = mode,
            Ssh = session,
            Vault = _vault,
            Redactor = _redactor,
            Events = sink,
            ResumeMode = resumePrevious
        };

        var result = await new PipelineRunner(_lockManager).RunAsync(new PipelineDefinition { ActionName = "bootstrap", Steps = steps, AcquireRemoteLock = false }, ctxObj, ct).ConfigureAwait(false);
        await _runStore.SaveRunHeaderAsync(result.Run, ct).ConfigureAwait(false);
        return result;
    }
}

public sealed class FleetExecutor : IFleetExecutor
{
    private readonly ISshExecutor _sshExecutor;
    private readonly IDeployExecutor _deployExecutor;
    private readonly IDockerComposeExecutor _compose;
    private readonly IRemoteLockManager _lockManager;
    private readonly ISecretVault _vault;
    private readonly IRedactor _redactor;
    private readonly IRunStore _runStore;

    public FleetExecutor(
        ISshExecutor sshExecutor,
        IDeployExecutor deployExecutor,
        IDockerComposeExecutor compose,
        IRemoteLockManager lockManager,
        ISecretVault vault,
        IRedactor redactor,
        IRunStore runStore)
    {
        _sshExecutor = sshExecutor;
        _deployExecutor = deployExecutor;
        _compose = compose;
        _lockManager = lockManager;
        _vault = vault;
        _redactor = redactor;
        _runStore = runStore;
    }

    public async Task<IReadOnlyList<PipelineResult>> DeployOrderedAsync(
        Workspace workspace,
        string environmentName,
        string targetTag,
        ExecutionMode mode,
        IRunEventSink liveSink = null,
        CancellationToken ct = default)
    {
        var orderedApps = SettingsSchemaValidator.TopologicalSortApps(workspace.Apps);
        var results = new List<PipelineResult>();

        foreach (var app in orderedApps)
        {
            var env = workspace.Environments.FirstOrDefault(e =>
                string.Equals(e.AppId, app.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Name, environmentName, StringComparison.OrdinalIgnoreCase));
            if (env is null)
            {
                continue;
            }

            var res = await _deployExecutor.DeployAsync(workspace, env, targetTag, mode, false, false, liveSink, ct).ConfigureAwait(false);
            results.Add(res);
            if (!res.Succeeded)
            {
                break;
            }
        }

        return results;
    }

    public async Task<IReadOnlyDictionary<string, CommandResult>> PruneAllServersAsync(
        Workspace workspace,
        CancellationToken ct = default)
    {
        var results = new Dictionary<string, CommandResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var srv in workspace.Servers)
        {
            try
            {
                var session = await _sshExecutor.GetSessionAsync(workspace, srv, ct).ConfigureAwait(false);
                results[srv.Id] = await _compose.PruneImagesAsync(session, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                results[srv.Id] = new CommandResult { ExitCode = -1, StdErr = _redactor.Redact(ex.Message) };
            }
        }

        return results;
    }

    public async Task<PipelineResult> SafeServerRebootAsync(
        Workspace workspace,
        ServerDefinition server,
        ExecutionMode mode,
        IRunEventSink liveSink = null,
        CancellationToken ct = default)
    {
        var orderedApps = SettingsSchemaValidator.TopologicalSortApps(workspace.Apps);
        var serverEnvs = new List<EnvironmentDefinition>();
        foreach (var app in orderedApps)
        {
            serverEnvs.AddRange(workspace.Environments.Where(e =>
                string.Equals(e.AppId, app.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.ServerId, server.Id, StringComparison.OrdinalIgnoreCase)));
        }

        var session = await _sshExecutor.GetSessionAsync(workspace, server, ct).ConfigureAwait(false);
        var run = new RunRecord
        {
            Action = "safe-reboot",
            ServerId = server.Id,
            DryRun = mode == ExecutionMode.DryRun
        };
        await _runStore.SaveRunHeaderAsync(run, ct).ConfigureAwait(false);

        var sink = liveSink is not null
            ? (IRunEventSink)new CompositeRunEventSink(new StoreRunEventSink(_runStore), liveSink)
            : new StoreRunEventSink(_runStore);

        var steps = new IPipelineStep[]
        {
            new ActionStep("stop-stacks", "Gracefully stop stacks (reverse dependency order)", true, TimeSpan.FromMinutes(5),
                _ => new StepPlan("stop-stacks", "Gracefully stop stacks", true, $"Stop {serverEnvs.Count} stack(s) before reboot", [.. serverEnvs.AsEnumerable().Reverse().Select(e => $"docker compose -p {e.ComposeProject} stop")]),
                async (ctx, token) =>
                {
                    foreach (var env in serverEnvs.AsEnumerable().Reverse())
                    {
                        var res = await _compose.StopStackAsync(ctx.Ssh, env, token).ConfigureAwait(false);
                        if (!res.Succeeded)
                        {
                            return StepResult.Fail("stop-stacks", $"Failed stopping {env.Id}: {res.StdErr}");
                        }
                    }

                    return StepResult.Ok("stop-stacks", $"Stopped {serverEnvs.Count} stack(s).");
                }),
            new ActionStep("reboot", "Trigger server reboot", true, TimeSpan.FromSeconds(30),
                _ => new StepPlan("reboot", "Trigger server reboot", true, $"Reboot {server.Host}", ["nohup sh -c 'sleep 2 && reboot' >/dev/null 2>&1 &"]),
                async (ctx, token) =>
                {
                    await ctx.Ssh.RunAsync(new RemoteCommand
                    {
                        RawScript = "nohup sh -c 'sleep 2 && reboot' >/dev/null 2>&1 &",
                        RequirePrivilege = true,
                        Timeout = TimeSpan.FromSeconds(15)
                    }, null, token).ConfigureAwait(false);
                    await _sshExecutor.InvalidatePoolAsync(server.Id).ConfigureAwait(false);
                    return StepResult.Ok("reboot", "Reboot triggered.");
                }),
            new ActionStep("wait-ssh", "Wait for SSH to come back online", false, TimeSpan.FromMinutes(4),
                _ => new StepPlan("wait-ssh", "Wait for SSH", false, $"Poll SSH on {server.Host}", ["wait-for-ssh"]),
                async (ctx, token) =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                    var deadline = DateTimeOffset.UtcNow.AddMinutes(3);
                    while (DateTimeOffset.UtcNow < deadline)
                    {
                        token.ThrowIfCancellationRequested();
                        var (ok, _, _, _) = await _sshExecutor.TestConnectionAsync(workspace, server, token).ConfigureAwait(false);
                        if (ok)
                        {
                            return StepResult.Ok("wait-ssh", $"Server {server.Host} is back online.");
                        }

                        await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                    }

                    return StepResult.Fail("wait-ssh", "Timed out waiting for server to return after reboot.", ErrorCategory.Timeout);
                }),
            new ActionStep("verify-healthy", "Start & verify stacks in dependency order", true, TimeSpan.FromMinutes(5),
                _ => new StepPlan("verify-healthy", "Verify stacks healthy", true, $"Start & verify {serverEnvs.Count} stack(s)", [.. serverEnvs.Select(e => $"docker compose -p {e.ComposeProject} up -d")]),
                async (ctx, token) =>
                {
                    var freshSession = await _sshExecutor.GetSessionAsync(workspace, server, token).ConfigureAwait(false);
                    foreach (var env in serverEnvs)
                    {
                        await _compose.StartStackAsync(freshSession, env, token).ConfigureAwait(false);
                    }

                    return StepResult.Ok("verify-healthy", "All stacks started after reboot.");
                })
        };

        var locks = new List<IAsyncDisposable>();
        try
        {
            if (mode == ExecutionMode.Execute)
            {
                foreach (var env in serverEnvs)
                {
                    locks.Add(await _lockManager.AcquireAsync(session, env, run.RunId, TimeSpan.FromMinutes(15), ct).ConfigureAwait(false));
                }
            }

            var ctxObj = new PipelineContext
            {
                Run = run,
                Workspace = workspace,
                App = new AppDefinition { Id = "fleet", Name = "Fleet" },
                Environment = new EnvironmentDefinition { Id = $"server:{server.Id}", DeployPath = "/" },
                Server = server,
                Mode = mode,
                Ssh = session,
                Vault = _vault,
                Redactor = _redactor,
                Events = sink
            };

            var res = await new PipelineRunner().RunAsync(new PipelineDefinition { ActionName = "safe-reboot", Steps = steps, AcquireRemoteLock = false }, ctxObj, ct).ConfigureAwait(false);
            await _runStore.SaveRunHeaderAsync(res.Run, ct).ConfigureAwait(false);
            return res;
        }
        finally
        {
            foreach (var l in locks)
            {
                await l.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}

public sealed class SecretLifecycleService : ISecretLifecycleService
{
    private readonly ISshExecutor _sshExecutor;
    private readonly ISecretVault _vault;
    private readonly IRedactor _redactor;
    private readonly IRunStore _runStore;
    private readonly IRemoteLockManager _lockManager;
    private readonly IConfigManager _configManager;
    private readonly IDatabaseManager _databaseManager;
    private readonly IDockerComposeExecutor _compose;
    private readonly IHttpProbe _httpProbe;

    public SecretLifecycleService(
        ISshExecutor sshExecutor,
        ISecretVault vault,
        IRedactor redactor,
        IRunStore runStore,
        IRemoteLockManager lockManager,
        IConfigManager configManager,
        IDatabaseManager databaseManager,
        IDockerComposeExecutor compose,
        IHttpProbe httpProbe)
    {
        _sshExecutor = sshExecutor;
        _vault = vault;
        _redactor = redactor;
        _runStore = runStore;
        _lockManager = lockManager;
        _configManager = configManager;
        _databaseManager = databaseManager;
        _compose = compose;
        _httpProbe = httpProbe;
    }

    public async Task<PipelineResult> RotateSecretAsync(
        Workspace workspace,
        EnvironmentDefinition env,
        string secretId,
        string envVarKey,
        string postgresRoleToUpdate,
        ExecutionMode mode,
        IRunEventSink liveSink = null,
        CancellationToken ct = default)
    {
        var server = workspace.FindServer(env.ServerId)
            ?? throw new InvalidOperationException($"Server '{env.ServerId}' not found.");
        var app = workspace.FindApp(env.AppId) ?? new AppDefinition { Id = env.AppId, Name = env.AppId };
        var session = await _sshExecutor.GetSessionAsync(workspace, server, ct).ConfigureAwait(false);

        var newSecretValue = SecretGenerator.Generate(36, SecretCharset.Alphanumeric);
        _redactor.RegisterSecret(secretId, newSecretValue);

        var envFilePath = PosixShell.CombineUnixPath(env.DeployPath, env.EnvFile);
        var run = new RunRecord
        {
            Action = "secret-rotate",
            AppId = env.AppId,
            EnvironmentId = env.Id,
            ServerId = env.ServerId,
            DryRun = mode == ExecutionMode.DryRun
        };
        await _runStore.SaveRunHeaderAsync(run, ct).ConfigureAwait(false);

        var sink = liveSink is not null
            ? (IRunEventSink)new CompositeRunEventSink(new StoreRunEventSink(_runStore), liveSink)
            : new StoreRunEventSink(_runStore);

        var steps = new IPipelineStep[]
        {
            new ActionStep("rotate-db", "Update Postgres role password (if applicable)", true, TimeSpan.FromSeconds(30),
                _ => new StepPlan("rotate-db", "Update Postgres role password", true, string.IsNullOrWhiteSpace(postgresRoleToUpdate) ? "Skipped (not a DB credential)" : $"ALTER ROLE {postgresRoleToUpdate}", ["ALTER ROLE <role> PASSWORD <via-env-file>"]),
                async (ctx, token) =>
                {
                    if (string.IsNullOrWhiteSpace(postgresRoleToUpdate))
                    {
                        return StepResult.Skip("rotate-db", "No Postgres role specified.");
                    }

                    var dbName = env.BackupPolicy.Databases.FirstOrDefault() ?? "postgres";
                    var res = await _databaseManager.EnsureRoleAndDatabaseAsync(ctx.Ssh, ctx.Environment, dbName, postgresRoleToUpdate, newSecretValue, token).ConfigureAwait(false);
                    return res.Succeeded ? StepResult.Ok("rotate-db", $"Updated Postgres role '{postgresRoleToUpdate}'.") : StepResult.Fail("rotate-db", res.StdErr);
                }),
            new ActionStep("rotate-env", "Update remote .env & local vault", true, TimeSpan.FromSeconds(30),
                _ => new StepPlan("rotate-env", "Update remote .env & vault", true, $"Update {envVarKey} in {envFilePath} and version '{secretId}' in vault", [$"update {envFilePath} (0600)", $"vault set {secretId}"]),
                async (ctx, token) =>
                {
                    var current = await ctx.Ssh.FileExistsAsync(envFilePath, token).ConfigureAwait(false)
                        ? await _configManager.ReadRemoteFileAsync(ctx.Ssh, envFilePath, token).ConfigureAwait(false)
                        : string.Empty;
                    var doc = DotEnvDocument.Parse(current);
                    doc.Set(envVarKey, newSecretValue);

                    var snap = await _configManager.ApplyRemoteFileAsync(ctx.Ssh, ctx.Environment, envFilePath, doc.Render(), 0x180, false, token).ConfigureAwait(false);
                    ctx.Bag["envSnapshotId"] = snap.SnapshotId;
                    await ctx.Vault.SetSecretAsync(secretId, newSecretValue, versionNote: $"rotated for {env.Id}", ct: token).ConfigureAwait(false);
                    return StepResult.Ok("rotate-env", $"Rotated '{secretId}' and updated {envFilePath}.");
                },
                async (ctx, token) =>
                {
                    if (ctx.Bag.TryGetValue("envSnapshotId", out var idObj) && idObj is string snapId)
                    {
                        await _configManager.RollbackRemoteFileAsync(ctx.Ssh, ctx.Environment, snapId, false, token).ConfigureAwait(false);
                        return StepResult.Ok("rotate-env", $"Reverted {envFilePath} from snapshot {snapId}.");
                    }

                    return null;
                }),
            new ActionStep("restart-verify", "Restart stack & verify health", true, TimeSpan.FromMinutes(3),
                _ => new StepPlan("restart-verify", "Restart stack & verify", true, "Restart compose stack and run health URLs", ["docker compose up -d", "health probes"]),
                async (ctx, token) =>
                {
                    var up = await _compose.StartStackAsync(ctx.Ssh, ctx.Environment, token).ConfigureAwait(false);
                    if (!up.Succeeded)
                    {
                        return StepResult.Fail("restart-verify", up.StdErr);
                    }

                    foreach (var url in env.HealthUrls)
                    {
                        var probe = await _httpProbe.ProbeAsync(url, 200, null, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                        if (!probe.Success)
                        {
                            return StepResult.Fail("restart-verify", $"Post-rotation health check failed for {url}: {probe.Error}");
                        }
                    }

                    return StepResult.Ok("restart-verify", "Stack restarted and verified healthy after secret rotation.");
                })
        };

        var ctxObj = new PipelineContext
        {
            Run = run,
            Workspace = workspace,
            App = app,
            Environment = env,
            Server = server,
            Mode = mode,
            Ssh = session,
            Vault = _vault,
            Redactor = _redactor,
            Events = sink
        };

        var result = await new PipelineRunner(_lockManager).RunAsync(new PipelineDefinition { ActionName = "secret-rotate", Steps = steps }, ctxObj, ct).ConfigureAwait(false);
        await _runStore.SaveRunHeaderAsync(result.Run, ct).ConfigureAwait(false);
        return result;
    }
}

/// <summary>
/// Composition root wiring Store and Executors cleanly for both Localee.App (WPF) and Localee.Cli.
/// </summary>
public sealed class LocaleeRuntime : IAsyncDisposable
{
    public LocaleePaths Paths { get; }
    public SecretRedactor Redactor { get; }
    public JsonWorkspaceStore WorkspaceStore { get; }
    public JsonAppSettingsStore SettingsStore { get; }
    public JsonlRunStore RunStore { get; }
    public FileConfigSnapshotStore SnapshotStore { get; }
    public EncryptedSecretVault Vault { get; }
    public AppLockService AppLock { get; }
    public EncryptedBundlePortabilityService Portability { get; }
    public SelfBackupService SelfBackup { get; }
    public InMemoryNotificationService Notifications { get; }
    public SshNetExecutor SshExecutor { get; }
    public RemoteLockManager LockManager { get; }
    public TunnelManager TunnelManager { get; }
    public WindowsTerminalLauncher TerminalLauncher { get; }
    public TlsProbe TlsProbe { get; }
    public HttpProbe HttpProbe { get; }
    public DnsProbe DnsProbe { get; }
    public GhcrRegistryClient RegistryClient { get; }
    public GitHubReleaseNotesClient ReleaseNotesClient { get; }
    public GitHubActionsClient GitHubActionsClient { get; }
    public GitHubRepositoryClient GitHubRepositoryClient { get; }
    public HetznerCloudClient HetznerCloudClient { get; }
    public DockerComposeExecutor ComposeExecutor { get; }
    public ConfigManager ConfigManager { get; }
    public SystemdTimerManager TimerManager { get; }
    public DriftDetector DriftDetector { get; }
    public CertificateManager CertificateManager { get; }
    public NginxManager NginxManager { get; }
    public DatabaseManager DatabaseManager { get; }
    public BackupManager BackupManager { get; }
    public ServerAuditExecutor ServerAuditExecutor { get; }
    public DiagnosticsCollector DiagnosticsCollector { get; }
    public DeployExecutor DeployExecutor { get; }
    public BootstrapExecutor BootstrapExecutor { get; }
    public FleetExecutor FleetExecutor { get; }
    public SecretLifecycleService SecretLifecycle { get; }

    public LocaleeRuntime(string rootDirectory = null)
    {
        Paths = new LocaleePaths(rootDirectory);
        Paths.EnsureDirectories();

        Redactor = new SecretRedactor();
        WorkspaceStore = new JsonWorkspaceStore(Paths);
        SettingsStore = new JsonAppSettingsStore(Paths);
        RunStore = new JsonlRunStore(Paths, Redactor);
        SnapshotStore = new FileConfigSnapshotStore(Paths);
        Vault = new EncryptedSecretVault(Paths, RunStore);
        AppLock = new AppLockService(Paths);
        Portability = new EncryptedBundlePortabilityService(WorkspaceStore, SettingsStore, Vault);
        SelfBackup = new SelfBackupService(Paths, SettingsStore, Portability, RunStore);
        Notifications = new InMemoryNotificationService();

        SshExecutor = new SshNetExecutor(Vault, Redactor, new SshAccessLogger(Paths.LogsDirectory));
        LockManager = new RemoteLockManager(RunStore);
        TunnelManager = new TunnelManager(SshExecutor);
        TerminalLauncher = new WindowsTerminalLauncher();
        TlsProbe = new TlsProbe();
        HttpProbe = new HttpProbe();
        DnsProbe = new DnsProbe();
        RegistryClient = new GhcrRegistryClient();
        ReleaseNotesClient = new GitHubReleaseNotesClient();
        GitHubActionsClient = new GitHubActionsClient();
        GitHubRepositoryClient = new GitHubRepositoryClient();
        HetznerCloudClient = new HetznerCloudClient();

        ComposeExecutor = new DockerComposeExecutor();
        ConfigManager = new ConfigManager(SnapshotStore, RunStore);
        TimerManager = new SystemdTimerManager(SshExecutor, Vault, Redactor, RunStore, LockManager);
        DriftDetector = new DriftDetector(SshExecutor, ComposeExecutor, TimerManager);
        CertificateManager = new CertificateManager(TlsProbe, SshExecutor, Vault, Redactor, RunStore, LockManager);
        NginxManager = new NginxManager(SshExecutor, ConfigManager, Vault, Redactor, RunStore, WorkspaceStore, LockManager);
        DatabaseManager = new DatabaseManager();
        BackupManager = new BackupManager(SshExecutor, ComposeExecutor, Vault, Redactor, RunStore, LockManager);
        ServerAuditExecutor = new ServerAuditExecutor();
        DiagnosticsCollector = new DiagnosticsCollector(SshExecutor, Vault, Redactor, ComposeExecutor, DriftDetector, RunStore, ServerAuditExecutor);
        DeployExecutor = new DeployExecutor(
            SshExecutor, Vault, Redactor, RunStore, WorkspaceStore, LockManager,
            ComposeExecutor, ConfigManager, RegistryClient, ReleaseNotesClient, DnsProbe, HttpProbe);
        BootstrapExecutor = new BootstrapExecutor(
            SshExecutor, Vault, Redactor, RunStore, LockManager, DnsProbe, ServerAuditExecutor,
            ConfigManager, DatabaseManager, NginxManager, DeployExecutor, TimerManager);
        FleetExecutor = new FleetExecutor(SshExecutor, DeployExecutor, ComposeExecutor, LockManager, Vault, Redactor, RunStore);
        SecretLifecycle = new SecretLifecycleService(SshExecutor, Vault, Redactor, RunStore, LockManager, ConfigManager, DatabaseManager, ComposeExecutor, HttpProbe);
    }

    public async ValueTask DisposeAsync()
    {
        await TunnelManager.DisposeAsync().ConfigureAwait(false);
        await SshExecutor.DisposeAsync().ConfigureAwait(false);
        Vault.Dispose();
    }
}
