using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Diff;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;
using Localee.Core.Shell;
using Localee.Core.Templates;
using Localee.Store;
using static Localee.Executors.Deploy.DeployExecutor;

namespace Localee.Executors.Ops;

public sealed class SystemdTimerManager : ITimerManager
{
    private readonly ISshExecutor _sshExecutor;
    private readonly ISecretVault _vault;
    private readonly IRedactor _redactor;
    private readonly IRunStore _runStore;
    private readonly IRemoteLockManager _lockManager;

    public SystemdTimerManager(
        ISshExecutor sshExecutor,
        ISecretVault vault,
        IRedactor redactor,
        IRunStore runStore,
        IRemoteLockManager lockManager)
    {
        _sshExecutor = sshExecutor;
        _vault = vault;
        _redactor = redactor;
        _runStore = runStore;
        _lockManager = lockManager;
    }

    public async Task<IReadOnlyList<TimerStatus>> AuditTimersAsync(
        ISshSession session,
        EnvironmentDefinition env,
        CancellationToken ct = default)
    {
        var results = new List<TimerStatus>();

        if (env.TimerPolicy.BackupTimerEnabled)
        {
            var (svc, timer, baseName) = BuiltInTemplates.RenderBackupSystemdUnits(env);
            results.Add(await AuditSingleTimerAsync(session, env, "backup", baseName, svc, timer, env.TimerPolicy.MaxExpectedBackupAgeHours, ct).ConfigureAwait(false));
        }

        if (env.TimerPolicy.CertTimerEnabled)
        {
            var (svc, timer, baseName) = BuiltInTemplates.RenderCertSystemdUnits(env);
            results.Add(await AuditSingleTimerAsync(session, env, "cert", baseName, svc, timer, 48, ct).ConfigureAwait(false));
        }

        return results;
    }

    public async Task<PipelineResult> InstallOrUpdateTimersAsync(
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
            Action = "timers-install",
            AppId = env.AppId,
            EnvironmentId = env.Id,
            ServerId = env.ServerId,
            DryRun = mode == ExecutionMode.DryRun
        };
        await _runStore.SaveRunHeaderAsync(run, ct).ConfigureAwait(false);

        var sink = liveSink is not null
            ? (IRunEventSink)new CompositeRunEventSink(new StoreRunEventSink(_runStore), liveSink)
            : new StoreRunEventSink(_runStore);

        var units = new List<(string Service, string Timer, string BaseName)>();
        if (env.TimerPolicy.BackupTimerEnabled)
        {
            units.Add(BuiltInTemplates.RenderBackupSystemdUnits(env));
        }

        if (env.TimerPolicy.CertTimerEnabled)
        {
            units.Add(BuiltInTemplates.RenderCertSystemdUnits(env));
        }

