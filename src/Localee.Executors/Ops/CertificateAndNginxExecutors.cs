using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;
using Localee.Core.Shell;
using Localee.Core.Templates;
using Localee.Store;
using static Localee.Executors.Deploy.DeployExecutor;

namespace Localee.Executors.Ops;

public sealed class CertificateManager : ICertificateManager
{
    private readonly ITlsProbe _tlsProbe;
    private readonly ISshExecutor _sshExecutor;
    private readonly ISecretVault _vault;
    private readonly IRedactor _redactor;
    private readonly IRunStore _runStore;
    private readonly IRemoteLockManager _lockManager;

    public CertificateManager(
        ITlsProbe tlsProbe,
        ISshExecutor sshExecutor,
        ISecretVault vault,
        IRedactor redactor,
        IRunStore runStore,
        IRemoteLockManager lockManager)
    {
        _tlsProbe = tlsProbe;
        _sshExecutor = sshExecutor;
        _vault = vault;
        _redactor = redactor;
        _runStore = runStore;
        _lockManager = lockManager;
    }

    public async Task<IReadOnlyList<CertStatus>> ScanAllAsync(
        Workspace workspace,
        int warnDays = 21,
        int criticalDays = 7,
        CancellationToken ct = default)
    {
        var results = new List<CertStatus>();
        foreach (var env in workspace.Environments)
        {
            foreach (var domain in env.Domains)
            {
                var status = await _tlsProbe.ProbeAsync(domain, 443, warnDays, criticalDays, ct).ConfigureAwait(false);
                status.EnvironmentId = env.Id;
                results.Add(status);
            }
        }

        // Enrich with remote certbot certificate names where reachable
        var serverIds = workspace.Environments.Select(e => e.ServerId).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var srvId in serverIds)
        {
            var srv = workspace.FindServer(srvId);
            if (srv is null)
            {
                continue;
            }

            try
            {
                var session = await _sshExecutor.GetSessionAsync(workspace, srv, ct).ConfigureAwait(false);
                var cbRes = await session.RunAsync(new RemoteCommand
                {
                    Executable = "certbot",
                    Arguments = ["certificates"],
                    RequirePrivilege = true,
                    Timeout = TimeSpan.FromSeconds(20)
                }, null, ct).ConfigureAwait(false);

                if (cbRes.Succeeded)
                {
                    AttachCertbotNames(cbRes.StdOut, results);
                }
            }
            catch
            {
                // TLS probe results still valid even if server SSH is unreachable
            }
        }

