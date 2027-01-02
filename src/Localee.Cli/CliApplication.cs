using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Diff;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;
using Localee.Executors.Ops;

namespace Localee.Cli;

public static class CliApplication
{
    public static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        string homeOverride = null,
        CancellationToken ct = default)
    {
        if (args is null || args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp(stdout);
            return 0;
        }

        var homeDir = homeOverride ?? GetOption(args, "--home");
        var masterPassword = GetOption(args, "--master-password") ?? Environment.GetEnvironmentVariable("LOCALEE_MASTER_PASSWORD");
        var command = args[0].Trim().ToLowerInvariant();
        var positional = GetPositionals(args);
        var dryRun = HasFlag(args, "--dry-run");
        var mode = dryRun ? ExecutionMode.DryRun : ExecutionMode.Execute;

        await using var runtime = new LocaleeRuntime(homeDir);
        var consoleSink = new WriterRunEventSink(stdout, stderr);

        try
        {
            if (command is not "help" and not "vault" || (command == "vault" && positional.Count > 1 && positional[1] != "generate"))
            {
                var unlocked = await runtime.Vault.UnlockAsync(masterPassword, ct).ConfigureAwait(false);
                if (!unlocked)
                {
                    await stderr.WriteLineAsync("Vault is locked. Provide --master-password or set LOCALEE_MASTER_PASSWORD.").ConfigureAwait(false);
                    return 2;
                }

                await runtime.Vault.PopulateRedactorAsync(runtime.Redactor, ct).ConfigureAwait(false);
            }

            switch (command)
            {
                case "status":
                    return await HandleStatusAsync(runtime, positional, stdout, ct).ConfigureAwait(false);

                case "deploy":
                    return await HandleDeployAsync(runtime, args, positional, mode, consoleSink, stdout, stderr, ct).ConfigureAwait(false);

                case "rollback":
                    return await HandleRollbackAsync(runtime, args, positional, mode, consoleSink, stdout, stderr, ct).ConfigureAwait(false);

                case "restart":
                    return await HandleRestartAsync(runtime, args, positional, stdout, stderr, ct).ConfigureAwait(false);

                case "logs":
                    return await HandleLogsAsync(runtime, args, positional, stdout, stderr, ct).ConfigureAwait(false);

                case "backup":
                    return await HandleBackupAsync(runtime, args, positional, mode, consoleSink, stdout, stderr, ct).ConfigureAwait(false);

                case "cert-check":
                    return await HandleCertCheckAsync(runtime, args, stdout, ct).ConfigureAwait(false);

                case "cert-renew":
                    return await HandleCertRenewAsync(runtime, positional, mode, consoleSink, stdout, stderr, ct).ConfigureAwait(false);

                case "bootstrap":
                    return await HandleBootstrapAsync(runtime, args, positional, mode, consoleSink, stdout, stderr, ct).ConfigureAwait(false);

                case "drift":
                    return await HandleDriftAsync(runtime, positional, stdout, stderr, ct).ConfigureAwait(false);

                case "diagnostics":
                    return await HandleDiagnosticsAsync(runtime, args, positional, stdout, stderr, ct).ConfigureAwait(false);

                case "tunnel":
                    return await HandleTunnelAsync(runtime, args, positional, stdout, stderr, ct).ConfigureAwait(false);

                case "maintenance":
                    return await HandleMaintenanceAsync(runtime, args, positional, mode, consoleSink, stdout, stderr, ct).ConfigureAwait(false);

                case "timers":
                    return await HandleTimersAsync(runtime, args, positional, mode, consoleSink, stdout, stderr, ct).ConfigureAwait(false);

                case "audit":
                    return await HandleAuditAsync(runtime, args, stdout, stderr, ct).ConfigureAwait(false);

                case "fleet":
                    return await HandleFleetAsync(runtime, args, positional, mode, consoleSink, stdout, stderr, ct).ConfigureAwait(false);

                case "vault":
                    return await HandleVaultAsync(runtime, args, positional, mode, consoleSink, stdout, stderr, ct).ConfigureAwait(false);

                default:
                    await stderr.WriteLineAsync($"Unknown command '{command}'. Run 'localee --help'.").ConfigureAwait(false);
                    return 1;
            }
        }
        catch (Exception ex)
        {
            await stderr.WriteLineAsync($"ERROR: {runtime.Redactor.Redact(ex.Message)}").ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task<int> HandleStatusAsync(LocaleeRuntime rt, List<string> pos, TextWriter stdout, CancellationToken ct)
    {
        var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
        var filterEnv = pos.Count > 1 ? pos[1] : null;
        var envs = string.IsNullOrWhiteSpace(filterEnv)
            ? ws.Environments
            : ws.Environments.Where(e => string.Equals(e.Id, filterEnv, StringComparison.OrdinalIgnoreCase)).ToList();

        if (envs.Count == 0)
        {
            await stdout.WriteLineAsync("No environments configured in workspace.").ConfigureAwait(false);
            return 0;
        }

        await stdout.WriteLineAsync($"{"ENV",-26} {"SERVER",-18} {"RELEASE",-16} {"MAINT",-6} {"DOMAINS"}").ConfigureAwait(false);
        await stdout.WriteLineAsync(new string('-', 88)).ConfigureAwait(false);
        foreach (var e in envs)
        {
            var tag = e.CurrentRelease?.Tag ?? "(none)";
            var maint = e.Maintenance.Enabled ? "ON" : "off";
            var domains = string.Join(", ", e.Domains);
            await stdout.WriteLineAsync($"{e.Id,-26} {e.ServerId,-18} {tag,-16} {maint,-6} {domains}").ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<int> HandleDeployAsync(
        LocaleeRuntime rt,
        string[] args,
        List<string> pos,
        ExecutionMode mode,
        IRunEventSink sink,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (pos.Count < 2)
        {
            await stderr.WriteLineAsync("Usage: localee deploy <app@env> --tag <tag> [--dry-run] [--skip-backup] [--promote-from <srcEnv>]").ConfigureAwait(false);
            return 1;
        }

        var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
        var env = RequireEnv(ws, pos[1]);
        var promoteFrom = GetOption(args, "--promote-from");

        if (!string.IsNullOrWhiteSpace(promoteFrom))
        {
            var srcEnv = RequireEnv(ws, promoteFrom);
            var (diff, notes, res) = await rt.DeployExecutor.PromoteAsync(ws, srcEnv, env, mode, sink, ct).ConfigureAwait(false);
            await stdout.WriteLineAsync($"Cross-env diff ({srcEnv.Id} -> {env.Id}): {diff.Items.Count(i => i.Status != "Same")} difference(s), MissingInTarget={diff.HasMissingInTarget}").ConfigureAwait(false);
            if (notes is not null && notes.Commits.Count > 0)
            {
                await stdout.WriteLineAsync($"Release notes ({notes.Commits.Count} commits):").ConfigureAwait(false);
                foreach (var c in notes.Commits.Take(10))
                {
                    await stdout.WriteLineAsync($"  {c.ShortSha} {c.Message}").ConfigureAwait(false);
                }
            }

            return res.Succeeded ? 0 : 1;
        }

        var tag = GetOption(args, "--tag");
        if (string.IsNullOrWhiteSpace(tag))
        {
            await stderr.WriteLineAsync("Missing --tag <tag> (or --promote-from <srcEnv>).").ConfigureAwait(false);
            return 1;
        }

        var skipBackup = HasFlag(args, "--skip-backup");
        var result = await rt.DeployExecutor.DeployAsync(ws, env, tag, mode, skipBackup, updateComposeFile: false, liveSink: sink, ct: ct).ConfigureAwait(false);
        await stdout.WriteLineAsync(result.Run.Summary).ConfigureAwait(false);
        return result.Succeeded ? 0 : 1;
    }

    private static async Task<int> HandleRollbackAsync(
        LocaleeRuntime rt,
        string[] args,
        List<string> pos,
        ExecutionMode mode,
        IRunEventSink sink,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (pos.Count < 2)
        {
            await stderr.WriteLineAsync("Usage: localee rollback <app@env> [--tag <tag>] [--snapshot <id>] [--dry-run]").ConfigureAwait(false);
            return 1;
        }

        var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
        var env = RequireEnv(ws, pos[1]);
        var tag = GetOption(args, "--tag");
        var snap = GetOption(args, "--snapshot");
        var res = await rt.DeployExecutor.RollbackAsync(ws, env, tag, snap, mode, sink, ct).ConfigureAwait(false);
        await stdout.WriteLineAsync(res.Run.Summary).ConfigureAwait(false);
        return res.Succeeded ? 0 : 1;
    }

    private static async Task<int> HandleRestartAsync(
        LocaleeRuntime rt,
        string[] args,
        List<string> pos,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (pos.Count < 2)
        {
            await stderr.WriteLineAsync("Usage: localee restart <app@env> [--service <name>]").ConfigureAwait(false);
            return 1;
        }

        var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
        var env = RequireEnv(ws, pos[1]);
        var srv = RequireServer(ws, env.ServerId);
        var session = await rt.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(false);
        var res = await rt.ComposeExecutor.RestartServiceAsync(session, env, GetOption(args, "--service"), ct).ConfigureAwait(false);
        await stdout.WriteLineAsync(res.Succeeded ? $"Restarted {env.Id}." : $"Restart failed: {res.StdErr}").ConfigureAwait(false);
        return res.Succeeded ? 0 : 1;
    }

    private static async Task<int> HandleLogsAsync(
        LocaleeRuntime rt,
        string[] args,
        List<string> pos,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (pos.Count < 2)
        {
            await stderr.WriteLineAsync("Usage: localee logs <app@env> [--service <name>] [--tail <n>] [--follow] [--nginx-error|--nginx-access]").ConfigureAwait(false);
            return 1;
        }

        var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
        var env = RequireEnv(ws, pos[1]);
        var srv = RequireServer(ws, env.ServerId);
        var session = await rt.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(false);
        var tail = int.TryParse(GetOption(args, "--tail"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 100;
        var follow = HasFlag(args, "--follow");
        var progress = new Progress<OutputLine>(line => (line.IsStdErr ? stderr : stdout).Write(line.Text));

        if (HasFlag(args, "--nginx-error") || HasFlag(args, "--nginx-access"))
        {
            await rt.ComposeExecutor.StreamNginxLogsAsync(session, env, HasFlag(args, "--nginx-error"), tail, follow, progress, ct).ConfigureAwait(false);
        }
        else
        {
            await rt.ComposeExecutor.StreamLogsAsync(session, env, GetOption(args, "--service"), tail, follow, progress, ct).ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<int> HandleBackupAsync(
        LocaleeRuntime rt,
        string[] args,
        List<string> pos,
        ExecutionMode mode,
        IRunEventSink sink,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (pos.Count < 2)
        {
            await stderr.WriteLineAsync("Usage: localee backup <app@env> [--kind all|postgres|volumes|certs] [--restore-drill <path>] [--dry-run]").ConfigureAwait(false);
            return 1;
        }

        var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
        var env = RequireEnv(ws, pos[1]);
        var drillPath = GetOption(args, "--restore-drill");
        PipelineResult res;
        if (!string.IsNullOrWhiteSpace(drillPath))
        {
            res = await rt.BackupManager.RestoreToScratchDrillAsync(ws, env, drillPath, mode, sink, ct).ConfigureAwait(false);
        }
        else
        {
            var kind = GetOption(args, "--kind") ?? "all";
            res = await rt.BackupManager.RunBackupAsync(ws, env, kind, mode, sink, ct: ct).ConfigureAwait(false);
        }

        await stdout.WriteLineAsync(res.Run.Summary).ConfigureAwait(false);
        return res.Succeeded ? 0 : 1;
    }

    private static async Task<int> HandleCertCheckAsync(LocaleeRuntime rt, string[] args, TextWriter stdout, CancellationToken ct)
    {
        var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
        var warn = int.TryParse(GetOption(args, "--warn"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) ? w : 21;
        var crit = int.TryParse(GetOption(args, "--critical"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) ? c : 7;
        var certs = await rt.CertificateManager.ScanAllAsync(ws, warn, crit, ct).ConfigureAwait(false);

        foreach (var cert in certs)
        {
            await stdout.WriteLineAsync($"{cert.Domain,-34} {cert.DaysLeft,4}d  [{cert.State,-8}]  {cert.EnvironmentId} {cert.Error}").ConfigureAwait(false);
        }

        return certs.Any(x => x.State is CertThresholdState.Expired or CertThresholdState.Critical or CertThresholdState.Error) ? 1 : 0;
    }

    private static async Task<int> HandleCertRenewAsync(
        LocaleeRuntime rt,
        List<string> pos,
        ExecutionMode mode,
        IRunEventSink sink,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (pos.Count < 2)
        {
            await stderr.WriteLineAsync("Usage: localee cert-renew <app@env> [--dry-run]").ConfigureAwait(false);
            return 1;
        }

        var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
        var env = RequireEnv(ws, pos[1]);
        var res = await rt.CertificateManager.RenewAsync(ws, env, mode, sink, ct).ConfigureAwait(false);
        await stdout.WriteLineAsync(res.Run.Summary).ConfigureAwait(false);
        return res.Succeeded ? 0 : 1;
    }

    private static async Task<int> HandleBootstrapAsync(
        LocaleeRuntime rt,
        string[] args,
        List<string> pos,
        ExecutionMode mode,
        IRunEventSink sink,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (pos.Count < 2)
        {
            await stderr.WriteLineAsync("Usage: localee bootstrap <app@env> [--dry-run] [--resume]").ConfigureAwait(false);
            return 1;
        }

        var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
        var env = RequireEnv(ws, pos[1]);
        var res = await rt.BootstrapExecutor.BootstrapEnvironmentAsync(ws, env, mode, HasFlag(args, "--resume"), sink, ct).ConfigureAwait(false);
        await stdout.WriteLineAsync(res.Run.Summary).ConfigureAwait(false);
        return res.Succeeded ? 0 : 1;
    }

    private static async Task<int> HandleDriftAsync(LocaleeRuntime rt, List<string> pos, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
        var targets = pos.Count > 1 ? [RequireEnv(ws, pos[1])] : ws.Environments;
        var anyDrift = false;

        foreach (var env in targets)
        {
            var report = await rt.DriftDetector.CheckDriftAsync(ws, env, ct).ConfigureAwait(false);
            if (!report.HasDrift)
            {
                await stdout.WriteLineAsync($"[OK] {env.Id}: no drift detected.").ConfigureAwait(false);
                continue;
            }

            anyDrift = true;
            await stderr.WriteLineAsync($"[DRIFT] {env.Id}: {report.Items.Count} issue(s):").ConfigureAwait(false);
            foreach (var item in report.Items)
            {
                await stderr.WriteLineAsync($"  - [{item.Severity}] {item.Category} ({item.Subject}): expected '{item.Expected}', got '{item.Actual}'").ConfigureAwait(false);
            }
        }

        return anyDrift ? 3 : 0;
    }

    private static async Task<int> HandleDiagnosticsAsync(
        LocaleeRuntime rt,
        string[] args,
        List<string> pos,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (pos.Count < 2)
        {
            await stderr.WriteLineAsync("Usage: localee diagnostics <app@env> --output <path.zip>").ConfigureAwait(false);
            return 1;
        }

        var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
        var env = RequireEnv(ws, pos[1]);
        var output = GetOption(args, "--output") ?? Path.Combine(Environment.CurrentDirectory, $"localee-diag-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.zip");
        var res = await rt.DiagnosticsCollector.ExportBundleAsync(ws, env, output, ct).ConfigureAwait(false);
        await stdout.WriteLineAsync($"Exported redacted diagnostics zip: {res.OutputZipPath} ({res.FileCount} files, {res.RedactedMatchCount} redactions).").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> HandleTunnelAsync(
        LocaleeRuntime rt,
        string[] args,
        List<string> pos,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (pos.Count < 2)
        {
            await stderr.WriteLineAsync("Usage: localee tunnel <serverId> --remote <host:port> [--local-port <port>] [--label <label>]").ConfigureAwait(false);
            return 1;
        }

        var remoteSpec = GetOption(args, "--remote");
        if (string.IsNullOrWhiteSpace(remoteSpec) || !remoteSpec.Contains(':'))
        {
            await stderr.WriteLineAsync("Specify --remote <host:port> (e.g. untout-postgres:5432).").ConfigureAwait(false);
            return 1;
        }

        var parts = remoteSpec.Split(':');
        if (!int.TryParse(parts[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var remotePort))
        {
            await stderr.WriteLineAsync("Invalid remote port.").ConfigureAwait(false);
            return 1;
        }

        var remoteHost = string.Join(':', parts[..^1]);
        var localPort = int.TryParse(GetOption(args, "--local-port"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lp) ? lp : 0;

        var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
        var srv = RequireServer(ws, pos[1]);
        var tunnel = await rt.TunnelManager.OpenTunnelAsync(ws, srv, GetOption(args, "--label") ?? remoteSpec, remoteHost, remotePort, localPort, ct: ct).ConfigureAwait(false);
        await stdout.WriteLineAsync($"Tunnel active: {tunnel.LocalEndpoint} -> {tunnel.RemoteHost}:{tunnel.RemotePort} (Ctrl+C to close)").ConfigureAwait(false);

        try
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Clean exit on Ctrl+C
        }

        return 0;
    }

    private static async Task<int> HandleMaintenanceAsync(
        LocaleeRuntime rt,
        string[] args,
        List<string> pos,
        ExecutionMode mode,
        IRunEventSink sink,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (pos.Count < 2 || (!HasFlag(args, "--enable") && !HasFlag(args, "--disable")))
        {
            await stderr.WriteLineAsync("Usage: localee maintenance <app@env> --enable|--disable [--allow-ip <ip>] [--dry-run]").ConfigureAwait(false);
            return 1;
        }

        var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
        var env = RequireEnv(ws, pos[1]);
        var allowIps = GetAllOptions(args, "--allow-ip");
        var res = await rt.NginxManager.SetMaintenanceModeAsync(ws, env, HasFlag(args, "--enable"), allowIps.Count > 0 ? allowIps : null, mode, sink, ct).ConfigureAwait(false);
        await stdout.WriteLineAsync(res.Run.Summary).ConfigureAwait(false);
        return res.Succeeded ? 0 : 1;
    }

    private static async Task<int> HandleTimersAsync(
        LocaleeRuntime rt,
        string[] args,
        List<string> pos,
        ExecutionMode mode,
        IRunEventSink sink,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (pos.Count < 2)
        {
            await stderr.WriteLineAsync("Usage: localee timers <app@env> [--install] [--dry-run]").ConfigureAwait(false);
            return 1;
        }

        var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
        var env = RequireEnv(ws, pos[1]);
        if (HasFlag(args, "--install"))
        {
            var res = await rt.TimerManager.InstallOrUpdateTimersAsync(ws, env, mode, sink, ct).ConfigureAwait(false);
            await stdout.WriteLineAsync(res.Run.Summary).ConfigureAwait(false);
            return res.Succeeded ? 0 : 1;
        }

        var srv = RequireServer(ws, env.ServerId);
        var session = await rt.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(false);
        var timers = await rt.TimerManager.AuditTimersAsync(session, env, ct).ConfigureAwait(false);
        foreach (var t in timers)
        {
            await stdout.WriteLineAsync($"{t.UnitName,-38} installed={t.Installed} active={t.Active} stale={t.IsStale} drift={t.HasUnitDrift} ({t.Details})").ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<int> HandleAuditAsync(LocaleeRuntime rt, string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        var baselineServerId = GetOption(args, "--baseline");
        if (!string.IsNullOrWhiteSpace(baselineServerId))
        {
            var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
            var srv = RequireServer(ws, baselineServerId);
            var session = await rt.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(false);
            var report = await rt.ServerAuditExecutor.RunBaselineAuditAsync(session, srv, ct).ConfigureAwait(false);
            foreach (var c in report.Checks)
            {
                await stdout.WriteLineAsync($"[{c.Status,-7}] {c.Category,-10} {c.Name,-28} {c.Details}").ConfigureAwait(false);
            }

            return 0;
        }

        var exportPath = GetOption(args, "--export");
        if (!string.IsNullOrWhiteSpace(exportPath))
        {
            await rt.RunStore.ExportAuditLogAsync(exportPath, ct).ConfigureAwait(false);
            await stdout.WriteLineAsync($"Exported audit log to {exportPath}.").ConfigureAwait(false);
            return 0;
        }

        var entries = await rt.RunStore.ListAuditAsync(50, ct).ConfigureAwait(false);
        foreach (var e in entries)
        {
            await stdout.WriteLineAsync($"{e.TimestampUtc:u} [{e.Action}] ok={e.Success} env={e.EnvironmentId} {e.Details}").ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<int> HandleFleetAsync(
        LocaleeRuntime rt,
        string[] args,
        List<string> pos,
        ExecutionMode mode,
        IRunEventSink sink,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (pos.Count < 2)
        {
            await stderr.WriteLineAsync("Usage: localee fleet <deploy|prune|reboot> ...").ConfigureAwait(false);
            return 1;
        }

        var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
        switch (pos[1].ToLowerInvariant())
        {
            case "deploy":
                var envName = pos.Count > 2 ? pos[2] : "prod";
                var tag = GetOption(args, "--tag") ?? "latest";
                var results = await rt.FleetExecutor.DeployOrderedAsync(ws, envName, tag, mode, sink, ct).ConfigureAwait(false);
                await stdout.WriteLineAsync($"Fleet deploy completed: {results.Count(r => r.Succeeded)}/{results.Count} succeeded.").ConfigureAwait(false);
                return results.All(r => r.Succeeded) ? 0 : 1;

            case "prune":
                var pruneRes = await rt.FleetExecutor.PruneAllServersAsync(ws, ct).ConfigureAwait(false);
                foreach (var kv in pruneRes)
                {
                    await stdout.WriteLineAsync($"{kv.Key}: {(kv.Value.Succeeded ? "pruned" : kv.Value.StdErr)}").ConfigureAwait(false);
                }

                return pruneRes.Values.All(v => v.Succeeded) ? 0 : 1;

            case "reboot":
                if (pos.Count < 3)
                {
                    await stderr.WriteLineAsync("Usage: localee fleet reboot <serverId> [--dry-run]").ConfigureAwait(false);
                    return 1;
                }

                var srv = RequireServer(ws, pos[2]);
                var rebootRes = await rt.FleetExecutor.SafeServerRebootAsync(ws, srv, mode, sink, ct).ConfigureAwait(false);
                await stdout.WriteLineAsync(rebootRes.Run.Summary).ConfigureAwait(false);
                return rebootRes.Succeeded ? 0 : 1;

            default:
                await stderr.WriteLineAsync($"Unknown fleet subcommand '{pos[1]}'.").ConfigureAwait(false);
                return 1;
        }
    }

    private static async Task<int> HandleVaultAsync(
        LocaleeRuntime rt,
        string[] args,
        List<string> pos,
        ExecutionMode mode,
        IRunEventSink sink,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (pos.Count < 2)
        {
            await stderr.WriteLineAsync("Usage: localee vault <generate|set|where-used|expiring|export|import|self-backup|rotate> ...").ConfigureAwait(false);
            return 1;
        }

        var sub = pos[1].ToLowerInvariant();
        switch (sub)
        {
            case "generate":
                var len = int.TryParse(GetOption(args, "--length"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 32;
                await stdout.WriteLineAsync(SecretGenerator.Generate(len, SecretCharset.UrlSafe)).ConfigureAwait(false);
                return 0;

            case "set":
                if (pos.Count < 3)
                {
                    await stderr.WriteLineAsync("Usage: localee vault set <secretId> --value <val>").ConfigureAwait(false);
                    return 1;
                }

                var val = GetOption(args, "--value");
                if (string.IsNullOrEmpty(val))
                {
                    await stderr.WriteLineAsync("Missing --value.").ConfigureAwait(false);
                    return 1;
                }

                await rt.Vault.SetSecretAsync(pos[2], val, ct: ct).ConfigureAwait(false);
                await stdout.WriteLineAsync($"Stored secret '{pos[2]}'.").ConfigureAwait(false);
                return 0;

            case "where-used":
                var ws = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
                var settings = await rt.SettingsStore.LoadAsync(ct).ConfigureAwait(false);
                var usages = SecretLifecycleAnalyzer.FindWhereUsed(ws, settings, pos.Count > 2 ? pos[2] : null);
                foreach (var u in usages)
                {
                    await stdout.WriteLineAsync($"{u.SecretId,-34} {u.LocationType,-12} {u.TargetId}.{u.Field}").ConfigureAwait(false);
                }

                return 0;

            case "expiring":
                var days = int.TryParse(GetOption(args, "--days"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? d : 30;
                var metas = await rt.Vault.ListMetadataAsync(ct).ConfigureAwait(false);
                var alerts = SecretLifecycleAnalyzer.FindExpiringSecrets(metas, DateTimeOffset.UtcNow, days);
                foreach (var a in alerts)
                {
                    await stdout.WriteLineAsync($"{a.SecretId,-34} {a.DaysLeft,4}d (expires {a.ExpiresAtUtc:u})").ConfigureAwait(false);
                }

                return 0;

            case "export":
                if (pos.Count < 3)
                {
                    await stderr.WriteLineAsync("Usage: localee vault export <file> --passphrase <pass>").ConfigureAwait(false);
                    return 1;
                }

                await rt.Portability.ExportEncryptedBundleAsync(pos[2], GetOption(args, "--passphrase") ?? string.Empty, ct).ConfigureAwait(false);
                await stdout.WriteLineAsync($"Exported encrypted bundle to {pos[2]}.").ConfigureAwait(false);
                return 0;

            case "import":
                if (pos.Count < 3)
                {
                    await stderr.WriteLineAsync("Usage: localee vault import <file> --passphrase <pass> [--overwrite]").ConfigureAwait(false);
                    return 1;
                }

                await rt.Portability.ImportEncryptedBundleAsync(pos[2], GetOption(args, "--passphrase") ?? string.Empty, HasFlag(args, "--overwrite"), ct).ConfigureAwait(false);
                await stdout.WriteLineAsync($"Imported encrypted bundle from {pos[2]}.").ConfigureAwait(false);
                return 0;

            case "self-backup":
                var outPath = await rt.SelfBackup.RunSelfBackupAsync(GetOption(args, "--passphrase") ?? string.Empty, ct).ConfigureAwait(false);
                await stdout.WriteLineAsync($"Self-backup written to {outPath}.").ConfigureAwait(false);
                return 0;

            case "rotate":
                if (pos.Count < 3)
                {
                    await stderr.WriteLineAsync("Usage: localee vault rotate <app@env> --secret <id> --env-key <KEY> [--pg-role <role>] [--dry-run]").ConfigureAwait(false);
                    return 1;
                }

                var wsRot = await rt.WorkspaceStore.LoadAsync(ct).ConfigureAwait(false);
                var envRot = RequireEnv(wsRot, pos[2]);
                var rotRes = await rt.SecretLifecycle.RotateSecretAsync(
                    wsRot,
                    envRot,
                    GetOption(args, "--secret") ?? string.Empty,
                    GetOption(args, "--env-key") ?? string.Empty,
                    GetOption(args, "--pg-role"),
                    mode,
                    sink,
                    ct).ConfigureAwait(false);
                await stdout.WriteLineAsync(rotRes.Run.Summary).ConfigureAwait(false);
                return rotRes.Succeeded ? 0 : 1;

            default:
                await stderr.WriteLineAsync($"Unknown vault subcommand '{sub}'.").ConfigureAwait(false);
                return 1;
        }
    }

    private static EnvironmentDefinition RequireEnv(Workspace ws, string envId)
    {
        var env = ws.FindEnvironment(envId);
        if (env is null)
        {
            throw new InvalidOperationException($"Environment '{envId}' not found in workspace.");
        }

        return env;
    }

    private static ServerDefinition RequireServer(Workspace ws, string serverId)
    {
        var srv = ws.FindServer(serverId);
        if (srv is null)
        {
            throw new InvalidOperationException($"Server '{serverId}' not found in workspace.");
        }

        return srv;
    }

    private static bool HasFlag(string[] args, string flag)
    {
        return args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
    }

    private static string GetOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static List<string> GetAllOptions(string[] args, string name)
    {
        var values = new List<string>();
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                values.Add(args[i + 1]);
            }
        }

        return values;
    }

    private static List<string> GetPositionals(string[] args)
    {
        var list = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                if (a is not ("--dry-run" or "--skip-backup" or "--follow" or "--nginx-error" or "--nginx-access" or "--resume" or "--enable" or "--disable" or "--install" or "--overwrite"))
                {
                    i++;
                }

                continue;
            }

            list.Add(a);
        }

        return list;
    }

    private static void PrintHelp(TextWriter stdout)
    {
        stdout.WriteLine("""
            Localee CLI — Local-only multi-server operations companion

            Usage:
              localee status [app@env]
              localee deploy <app@env> --tag <tag> [--dry-run] [--skip-backup] [--promote-from <srcEnv>]
              localee rollback <app@env> [--tag <tag>] [--snapshot <id>] [--dry-run]
              localee restart <app@env> [--service <name>]
              localee logs <app@env> [--service <name>] [--tail <n>] [--follow] [--nginx-error|--nginx-access]
              localee backup <app@env> [--kind all|postgres|volumes|certs] [--restore-drill <path>] [--dry-run]
              localee cert-check [--warn <days>] [--critical <days>]
              localee cert-renew <app@env> [--dry-run]
              localee bootstrap <app@env> [--dry-run] [--resume]
              localee drift [app@env]
              localee diagnostics <app@env> --output <file.zip>
              localee tunnel <serverId> --remote <host:port> [--local-port <port>] [--label <label>]
              localee maintenance <app@env> --enable|--disable [--allow-ip <ip>...] [--dry-run]
              localee timers <app@env> [--install] [--dry-run]
              localee audit [--baseline <serverId>] [--export <file.json>]
              localee fleet <deploy <envName> --tag <tag> | prune | reboot <serverId>> [--dry-run]
              localee vault <generate|set|where-used|expiring|export|import|self-backup|rotate> ...
            """);
    }

    private sealed class WriterRunEventSink(TextWriter stdout, TextWriter stderr) : IRunEventSink
    {
        public Task EmitAsync(RunEvent runEvent, CancellationToken ct = default)
        {
            var writer = runEvent.IsStdErr ? stderr : stdout;
            return writer.WriteLineAsync($"[{runEvent.TimestampUtc:HH:mm:ss}] [{runEvent.Kind}] {runEvent.Message}");
        }
    }
}