        var steps = new IPipelineStep[]
        {
            new ActionStep("install-timers", "Install & enable systemd timers", true, TimeSpan.FromSeconds(45),
                _ => new StepPlan("install-timers", "Install & enable systemd timers", true, $"Install {units.Count} systemd timer(s)", [.. units.Select(u => $"systemctl enable --now {u.BaseName}.timer")]),
                async (ctx, token) =>
                {
                    foreach (var (svc, timer, baseName) in units)
                    {
                        await ctx.Ssh.WriteFileAtomicAsync($"/etc/systemd/system/{baseName}.service", Encoding.UTF8.GetBytes(svc + "\n"), 0x1A4, false, token).ConfigureAwait(false);
                        await ctx.Ssh.WriteFileAtomicAsync($"/etc/systemd/system/{baseName}.timer", Encoding.UTF8.GetBytes(timer + "\n"), 0x1A4, false, token).ConfigureAwait(false);
                    }

                    var reload = await ctx.Ssh.RunAsync(new RemoteCommand
                    {
                        Executable = "systemctl",
                        Arguments = ["daemon-reload"],
                        RequirePrivilege = true
                    }, null, token).ConfigureAwait(false);
                    if (!reload.Succeeded)
                    {
                        return StepResult.Fail("install-timers", reload.StdErr);
                    }

                    foreach (var (_, _, baseName) in units)
                    {
                        var en = await ctx.Ssh.RunAsync(new RemoteCommand
                        {
                            Executable = "systemctl",
                            Arguments = ["enable", "--now", $"{baseName}.timer"],
                            RequirePrivilege = true
                        }, ctx.CreateStepProgress("install-timers"), token).ConfigureAwait(false);
                        if (!en.Succeeded)
                        {
                            return StepResult.Fail("install-timers", en.StdErr);
                        }
                    }

                    return StepResult.Ok("install-timers", $"Installed and enabled {units.Count} timer(s).");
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

        var res = await new PipelineRunner(_lockManager).RunAsync(new PipelineDefinition { ActionName = "timers-install", Steps = steps }, ctxObj, ct).ConfigureAwait(false);
        await _runStore.SaveRunHeaderAsync(res.Run, ct).ConfigureAwait(false);
        return res;
    }

    private static async Task<TimerStatus> AuditSingleTimerAsync(
        ISshSession session,
        EnvironmentDefinition env,
        string name,
        string unitBase,
        string expectedService,
        string expectedTimer,
        int maxAgeHours,
        CancellationToken ct)
    {
        var timerUnit = $"{unitBase}.timer";
        var svcPath = $"/etc/systemd/system/{unitBase}.service";
        var timerPath = $"/etc/systemd/system/{unitBase}.timer";

        var status = new TimerStatus
        {
            Name = name,
            UnitName = timerUnit
        };

        var svcExists = await session.FileExistsAsync(svcPath, ct).ConfigureAwait(false);
        var timerExists = await session.FileExistsAsync(timerPath, ct).ConfigureAwait(false);
        status.Installed = svcExists && timerExists;

        if (status.Installed)
        {
            var actualSvc = Encoding.UTF8.GetString(await session.ReadFileAsync(svcPath, ct).ConfigureAwait(false));
            var actualTimer = Encoding.UTF8.GetString(await session.ReadFileAsync(timerPath, ct).ConfigureAwait(false));
            status.HasUnitDrift =
                !string.Equals(DotEnvDocument.ComputeSha256(actualSvc.Trim()), DotEnvDocument.ComputeSha256(expectedService.Trim()), StringComparison.Ordinal) ||
                !string.Equals(DotEnvDocument.ComputeSha256(actualTimer.Trim()), DotEnvDocument.ComputeSha256(expectedTimer.Trim()), StringComparison.Ordinal);

            var activeRes = await session.RunAsync(new RemoteCommand
            {
                Executable = "systemctl",
                Arguments = ["is-active", timerUnit],
                Timeout = TimeSpan.FromSeconds(10)
            }, null, ct).ConfigureAwait(false);
            status.Active = activeRes.Succeeded && string.Equals(activeRes.StdOut.Trim(), "active", StringComparison.OrdinalIgnoreCase);
        }

        // Check Localee timer status stamp file
        var stampPath = PosixShell.CombineUnixPath(PosixShell.GetTimersDir(env.DeployPath), $"{name}.json");
        if (await session.FileExistsAsync(stampPath, ct).ConfigureAwait(false))
        {
            try
            {
                var json = Encoding.UTF8.GetString(await session.ReadFileAsync(stampPath, ct).ConfigureAwait(false));
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("status", out var stEl))
                {
                    status.LastStatus = stEl.GetString();
                }

                if (doc.RootElement.TryGetProperty("lastRunUtc", out var tsEl) && DateTimeOffset.TryParse(tsEl.GetString(), out var lastRun))
                {
                    status.LastRunUtc = lastRun;
                    status.IsStale = (DateTimeOffset.UtcNow - lastRun).TotalHours > maxAgeHours;
                }
            }
            catch
            {
                status.LastStatus = "unparseable";
            }
        }
        else if (status.Installed)
        {
            status.LastStatus = "never-run";
            status.IsStale = true;
        }

        status.Details = !status.Installed
            ? "Timer unit not installed"
            : status.HasUnitDrift
                ? "Unit definition drifted from Localee template"
                : !status.Active
                    ? "Timer inactive"
                    : status.IsStale ? $"Last run stale ({status.LastRunUtc?.ToString("u") ?? "never"})" : "Healthy";

        return status;
    }
}

public sealed class ServerAuditExecutor : IServerAuditExecutor
{
    public async Task<ServerMetrics> CollectMetricsAsync(ISshSession session, ServerDefinition server, CancellationToken ct = default)
    {
        var metrics = new ServerMetrics { ServerId = server.Id };
        try
        {
            var script = """
                LOAD=$(awk '{print $1}' /proc/loadavg 2>/dev/null || echo 0)
                MEM=$(free -m 2>/dev/null | awk '/^Mem:/ {print $2"|"$3}')
                DISK=$(df -BG / 2>/dev/null | awk 'NR==2 {gsub("G",""); print $2"|"$3}')
                UP=$(uptime -p 2>/dev/null || uptime)
                echo "LOAD=$LOAD"
                echo "MEM=$MEM"
                echo "DISK=$DISK"
                echo "UP=$UP"
                """;
            var res = await session.RunAsync(new RemoteCommand { RawScript = script, Timeout = TimeSpan.FromSeconds(15) }, null, ct).ConfigureAwait(false);
            if (!res.Succeeded)
            {
                metrics.Reachable = false;
                metrics.Error = res.StdErr.Trim();
                return metrics;
            }

            metrics.Reachable = true;
            foreach (var line in res.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("LOAD=", StringComparison.Ordinal) &&
                    double.TryParse(line[5..], NumberStyles.Float, CultureInfo.InvariantCulture, out var load))
                {
                    metrics.CpuLoad1m = load;
                    metrics.CpuPercent = Math.Min(100, Math.Round(load * 25.0, 1));
                }
                else if (line.StartsWith("MEM=", StringComparison.Ordinal))
                {
                    var p = line[4..].Split('|');
                    if (p.Length == 2)
                    {
                        _ = long.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mt);
                        _ = long.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mu);
                        metrics.MemoryTotalMb = mt;
                        metrics.MemoryUsedMb = mu;
                    }
                }
                else if (line.StartsWith("DISK=", StringComparison.Ordinal))
                {
                    var p = line[5..].Split('|');
                    if (p.Length == 2)
                    {
                        _ = long.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dt);
                        _ = long.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var du);
                        metrics.DiskTotalGb = dt;
                        metrics.DiskUsedGb = du;
                    }
                }
                else if (line.StartsWith("UP=", StringComparison.Ordinal))
                {
                    metrics.Uptime = line[3..].Trim();
                }
            }
        }
        catch (Exception ex)
        {
            metrics.Reachable = false;
            metrics.Error = ex.Message;
        }

        return metrics;
    }

    public async Task<ServerBaselineReport> RunBaselineAuditAsync(ISshSession session, ServerDefinition server, CancellationToken ct = default)
    {
        var report = new ServerBaselineReport { ServerId = server.Id };
        var script = """
            echo "DOCKER=$(docker --version 2>/dev/null || echo MISSING)"
            echo "COMPOSE=$(docker compose version 2>/dev/null || echo MISSING)"
            echo "NGINX=$(nginx -v 2>&1 || echo MISSING)"
            echo "CERTBOT=$(certbot --version 2>/dev/null || echo MISSING)"
            echo "REBOOT=$([ -f /var/run/reboot-required ] && echo YES || echo NO)"
            echo "UFW=$(ufw status 2>/dev/null | head -n 1 || echo UNKNOWN)"
            echo "SWAP=$(swapon --show --noheadings 2>/dev/null | wc -l)"
            echo "NTP=$(timedatectl show -p NTPSynchronized --value 2>/dev/null || echo unknown)"
            echo "TZ=$(timedatectl show -p Timezone --value 2>/dev/null || cat /etc/timezone 2>/dev/null || echo unknown)"
            echo "SSHD_PASS=$(grep -E '^\s*PasswordAuthentication\s+' /etc/ssh/sshd_config /etc/ssh/sshd_config.d/*.conf 2>/dev/null | tail -n 1 || echo default)"
            echo "DOCKER_LOG=$(grep -o 'max-size' /etc/docker/daemon.json 2>/dev/null || echo MISSING)"
            echo "SEC_UPDATES=$(apt-get -s upgrade 2>/dev/null | grep -ci security || echo 0)"
            """;

        var res = await session.RunAsync(new RemoteCommand
        {
            RawScript = script,
            RequirePrivilege = true,
            Timeout = TimeSpan.FromSeconds(30)
        }, null, ct).ConfigureAwait(false);

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in res.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = line.IndexOf('=');
            if (idx > 0)
            {
                map[line[..idx]] = line[(idx + 1)..].Trim();
            }
        }

        string Get(string k) => map.TryGetValue(k, out var v) ? v : "UNKNOWN";

        void Add(string cat, string name, bool ok, string details, bool hardFail = false)
        {
            report.Checks.Add(new BaselineCheckItem
            {
                Category = cat,
                Name = name,
                Status = ok ? PreflightStatus.Pass : (hardFail ? PreflightStatus.Fail : PreflightStatus.Warning),
                Details = details
            });
        }

        Add("Runtime", "Docker Engine", !Get("DOCKER").Contains("MISSING", StringComparison.OrdinalIgnoreCase), Get("DOCKER"), hardFail: true);
        Add("Runtime", "Docker Compose", !Get("COMPOSE").Contains("MISSING", StringComparison.OrdinalIgnoreCase), Get("COMPOSE"), hardFail: true);
        Add("Proxy", "Nginx", !Get("NGINX").Contains("MISSING", StringComparison.OrdinalIgnoreCase), Get("NGINX"));
        Add("TLS", "Certbot", !Get("CERTBOT").Contains("MISSING", StringComparison.OrdinalIgnoreCase), Get("CERTBOT"));

        report.RebootRequired = string.Equals(Get("REBOOT"), "YES", StringComparison.OrdinalIgnoreCase);
        Add("OS", "Reboot required", !report.RebootRequired, report.RebootRequired ? "/var/run/reboot-required is present" : "No reboot pending");

        _ = int.TryParse(Get("SEC_UPDATES"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var secCount);
        report.PendingSecurityUpdates = secCount;
        Add("OS", "Security updates", secCount == 0, $"{secCount} pending security update(s)");

        Add("Firewall", "UFW status", Get("UFW").Contains("active", StringComparison.OrdinalIgnoreCase), Get("UFW"));
        Add("SSH", "PasswordAuthentication", Get("SSHD_PASS").Contains("no", StringComparison.OrdinalIgnoreCase), Get("SSHD_PASS"));
        Add("OS", "NTP & Timezone", string.Equals(Get("NTP"), "yes", StringComparison.OrdinalIgnoreCase), $"NTP={Get("NTP")}, TZ={Get("TZ")}");
        Add("Memory", "Swap configured", Get("SWAP") != "0", $"Swap devices: {Get("SWAP")}");
        Add("Docker", "Daemon log max-size limit", !string.Equals(Get("DOCKER_LOG"), "MISSING", StringComparison.OrdinalIgnoreCase),
            string.Equals(Get("DOCKER_LOG"), "MISSING", StringComparison.OrdinalIgnoreCase)
                ? "Configure log-opts max-size in /etc/docker/daemon.json to prevent disk fill"
                : "max-size configured");

        return report;
    }
}