        return [.. results.OrderBy(r => r.DaysLeft)];
    }

    public async Task<PipelineResult> RenewAsync(
        Workspace workspace,
        EnvironmentDefinition env,
        ExecutionMode mode,
        IRunEventSink liveSink = null,
        CancellationToken ct = default)
    {
        var server = workspace.FindServer(env.ServerId)
            ?? throw new InvalidOperationException($"Server '{env.ServerId}' not found.");
        var app = workspace.FindApp(env.AppId) ?? new AppDefinition { Id = env.AppId, Name = env.AppId };
        var session = await _sshExecutor.GetSessionAsync(workspace, server, ct).ConfigureAwait(false);

        var run = new RunRecord
        {
            Action = "cert-renew",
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
            new ActionStep("certbot-dry-run", "Certbot renew --dry-run", false, TimeSpan.FromMinutes(3),
                _ => new StepPlan("certbot-dry-run", "Certbot renew --dry-run", false, "Validate renewal with Let's Encrypt staging", ["certbot renew --dry-run"]),
                async (ctx, token) =>
                {
                    var res = await ctx.Ssh.RunAsync(new RemoteCommand
                    {
                        Executable = "certbot",
                        Arguments = ["renew", "--dry-run"],
                        RequirePrivilege = true,
                        Timeout = TimeSpan.FromMinutes(3)
                    }, ctx.CreateStepProgress("certbot-dry-run"), token).ConfigureAwait(false);
                    return res.Succeeded ? StepResult.Ok("certbot-dry-run", "Dry-run succeeded.") : StepResult.Fail("certbot-dry-run", res.StdErr);
                }),
            new ActionStep("certbot-renew", "Certbot renew", true, TimeSpan.FromMinutes(3),
                _ => new StepPlan("certbot-renew", "Certbot renew", true, "Run certbot renew", ["certbot renew --non-interactive"]),
                async (ctx, token) =>
                {
                    var res = await ctx.Ssh.RunAsync(new RemoteCommand
                    {
                        Executable = "certbot",
                        Arguments = ["renew", "--non-interactive"],
                        RequirePrivilege = true,
                        Timeout = TimeSpan.FromMinutes(3)
                    }, ctx.CreateStepProgress("certbot-renew"), token).ConfigureAwait(false);
                    return res.Succeeded ? StepResult.Ok("certbot-renew", "Renewal finished.") : StepResult.Fail("certbot-renew", res.StdErr);
                }),
            new ActionStep("nginx-reload", "Test and reload Nginx", true, TimeSpan.FromSeconds(30),
                _ => new StepPlan("nginx-reload", "Test and reload Nginx", true, "Validate nginx config and reload", ["nginx -t && systemctl reload nginx"]),
                async (ctx, token) =>
                {
                    var res = await ctx.Ssh.RunAsync(new RemoteCommand
                    {
                        RawScript = "nginx -t && systemctl reload nginx",
                        RequirePrivilege = true,
                        Timeout = TimeSpan.FromSeconds(30)
                    }, ctx.CreateStepProgress("nginx-reload"), token).ConfigureAwait(false);
                    return res.Succeeded ? StepResult.Ok("nginx-reload", "Nginx reloaded.") : StepResult.Fail("nginx-reload", res.StdErr);
                }),
            new ActionStep("verify-tls", "Verify renewed TLS expiry", false, TimeSpan.FromSeconds(30),
                _ => new StepPlan("verify-tls", "Verify renewed TLS expiry", false, "Probe domains over TLS", [.. env.Domains.Select(d => $"tls-probe {d}:443")]),
                async (ctx, token) =>
                {
                    foreach (var d in env.Domains)
                    {
                        var st = await _tlsProbe.ProbeAsync(d, 443, ct: token).ConfigureAwait(false);
                        await ctx.EmitLineAsync("verify-tls", $"{d}: {st.DaysLeft} days left ({st.State})", st.State == CertThresholdState.Error, token).ConfigureAwait(false);
                    }

                    return StepResult.Ok("verify-tls", "TLS verification completed.");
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

        var res = await new PipelineRunner(_lockManager).RunAsync(new PipelineDefinition { ActionName = "cert-renew", Steps = steps }, ctxObj, ct).ConfigureAwait(false);
        await _runStore.SaveRunHeaderAsync(res.Run, ct).ConfigureAwait(false);
        await _runStore.AppendAuditAsync(new AuditEntry
        {
            Action = "CertRenew",
            EnvironmentId = env.Id,
            ServerId = env.ServerId,
            RunId = res.Run.RunId,
            Success = res.Succeeded,
            Details = res.Run.Summary ?? string.Empty
        }, ct).ConfigureAwait(false);
        return res;
    }

    public static void AttachCertbotNames(string certbotOutput, List<CertStatus> statuses)
    {
        if (string.IsNullOrWhiteSpace(certbotOutput))
        {
            return;
        }

        string currentName = null;
        foreach (var raw in certbotOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.StartsWith("Certificate Name:", StringComparison.OrdinalIgnoreCase))
            {
                currentName = line["Certificate Name:".Length..].Trim();
            }
            else if (currentName is not null && line.StartsWith("Domains:", StringComparison.OrdinalIgnoreCase))
            {
                var domains = line["Domains:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                foreach (var st in statuses)
                {
                    if (domains.Contains(st.Domain, StringComparer.OrdinalIgnoreCase))
                    {
                        st.CertbotCertificateName = currentName;
                    }
                }
            }
        }
    }
}

public sealed class NginxManager : INginxManager
{
    private readonly ISshExecutor _sshExecutor;
    private readonly IConfigManager _configManager;
    private readonly ISecretVault _vault;
    private readonly IRedactor _redactor;
    private readonly IRunStore _runStore;
    private readonly IWorkspaceStore _workspaceStore;
    private readonly IRemoteLockManager _lockManager;

    public NginxManager(
        ISshExecutor sshExecutor,
        IConfigManager configManager,
        ISecretVault vault,
        IRedactor redactor,
        IRunStore runStore,
        IWorkspaceStore workspaceStore,
        IRemoteLockManager lockManager)
    {
        _sshExecutor = sshExecutor;
        _configManager = configManager;
        _vault = vault;
        _redactor = redactor;
        _runStore = runStore;
        _workspaceStore = workspaceStore;
        _lockManager = lockManager;
    }

    public Task<ConfigDiffResult> PreviewSiteAsync(
        ISshSession session,
        EnvironmentDefinition env,
        string renderedConfig,
        CancellationToken ct = default)
    {
        var path = ResolveNginxSitePath(env);
        return _configManager.PreviewUpdateAsync(session, path, renderedConfig, ct);
    }

    public Task<CommandResult> TestConfigAsync(ISshSession session, CancellationToken ct = default)
    {
        return session.RunAsync(new RemoteCommand
        {
            Executable = "nginx",
            Arguments = ["-t"],
            RequirePrivilege = true,
            Timeout = TimeSpan.FromSeconds(20)
        }, null, ct);
    }

    public async Task<PipelineResult> ApplySiteAndReloadAsync(
        Workspace workspace,
        EnvironmentDefinition env,
        string renderedConfig,
        ExecutionMode mode,
        IRunEventSink liveSink = null,
        CancellationToken ct = default)
    {
        var server = workspace.FindServer(env.ServerId)
            ?? throw new InvalidOperationException($"Server '{env.ServerId}' not found.");
        var app = workspace.FindApp(env.AppId) ?? new AppDefinition { Id = env.AppId, Name = env.AppId };
        var session = await _sshExecutor.GetSessionAsync(workspace, server, ct).ConfigureAwait(false);
        var sitePath = ResolveNginxSitePath(env);

        var run = new RunRecord
        {
            Action = "nginx-apply",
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
            new ActionStep("write-site", "Write Nginx site config", true, TimeSpan.FromSeconds(30),
                _ => new StepPlan("write-site", "Write Nginx site config", true, $"Atomic write {sitePath} with snapshot backup", [$"write {sitePath}"]),
                async (ctx, token) =>
                {
                    var snap = await _configManager.ApplyRemoteFileAsync(ctx.Ssh, ctx.Environment, sitePath, renderedConfig, 0x1A4, false, token).ConfigureAwait(false);
                    ctx.Bag["nginxSnapshotId"] = snap.SnapshotId;
                    return StepResult.Ok("write-site", $"Wrote {sitePath} (snapshot {snap.SnapshotId}).");
                },
                async (ctx, token) =>
                {
                    if (ctx.Bag.TryGetValue("nginxSnapshotId", out var idObj) && idObj is string snapId)
                    {
                        await _configManager.RollbackRemoteFileAsync(ctx.Ssh, ctx.Environment, snapId, false, token).ConfigureAwait(false);
                        return StepResult.Ok("write-site", $"Restored previous Nginx config from snapshot {snapId}.");
                    }

                    return null;
                }),
            new ActionStep("nginx-test", "Validate nginx -t", false, TimeSpan.FromSeconds(20),
                _ => new StepPlan("nginx-test", "Validate nginx -t", false, "Test Nginx syntax before reload", ["nginx -t"]),
                async (ctx, token) =>
                {
                    var res = await TestConfigAsync(ctx.Ssh, token).ConfigureAwait(false);
                    return res.Succeeded ? StepResult.Ok("nginx-test", "nginx -t OK.") : StepResult.Fail("nginx-test", res.StdErr);
                }),
            new ActionStep("nginx-reload", "Reload Nginx", true, TimeSpan.FromSeconds(20),
                _ => new StepPlan("nginx-reload", "Reload Nginx", true, "Graceful reload", ["systemctl reload nginx"]),
                async (ctx, token) =>
                {
                    var res = await ctx.Ssh.RunAsync(new RemoteCommand
                    {
                        Executable = "systemctl",
                        Arguments = ["reload", "nginx"],
                        RequirePrivilege = true,
                        Timeout = TimeSpan.FromSeconds(20)
                    }, ctx.CreateStepProgress("nginx-reload"), token).ConfigureAwait(false);
                    return res.Succeeded ? StepResult.Ok("nginx-reload", "Nginx reloaded.") : StepResult.Fail("nginx-reload", res.StdErr);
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

        var result = await new PipelineRunner(_lockManager).RunAsync(new PipelineDefinition { ActionName = "nginx-apply", Steps = steps }, ctxObj, ct).ConfigureAwait(false);
        await _runStore.SaveRunHeaderAsync(result.Run, ct).ConfigureAwait(false);
        return result;
    }

    public async Task<PipelineResult> SetMaintenanceModeAsync(
        Workspace workspace,
        EnvironmentDefinition env,
        bool enable,
        IReadOnlyList<string> allowIps,
        ExecutionMode mode,
        IRunEventSink liveSink = null,
        CancellationToken ct = default)
    {
        var server = workspace.FindServer(env.ServerId)
            ?? throw new InvalidOperationException($"Server '{env.ServerId}' not found.");
        var app = workspace.FindApp(env.AppId) ?? new AppDefinition { Id = env.AppId, Name = env.AppId };
        var session = await _sshExecutor.GetSessionAsync(workspace, server, ct).ConfigureAwait(false);

        var token = PosixShell.SanitizeUnitToken(env.Id);
        var snippetPath = $"/etc/nginx/snippets/localee-maintenance-{token}.conf";
        var effectiveAllowIps = allowIps ?? env.Maintenance.AllowIps;
        var snippet = BuiltInTemplates.RenderMaintenanceSnippet(enable, effectiveAllowIps, env.Maintenance.RealIpHeader ?? "$remote_addr");

        var run = new RunRecord
        {
            Action = enable ? "maintenance-enable" : "maintenance-disable",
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
            new ActionStep("maint-snippet", enable ? "Enable 503 maintenance snippet" : "Disable 503 maintenance snippet", true, TimeSpan.FromSeconds(30),
                _ => new StepPlan("maint-snippet", "Update maintenance snippet", true, $"Write {snippetPath}", [$"write {snippetPath}", "nginx -t && systemctl reload nginx"]),
                async (ctx, ct2) =>
                {
                    var snap = await _configManager.ApplyRemoteFileAsync(ctx.Ssh, ctx.Environment, snippetPath, snippet, 0x1A4, false, ct2).ConfigureAwait(false);
                    var test = await TestConfigAsync(ctx.Ssh, ct2).ConfigureAwait(false);
                    if (!test.Succeeded)
                    {
                        await _configManager.RollbackRemoteFileAsync(ctx.Ssh, ctx.Environment, snap.SnapshotId, false, ct2).ConfigureAwait(false);
                        return StepResult.Fail("maint-snippet", $"nginx -t failed (reverted): {test.StdErr}");
                    }

                    var reload = await ctx.Ssh.RunAsync(new RemoteCommand
                    {
                        Executable = "systemctl",
                        Arguments = ["reload", "nginx"],
                        RequirePrivilege = true
                    }, null, ct2).ConfigureAwait(false);

                    if (!reload.Succeeded)
                    {
                        return StepResult.Fail("maint-snippet", $"nginx reload failed: {reload.StdErr}");
                    }

                    env.Maintenance.Enabled = enable;
                    env.Maintenance.AllowIps = [.. effectiveAllowIps];
                    env.Maintenance.EnabledAtUtc = enable ? DateTimeOffset.UtcNow : null;
                    env.Maintenance.PreviousNginxSnapshotId = snap.SnapshotId;
                    await _workspaceStore.SaveAsync(workspace, ctx.Redactor, ct2).ConfigureAwait(false);

                    return StepResult.Ok("maint-snippet", enable ? "Maintenance mode ENABLED (503)." : "Maintenance mode DISABLED.");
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

        var res = await new PipelineRunner(_lockManager).RunAsync(new PipelineDefinition { ActionName = run.Action, Steps = steps }, ctxObj, ct).ConfigureAwait(false);
        await _runStore.SaveRunHeaderAsync(res.Run, ct).ConfigureAwait(false);
        return res;
    }

    public static string ResolveNginxSitePath(EnvironmentDefinition env)
    {
        if (!string.IsNullOrWhiteSpace(env.NginxSitePath))
        {
            return env.NginxSitePath;
        }

        var token = PosixShell.SanitizeUnitToken(env.Id);
        return $"/etc/nginx/sites-available/{token}.conf";
    }
}
