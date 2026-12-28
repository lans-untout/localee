using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Localee.Core.Models;
using Localee.Core.Pipeline;

namespace Localee.App.ViewModels;

public sealed class StatusCell
{
    public string Category { get; set; } = string.Empty;
    public string Severity { get; set; } = "neutral"; // ok | warn | error | neutral
    public string StatusText { get; set; } = "-";
    public string Detail { get; set; } = string.Empty;
}

public sealed class AppStatusRow
{
    public string AppId { get; set; } = string.Empty;
    public string AppName { get; set; } = string.Empty;
    public string EnvironmentsText { get; set; } = string.Empty;
    public string ReleaseText { get; set; } = string.Empty;
    public ObservableCollection<StatusCell> Cells { get; } = [];
}

public sealed partial class MainViewModel
{
    private static readonly string[] MatrixCategories = ["Backend", "Health", "Certificate", "Database", "Server", "Drift", "Maintenance"];

    [ObservableProperty]
    private string _matrixSummaryText = "Matrix not refreshed yet. Click 'Refresh Status Matrix' to inspect all apps.";

    public ObservableCollection<AppStatusRow> AppStatusRows { get; } = [];

    [RelayCommand]
    private async Task RefreshStatusMatrixAsync()
    {
        await RunOperationAsync("Refresh status & certificates (all apps)", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            AppStatusRows.Clear();

            // 1. Certificates: single TLS + certbot scan for every configured domain
            var certs = await _runtime.CertificateManager.ScanAllAsync(ws, AppSettings.CertWarnDays, AppSettings.CertCriticalDays, ct).ConfigureAwait(true);
            Certificates.Clear();
            foreach (var cert in certs)
            {
                Certificates.Add(cert);
            }

            var criticalCerts = certs.Count(c => c.State is CertThresholdState.Critical or CertThresholdState.Expired or CertThresholdState.Error);
            CertSummaryText = $"Scanned {certs.Count} domain(s); critical/expired/error={criticalCerts}.";
            RefreshEnvScopedCollections();

            // 2. Server metrics cache (per server)
            var metricsByServer = new Dictionary<string, ServerMetrics>(StringComparer.OrdinalIgnoreCase);
            ServerMetrics.Clear();
            foreach (var srv in ws.Servers)
            {
                var metrics = new ServerMetrics { ServerId = srv.Id, Reachable = false, Error = "Not collected" };
                try
                {
                    var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
                    metrics = await _runtime.ServerAuditExecutor.CollectMetricsAsync(session, srv, ct).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    metrics.Error = _runtime.Redactor.Redact(ex.Message);
                }

                metricsByServer[srv.Id] = metrics;
                ServerMetrics.Add(ToMetricRow(srv.Id, metrics));
            }

            // 3. Apps Ã— categories matrix
            var rowApps = ws.Apps.Count > 0
                ? ws.Apps.ToList()
                : ws.Environments
                    .Select(e => e.AppId)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(id => new AppDefinition { Id = id, Name = id })
                    .ToList();

            foreach (var app in rowApps)
            {
                ct.ThrowIfCancellationRequested();
                var appEnvs = ws.Environments.Where(e => string.Equals(e.AppId, app.Id, StringComparison.OrdinalIgnoreCase)).ToList();
                var row = new AppStatusRow
                {
                    AppId = app.Id,
                    AppName = string.IsNullOrWhiteSpace(app.Name) ? app.Id : app.Name,
                    EnvironmentsText = appEnvs.Count == 0 ? "No environment" : string.Join(", ", appEnvs.Select(e => e.Name)),
                    ReleaseText = appEnvs.Count == 0
                        ? string.Empty
                        : string.Join(" Â· ", appEnvs.Select(e => $"{e.Name}: {e.CurrentRelease?.Tag ?? "-"}"))
                };

                if (appEnvs.Count == 0)
                {
                    foreach (var cat in MatrixCategories)
                    {
                        row.Cells.Add(new StatusCell { Category = cat, Severity = "neutral", StatusText = "n/a", Detail = "No environment configured for this app." });
                    }

                    AppStatusRows.Add(row);
                    continue;
                }

                row.Cells.Add(await BuildBackendCellAsync(ws, appEnvs, ct).ConfigureAwait(true));
                row.Cells.Add(await BuildHealthCellAsync(appEnvs, ct).ConfigureAwait(true));
                row.Cells.Add(BuildCertificateCell(appEnvs, certs));
                row.Cells.Add(await BuildDatabaseCellAsync(ws, appEnvs, ct).ConfigureAwait(true));
                row.Cells.Add(BuildServerCell(appEnvs, metricsByServer));
                row.Cells.Add(await BuildDriftCellAsync(ws, appEnvs, ct).ConfigureAwait(true));
                row.Cells.Add(BuildMaintenanceCell(appEnvs));
                AppStatusRows.Add(row);
            }

            RefreshEnvScopedCollections();
            RebuildDashboardRows();
            MatrixSummaryText = $"Updated {DateTimeOffset.UtcNow.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} UTC Â· {AppStatusRows.Count} app(s) Â· {ws.Environments.Count} environment(s) Â· {certs.Count} certificate(s) scanned Â· {criticalCerts} critical.";
            return MatrixSummaryText;
        }).ConfigureAwait(true);
    }

    private async Task<StatusCell> BuildBackendCellAsync(Workspace ws, List<EnvironmentDefinition> appEnvs, CancellationToken ct)
    {
        var severity = "neutral";
        var texts = new List<string>();
        var details = new List<string>();

        foreach (var env in appEnvs)
        {
            try
            {
                var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
                var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
                var statuses = await _runtime.ComposeExecutor.GetStatusAsync(session, env, ct).ConfigureAwait(true);
                if (statuses.Count == 0)
                {
                    severity = Worst(severity, "warn");
                    texts.Add($"{env.Name}: 0 up");
                    details.Add($"{env.Name}: docker compose ps returned no containers");
                    continue;
                }

                var bad = statuses.Count(c =>
                    c.IsExit137 ||
                    string.Equals(c.Health, "unhealthy", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(c.State, "exited", StringComparison.OrdinalIgnoreCase) ||
                    c.RestartCount >= 5);
                var running = statuses.Count(c =>
                    string.Equals(c.State, "running", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(c.Health, "unhealthy", StringComparison.OrdinalIgnoreCase));

                texts.Add($"{env.Name}: {running}/{statuses.Count} up");
                if (bad > 0)
                {
                    severity = Worst(severity, "error");
                    details.Add($"{env.Name}: {bad} failing/OOM/unhealthy container(s)");
                }
                else
                {
                    severity = Worst(severity, "ok");
                    details.Add($"{env.Name}: all {statuses.Count} running/healthy");
                }
            }
            catch (Exception ex)
            {
                severity = Worst(severity, "error");
                texts.Add($"{env.Name}: error");
                details.Add($"{env.Name}: {_runtime.Redactor.Redact(ex.Message)}");
            }
        }

        return new StatusCell
        {
            Category = "Backend",
            Severity = severity,
            StatusText = string.Join(" | ", texts),
            Detail = string.Join("; ", details)
        };
    }

    private async Task<StatusCell> BuildHealthCellAsync(List<EnvironmentDefinition> appEnvs, CancellationToken ct)
    {
        var severity = "neutral";
        var texts = new List<string>();
        var details = new List<string>();

        foreach (var env in appEnvs)
        {
            var results = await ProbeHealthChecksAsync(env, ct).ConfigureAwait(true);
            if (results.Count == 0)
            {
                details.Add($"{env.Name}: no HealthUrls/SmokeChecks configured");
                continue;
            }

            var okCount = results.Count(r => r.Success);
            texts.Add($"{env.Name}: {okCount}/{results.Count} OK");
            if (okCount == results.Count)
            {
                severity = Worst(severity, "ok");
            }
            else
            {
                severity = Worst(severity, "error");
                foreach (var fail in results.Where(r => !r.Success))
                {
                    details.Add($"{env.Name}: {fail.Url} -> {fail.Error ?? "HTTP " + fail.StatusCode.ToString(CultureInfo.InvariantCulture)}");
                }
            }
        }

        return new StatusCell
        {
            Category = "Health",
            Severity = severity,
            StatusText = texts.Count == 0 ? "No URLs" : string.Join(" | ", texts),
            Detail = details.Count == 0 ? "No health/smoke URLs configured" : string.Join("; ", details)
        };
    }

    private static StatusCell BuildCertificateCell(List<EnvironmentDefinition> appEnvs, IReadOnlyList<CertStatus> allCerts)
    {
        var severity = "neutral";
        var texts = new List<string>();
        var details = new List<string>();

        foreach (var env in appEnvs)
        {
            if (env.Domains.Count == 0)
            {
                continue;
            }

            var envCerts = allCerts.Where(c => string.Equals(c.EnvironmentId, env.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            if (envCerts.Count == 0)
            {
                severity = Worst(severity, "error");
                texts.Add($"{env.Name}: probe failed");
                details.Add($"{env.Name}: no certificate probe results");
                continue;
            }

            var minDays = envCerts.Min(c => c.DaysLeft);
            if (envCerts.Any(c => c.State is CertThresholdState.Expired or CertThresholdState.Error))
            {
                severity = Worst(severity, "error");
            }
            else if (envCerts.Any(c => c.State is CertThresholdState.Critical or CertThresholdState.Warning))
            {
                severity = Worst(severity, "warn");
            }
            else
            {
                severity = Worst(severity, "ok");
            }

            texts.Add(minDays <= 0 ? $"{env.Name}: expired" : $"{env.Name}: {minDays.ToString(CultureInfo.InvariantCulture)}d");
            details.Add($"{env.Name}: {string.Join(", ", envCerts.Select(c => $"{c.Domain}={c.DaysLeft.ToString(CultureInfo.InvariantCulture)}d/{c.State}"))}");
        }

        return new StatusCell
        {
            Category = "Certificate",
            Severity = severity,
            StatusText = texts.Count == 0 ? "No domains" : string.Join(" | ", texts),
            Detail = details.Count == 0 ? "No domains configured" : string.Join("; ", details)
        };
    }

    private async Task<StatusCell> BuildDatabaseCellAsync(Workspace ws, List<EnvironmentDefinition> appEnvs, CancellationToken ct)
    {
        var severity = "neutral";
        var texts = new List<string>();
        var details = new List<string>();

        foreach (var env in appEnvs)
        {
            if (env.BackupPolicy.Databases.Count == 0 || string.IsNullOrWhiteSpace(env.BackupPolicy.PostgresContainer))
            {
                details.Add($"{env.Name}: no Postgres database configured");
                continue;
            }

            try
            {
                var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
                var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
                var res = await session.RunAsync(new RemoteCommand
                {
                    Executable = "docker",
                    Arguments = ["exec", env.BackupPolicy.PostgresContainer, "pg_isready", "-U", env.BackupPolicy.PostgresAdminUser],
                    Timeout = TimeSpan.FromSeconds(10)
                }, null, ct).ConfigureAwait(true);

                if (res.Succeeded)
                {
                    severity = Worst(severity, "ok");
                    texts.Add($"{env.Name}: ready");
                    details.Add($"{env.Name}: {string.Join(", ", env.BackupPolicy.Databases)}");
                }
                else
                {
                    severity = Worst(severity, "error");
                    texts.Add($"{env.Name}: down");
                    details.Add($"{env.Name}: {_runtime.Redactor.Redact(res.StdErr.Trim())}");
                }
            }
            catch (Exception ex)
            {
                severity = Worst(severity, "error");
                texts.Add($"{env.Name}: error");
                details.Add($"{env.Name}: {_runtime.Redactor.Redact(ex.Message)}");
            }
        }

        return new StatusCell
        {
            Category = "Database",
            Severity = severity,
            StatusText = texts.Count == 0 ? "n/a" : string.Join(" | ", texts),
            Detail = details.Count == 0 ? "No PostgreSQL databases configured" : string.Join("; ", details)
        };
    }

    private StatusCell BuildServerCell(List<EnvironmentDefinition> appEnvs, Dictionary<string, ServerMetrics> metricsByServer)
    {
        var severity = "neutral";
        var texts = new List<string>();
        var details = new List<string>();

        foreach (var env in appEnvs)
        {
            if (!metricsByServer.TryGetValue(env.ServerId, out var metrics))
            {
                severity = Worst(severity, "error");
                texts.Add($"{env.ServerId}: unknown");
                details.Add($"{env.ServerId}: server not in workspace");
                continue;
            }

            if (!metrics.Reachable)
            {
                severity = Worst(severity, "error");
                texts.Add($"{env.ServerId}: unreachable");
                details.Add($"{env.ServerId}: {metrics.Error}");
                continue;
            }

            var disk = metrics.DiskUsedPercent;
            var mem = metrics.MemoryUsedPercent;
            var envSev = "ok";
            if (disk >= AppSettings.DiskWarnPercent || mem >= 90)
            {
                envSev = "warn";
            }

            severity = Worst(severity, envSev);
            texts.Add($"{env.ServerId}: disk {disk.ToString("F0", CultureInfo.InvariantCulture)}% Â· mem {mem.ToString("F0", CultureInfo.InvariantCulture)}%");
            details.Add($"{env.ServerId}: CPU {metrics.CpuPercent.ToString("F1", CultureInfo.InvariantCulture)}%, disk {metrics.DiskUsedGb}/{metrics.DiskTotalGb} GB, mem {metrics.MemoryUsedMb}/{metrics.MemoryTotalMb} MB, uptime {metrics.Uptime}");
        }

        return new StatusCell
        {
            Category = "Server",
            Severity = severity,
            StatusText = string.Join(" | ", texts),
            Detail = string.Join("; ", details)
        };
    }

    private async Task<StatusCell> BuildDriftCellAsync(Workspace ws, List<EnvironmentDefinition> appEnvs, CancellationToken ct)
    {
        var severity = "neutral";
        var texts = new List<string>();
        var details = new List<string>();

        foreach (var env in appEnvs)
        {
            try
            {
                var report = await _runtime.DriftDetector.CheckDriftAsync(ws, env, ct).ConfigureAwait(true);
                _lastDriftByEnv[env.Id] = report;
                if (report.HasDrift)
                {
                    severity = Worst(severity, "warn");
                    texts.Add($"{env.Name}: {report.Items.Count} drift");
                    details.Add($"{env.Name}: {string.Join(", ", report.Items.Select(i => $"{i.Category}/{i.Subject}").Take(4))}");
                }
                else
                {
                    severity = Worst(severity, "ok");
                    texts.Add($"{env.Name}: clean");
                    details.Add($"{env.Name}: no drift detected");
                }
            }
            catch (Exception ex)
            {
                severity = Worst(severity, "warn");
                texts.Add($"{env.Name}: check failed");
                details.Add($"{env.Name}: {_runtime.Redactor.Redact(ex.Message)}");
            }
        }

        return new StatusCell
        {
            Category = "Drift",
            Severity = severity,
            StatusText = string.Join(" | ", texts),
            Detail = string.Join("; ", details)
        };
    }

    private static StatusCell BuildMaintenanceCell(List<EnvironmentDefinition> appEnvs)
    {
        var enabled = appEnvs.Where(e => e.Maintenance.Enabled).ToList();
        if (enabled.Count == 0)
        {
            return new StatusCell
            {
                Category = "Maintenance",
                Severity = "neutral",
                StatusText = "Off",
                Detail = "Maintenance mode (503) is off for all environments."
            };
        }

        return new StatusCell
        {
            Category = "Maintenance",
            Severity = "warn",
            StatusText = "ON",
            Detail = "Maintenance 503 enabled for: " + string.Join(", ", enabled.Select(e => e.Name))
        };
    }

    private static ServerMetricRow ToMetricRow(string serverId, ServerMetrics metrics)
    {
        return new ServerMetricRow
        {
            ServerId = serverId,
            Reachable = metrics.Reachable,
            CpuText = metrics.Reachable ? $"{metrics.CpuPercent.ToString("F1", CultureInfo.InvariantCulture)}% (load {metrics.CpuLoad1m.ToString("F2", CultureInfo.InvariantCulture)})" : "-",
            MemoryText = metrics.Reachable ? $"{metrics.MemoryUsedMb}/{metrics.MemoryTotalMb} MB ({metrics.MemoryUsedPercent.ToString("F1", CultureInfo.InvariantCulture)}%)" : "-",
            DiskText = metrics.Reachable ? $"{metrics.DiskUsedGb}/{metrics.DiskTotalGb} GB ({metrics.DiskUsedPercent.ToString("F1", CultureInfo.InvariantCulture)}%)" : "-",
            Uptime = metrics.Reachable ? metrics.Uptime : "-",
            Error = metrics.Error ?? string.Empty
        };
    }

    private static int SeverityRank(string severity)
    {
        return severity switch
        {
            "error" => 3,
            "warn" => 2,
            "ok" => 1,
            _ => 0
        };
    }

    private static string Worst(string a, string b)
    {
        return SeverityRank(b) > SeverityRank(a) ? b : a;
    }
}