public sealed class DiagnosticsCollector : IDiagnosticsCollector
{
    private readonly ISshExecutor _sshExecutor;
    private readonly ISecretVault _vault;
    private readonly IRedactor _redactor;
    private readonly IDockerComposeExecutor _compose;
    private readonly IDriftDetector _driftDetector;
    private readonly IRunStore _runStore;
    private readonly IServerAuditExecutor _auditExecutor;

    public DiagnosticsCollector(
        ISshExecutor sshExecutor,
        ISecretVault vault,
        IRedactor redactor,
        IDockerComposeExecutor compose,
        IDriftDetector driftDetector,
        IRunStore runStore,
        IServerAuditExecutor auditExecutor)
    {
        _sshExecutor = sshExecutor;
        _vault = vault;
        _redactor = redactor;
        _compose = compose;
        _driftDetector = driftDetector;
        _runStore = runStore;
        _auditExecutor = auditExecutor;
    }

    public async Task<DiagnosticsBundleResult> ExportBundleAsync(
        Workspace workspace,
        EnvironmentDefinition env,
        string outputZipPath,
        CancellationToken ct = default)
    {
        var server = workspace.FindServer(env.ServerId)
            ?? throw new InvalidOperationException($"Server '{env.ServerId}' not found.");

        await _vault.PopulateRedactorAsync(_redactor, ct).ConfigureAwait(false);
        var session = await _sshExecutor.GetSessionAsync(workspace, server, ct).ConfigureAwait(false);

        var artifacts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var containers = await _compose.GetStatusAsync(session, env, ct).ConfigureAwait(false);
        artifacts["containers.json"] = JsonSerializer.Serialize(containers, StoreJson.Indented);

        var stats = await _compose.GetStatsAsync(session, env, ct).ConfigureAwait(false);
        artifacts["container-stats.json"] = JsonSerializer.Serialize(stats, StoreJson.Indented);

        var metrics = await _auditExecutor.CollectMetricsAsync(session, server, ct).ConfigureAwait(false);
        artifacts["host-metrics.json"] = JsonSerializer.Serialize(metrics, StoreJson.Indented);

        var drift = await _driftDetector.CheckDriftAsync(workspace, env, ct).ConfigureAwait(false);
        artifacts["drift-report.json"] = JsonSerializer.Serialize(drift, StoreJson.Indented);

        var appLogSb = new StringBuilder();
        await _compose.StreamLogsAsync(session, env, null, 200, false, new Progress<OutputLine>(l => appLogSb.Append(l.Text)), ct).ConfigureAwait(false);
        artifacts["app-logs-tail.txt"] = appLogSb.ToString();

        var nginxErrSb = new StringBuilder();
        await _compose.StreamNginxLogsAsync(session, env, errorLog: true, 200, false, new Progress<OutputLine>(l => nginxErrSb.Append(l.Text)), ct).ConfigureAwait(false);
        artifacts["nginx-error-tail.txt"] = nginxErrSb.ToString();

        var recentRuns = await _runStore.ListRunsAsync(10, env.Id, ct).ConfigureAwait(false);
        artifacts["recent-runs.json"] = JsonSerializer.Serialize(recentRuns, StoreJson.Indented);
        if (recentRuns.Count > 0)
        {
            var lastEvents = await _runStore.ReadRunEventsAsync(recentRuns[0].RunId, ct).ConfigureAwait(false);
            artifacts["last-run-events.json"] = JsonSerializer.Serialize(lastEvents, StoreJson.Indented);
        }

        var dir = Path.GetDirectoryName(outputZipPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var totalRedactions = 0;
        if (File.Exists(outputZipPath))
        {
            File.Delete(outputZipPath);
        }

        using (var fs = new FileStream(outputZipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var (entryName, rawContent) in artifacts)
            {
                var safeContent = _redactor.Redact(rawContent, out var count);
                totalRedactions += count;
                var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                await writer.WriteAsync(safeContent).ConfigureAwait(false);
            }
        }

        var fi = new FileInfo(outputZipPath);
        await _runStore.AppendAuditAsync(new AuditEntry
        {
            Action = "DiagnosticsExported",
            AppId = env.AppId,
            EnvironmentId = env.Id,
            ServerId = env.ServerId,
            Success = true,
            Details = $"Exported redacted diagnostics bundle ({artifacts.Count} files, {totalRedactions} redactions) to {outputZipPath}"
        }, ct).ConfigureAwait(false);

        return new DiagnosticsBundleResult
        {
            OutputZipPath = outputZipPath,
            FileCount = artifacts.Count,
            SizeBytes = fi.Length,
            RedactedMatchCount = totalRedactions
        };
    }
}
