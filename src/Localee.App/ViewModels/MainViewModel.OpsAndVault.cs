using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Localee.App.Services;
using Localee.Core.Diff;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;
using Localee.Core.Shell;
using Localee.Core.Templates;
using Localee.Executors.Ops;

namespace Localee.App.ViewModels;

public sealed partial class MainViewModel
{
    [ObservableProperty]
    private string _restoreDumpPathInput = string.Empty;

    [ObservableProperty]
    private string _databaseTargetName = string.Empty;

    [ObservableProperty]
    private string _databaseQuerySql = "SELECT now();";

    [ObservableProperty]
    private string _databaseQueryResultText = string.Empty;

    [ObservableProperty]
    private string _databaseHealthText = string.Empty;

    [ObservableProperty]
    private string _newServerId = string.Empty;

    [ObservableProperty]
    private string _newServerAlias = string.Empty;

    [ObservableProperty]
    private string _newServerHost = string.Empty;

    [ObservableProperty]
    private string _newServerPort = "22";

    [ObservableProperty]
    private string _newServerUser = "root";

    [ObservableProperty]
    private string _newServerKeyPath = string.Empty;

    [ObservableProperty]
    private string _newServerHostKeyFingerprint = string.Empty;

    [ObservableProperty]
    private bool _newServerPrivilegeSudo;

    [ObservableProperty]
    private string _newServerJumpHostId = string.Empty;

    [ObservableProperty]
    private string _newAppId = string.Empty;

    [ObservableProperty]
    private string _newAppName = string.Empty;

    [ObservableProperty]
    private string _newAppGitHubRepo = string.Empty;

    [ObservableProperty]
    private AppTemplateDefinition _selectedTemplate;

    [ObservableProperty]
    private string _newCustomStepName = string.Empty;

    [ObservableProperty]
    private string _newCustomStepCommand = string.Empty;

    [ObservableProperty]
    private string _newCustomStepPhase = "post-up";

    [ObservableProperty]
    private string _newRunbookTitle = string.Empty;

    [ObservableProperty]
    private string _newRunbookItemsText = string.Empty;

    [ObservableProperty]
    private string _newEnvId = string.Empty;

    [ObservableProperty]
    private string _newEnvAppId = string.Empty;

    [ObservableProperty]
    private string _newEnvServerId = string.Empty;

    [ObservableProperty]
    private string _newEnvDeployPath = string.Empty;

    [ObservableProperty]
    private string _newEnvComposeProject = string.Empty;

    [ObservableProperty]
    private string _newEnvComposeFile = "docker-compose.yml";

    [ObservableProperty]
    private string _newEnvEnvFile = ".env.prod";

    [ObservableProperty]
    private string _newEnvDomains = string.Empty;

    [ObservableProperty]
    private string _newEnvNginxUpstream = string.Empty;

    [ObservableProperty]
    private string _newEnvGhcrSecretRef = string.Empty;

    [ObservableProperty]
    private string _newEnvDatabase = string.Empty;

    [ObservableProperty]
    private string _newEnvVarsText = string.Empty;

    [ObservableProperty]
    private string _newEnvVarsStatus = "Select an app to load its required environment keys.";

    [ObservableProperty]
    private string _newEnvImagesText = string.Empty;

    partial void OnNewEnvAppIdChanged(string value)
    {
        LoadNewEnvRequiredVars(value);
    }

    [RelayCommand]
    private void ReloadNewEnvVarKeys()
    {
        LoadNewEnvRequiredVars(NewEnvAppId);
    }

    private void LoadNewEnvRequiredVars(string appId)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string source = null;
        var app = Apps.FirstOrDefault(a => string.Equals(a.Id, appId, StringComparison.OrdinalIgnoreCase));
        if (app is not null)
        {
            foreach (var key in app.SchemaFields.Keys)
            {
                if (!string.IsNullOrWhiteSpace(key) && !values.ContainsKey(key))
                {
                    values[key] = app.SchemaFields[key]?.DefaultValue ?? string.Empty;
                }
            }

            var repoPath = app.LocalRepoPath;
            if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            {
                var localRoot = Apps
                    .Where(a => !string.IsNullOrWhiteSpace(a.LocalRepoPath))
                    .Select(a => Path.GetDirectoryName(a.LocalRepoPath))
                    .FirstOrDefault(dir => !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir));
                var repoName = app.GitHubRepo?.Trim().Trim('/').Split('/').LastOrDefault();
                if (!string.IsNullOrWhiteSpace(localRoot))
                {
                    foreach (var name in new[] { repoName, app.Id }.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var candidate = Path.Combine(localRoot, name);
                        if (Directory.Exists(candidate))
                        {
                            repoPath = candidate;
                            app.LocalRepoPath = candidate;
                            break;
                        }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(repoPath) && Directory.Exists(repoPath))
            {
                var candidates = new[] { ".env.example", ".env.sample", ".env.template", ".env.prod", ".env" };
                foreach (var name in candidates)
                {
                    var path = Path.Combine(repoPath, name);
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    try
                    {
                        var doc = DotEnvDocument.Parse(File.ReadAllText(path));
                        foreach (var entry in doc.Entries)
                        {
                            if (string.IsNullOrWhiteSpace(entry.Key))
                            {
                                continue;
                            }

                            var raw = entry.Value ?? string.Empty;
                            if (IsSensitiveKey(entry.Key) && IsPlaceholderSecret(raw))
                            {
                                raw = string.Empty;
                            }

                            values[entry.Key] = raw;
                        }

                        source = name;
                        break;
                    }
                    catch
                    {
                        // Ignore unreadable template and try the next candidate.
                    }
                }
            }
        }

        NewEnvVarsText = string.Join(Environment.NewLine, values.Select(kv => kv.Key + "=" + kv.Value));
        NewEnvVarsStatus = values.Count == 0
            ? "No .env template found for this app. Enter KEY=VALUE lines manually (one per line)."
            : $"Loaded {values.Count} key(s) from {(source is null ? "app schema" : source)}. Enter values; sensitive keys are stored in the vault (blank = generated CSPRNG).";
        var repoSlug = app?.GitHubRepo?.Trim().Trim('/');
        NewEnvImagesText = !string.IsNullOrWhiteSpace(repoSlug) && repoSlug.Contains('/', StringComparison.Ordinal)
            ? $"app=ghcr.io/{repoSlug}"
            : string.Empty;

        if (app is not null)
        {
            NewEnvId = app.Id + "@prod";
            NewEnvDeployPath = "/mnt/untout/" + app.Id;
            NewEnvComposeProject = PosixShell.SanitizeUnitToken(app.Id);
            NewEnvComposeFile = "docker-compose.yml";
            NewEnvEnvFile = ".env.prod";
            NewEnvDomains = string.Empty;
            NewEnvNginxUpstream = string.Empty;
            NewEnvDatabase = string.Empty;
            if (!Servers.Any(s => string.Equals(s.Id, NewEnvServerId, StringComparison.OrdinalIgnoreCase)))
            {
                NewEnvServerId = Servers.FirstOrDefault()?.Id ?? string.Empty;
            }
        }
    }

    private static bool IsPlaceholderSecret(string value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return true;
        }

        return text.Equals("change-me", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("changeme", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("change_me", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("replace-me", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("example", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("your-", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("your_", StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string> ParseImageRepositories(string text)
    {
        var images = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = (text ?? string.Empty).Split(
            ['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            if (line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            var eq = line.IndexOf('=');
            var service = eq > 0 ? line[..eq].Trim() : "app";
            var repo = eq > 0 ? line[(eq + 1)..].Trim() : line.Trim();
            if (string.IsNullOrWhiteSpace(service) || string.IsNullOrWhiteSpace(repo))
            {
                continue;
            }

            images[service] = repo;
        }

        return images;
    }

    private async Task<(int Count, int Secrets)> ApplyNewEnvVariablesAsync(EnvironmentDefinition env, CancellationToken ct)
    {
        var lines = (NewEnvVarsText ?? string.Empty).Split(
            ['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var count = 0;
        var secrets = 0;
        foreach (var line in lines)
        {
            if (line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (SecretReferences.ExtractAllIds(value).Count > 0)
            {
                env.Settings.EnvVars[key] = value;
                count++;
                continue;
            }

            if (IsSensitiveKey(key))
            {
                if (!IsVaultUnlocked)
                {
                    throw new InvalidOperationException("Vault is locked; unlock it to store environment secrets.");
                }

                var secretId = $"{env.AppId}/{env.Name}/{key}";
                var secretValue = string.IsNullOrWhiteSpace(value)
                    ? SecretGenerator.Generate(36, SecretCharset.Alphanumeric)
                    : value;
                await _runtime.Vault.SetSecretAsync(
                    secretId,
                    secretValue,
                    new SecretMetadata
                    {
                        Id = secretId,
                        Scope = $"env:{env.Id}",
                        Description = $"Created for {env.Id} {key}"
                    },
                    "created with environment",
                    ct).ConfigureAwait(true);
                _runtime.Redactor.RegisterSecret(secretId, secretValue);
                env.Settings.EnvVars[key] = SecretReferences.Format(secretId);
                secrets++;
            }
            else
            {
                env.Settings.EnvVars[key] = value;
            }

            count++;
        }

        return (count, secrets);
    }

    [ObservableProperty]
    private bool _bootstrapResume;

    [ObservableProperty]
    private string _fleetEnvironmentName = "prod";

    [ObservableProperty]
    private string _fleetTag = "latest";

    [ObservableProperty]
    private string _newSecretId = string.Empty;

    [ObservableProperty]
    private string _newSecretValue = string.Empty;

    [ObservableProperty]
    private string _newSecretDescription = string.Empty;

    [ObservableProperty]
    private string _newSecretExpiresDays = string.Empty;

    [ObservableProperty]
    private SecretMetadata _selectedSecret;

    [ObservableProperty]
    private string _revealedSecretValue = string.Empty;

    [ObservableProperty]
    private string _rotateEnvVarKey = string.Empty;

    [ObservableProperty]
    private string _rotatePostgresRole = string.Empty;

    [ObservableProperty]
    private string _bundlePath = string.Empty;

    [ObservableProperty]
    private string _bundlePassphrase = string.Empty;

    [ObservableProperty]
    private string _selfBackupPassphraseInput = string.Empty;

    partial void OnSelectedSecretChanged(SecretMetadata value)
    {
        RefreshSelectedSecretUsages(value);
    }

    private async void RefreshSelectedSecretUsages(SecretMetadata value)
    {
        SecretUsages.Clear();
        if (value is null || !IsVaultUnlocked)
        {
            return;
        }

        try
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync().ConfigureAwait(true);
            var usages = SecretLifecycleAnalyzer.FindWhereUsed(ws, AppSettings, value.Id);
            foreach (var u in usages)
            {
                SecretUsages.Add(u);
            }
        }
        catch
        {
            // Ignore transient load failures while selection changes
        }
    }

    [RelayCommand]
    private async Task RefreshBackupsAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("List backups", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var records = await _runtime.BackupManager.ListBackupsAsync(session, env, ct).ConfigureAwait(true);
            Backups.Clear();
            foreach (var r in records)
            {
                Backups.Add(r);
            }

            if (records.Count > 0)
            {
                _lastBackupByEnv[env.Id] = records[0];
            }

            BackupSummaryText = $"Found {records.Count} backup file(s) for {env.Name}.";
            RebuildDashboardRows();
            return BackupSummaryText;
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RunBackupAllAsync()
    {
        await RunBackupInternalAsync("all", true).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RunBackupPostgresAsync()
    {
        await RunBackupInternalAsync("postgres", false).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RunBackupVolumesAsync()
    {
        await RunBackupInternalAsync("volumes", true).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RunBackupCertsAsync()
    {
        await RunBackupInternalAsync("certs", false).ConfigureAwait(true);
    }

    private async Task RunBackupInternalAsync(string kind, bool confirm)
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync($"Backup ({kind})", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var res = await _runtime.BackupManager.RunBackupAsync(ws, target, kind, ExecutionMode.Execute, CreateLiveSink(), ct).ConfigureAwait(true);
            return res.Run.Summary ?? (res.Succeeded ? $"Backup ({kind}) completed." : $"Backup ({kind}) failed.");
        }, confirm: confirm, confirmDetails: $"Run '{kind}' backup for {env.Name} on server '{env.ServerId}'?").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RestoreDrillAsync()
    {
        var env = SelectedEnvironment;
        if (env is null || string.IsNullOrWhiteSpace(RestoreDumpPathInput))
        {
            StatusMessage = "Select an environment and enter a remote dump path for the restore drill.";
            return;
        }

        await RunOperationAsync("Restore-to-scratch drill", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var res = await _runtime.BackupManager.RestoreToScratchDrillAsync(ws, target, RestoreDumpPathInput.Trim(), ExecutionMode.Execute, CreateLiveSink(), ct).ConfigureAwait(true);
            return res.Run.Summary ?? (res.Succeeded ? "Restore drill completed." : "Restore drill failed.");
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RefreshTimersAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("Audit server-side timers", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var timers = await _runtime.TimerManager.AuditTimersAsync(session, env, ct).ConfigureAwait(true);
            Timers.Clear();
            foreach (var t in timers)
            {
                Timers.Add(t);
            }

            return $"Audited {timers.Count} systemd timer(s); stale/drifted={timers.Count(t => t.IsStale || t.HasUnitDrift || !t.Installed)}.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task InstallTimersAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("Install server-side timers", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var res = await _runtime.TimerManager.InstallOrUpdateTimersAsync(ws, target, ExecutionMode.Execute, CreateLiveSink(), ct).ConfigureAwait(true);
            return res.Run.Summary ?? (res.Succeeded ? "Systemd timers installed." : "Timer installation failed.");
        }, confirm: true, confirmDetails: $"Install/update systemd backup & cert timers on '{env.ServerId}' for {env.Name}?").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task InspectDatabaseAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("Inspect PostgreSQL", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var summary = await _runtime.DatabaseManager.InspectAsync(session, env, ct).ConfigureAwait(true);
            var sb = new StringBuilder();
            sb.AppendLine(CultureInfo.InvariantCulture, $"Reachable: {summary.Reachable}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Version: {summary.ServerVersion}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Connections: {summary.ActiveConnections}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Size: {summary.DatabaseSize}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Migrations: {summary.MigrationSummary ?? "(none detected)"}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Locks: {summary.Locks.Count}, Active/Slow queries: {summary.SlowQueries.Count}");
            if (!string.IsNullOrWhiteSpace(summary.Error))
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"Error: {summary.Error}");
            }

            DatabaseHealthText = sb.ToString();
            return summary.Reachable ? "PostgreSQL inspected." : $"PostgreSQL unreachable: {summary.Error}";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RunReadOnlyQueryAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        var db = string.IsNullOrWhiteSpace(DatabaseTargetName)
            ? env.BackupPolicy.Databases.FirstOrDefault() ?? "postgres"
            : DatabaseTargetName.Trim();

        await RunOperationAsync("Read-only SQL query", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var result = await _runtime.DatabaseManager.ExecuteReadOnlyQueryAsync(session, env, db, DatabaseQuerySql, 15, ct).ConfigureAwait(true);

            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                DatabaseQueryResultText = "ERROR: " + _runtime.Redactor.Redact(result.Error);
                return "Query failed.";
            }

            var sb = new StringBuilder();
            sb.AppendLine(string.Join(" | ", result.Columns));
            sb.AppendLine(new string('-', 60));
            foreach (var row in result.Rows)
            {
                sb.AppendLine(_runtime.Redactor.Redact(string.Join(" | ", row)));
            }

            sb.AppendLine(CultureInfo.InvariantCulture, $"({result.Rows.Count} row(s) in {result.DurationMs} ms)");
            DatabaseQueryResultText = sb.ToString();
            return $"Query returned {result.Rows.Count} row(s).";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task CollectMetricsAsync()
    {
        await RunOperationAsync("Collect server metrics", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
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

                ServerMetrics.Add(new ServerMetricRow
                {
                    ServerId = srv.Id,
                    Reachable = metrics.Reachable,
                    CpuText = metrics.Reachable ? $"{metrics.CpuPercent.ToString("F1", CultureInfo.InvariantCulture)}% (load {metrics.CpuLoad1m.ToString("F2", CultureInfo.InvariantCulture)})" : "-",
                    MemoryText = metrics.Reachable ? $"{metrics.MemoryUsedMb}/{metrics.MemoryTotalMb} MB ({metrics.MemoryUsedPercent.ToString("F1", CultureInfo.InvariantCulture)}%)" : "-",
                    DiskText = metrics.Reachable ? $"{metrics.DiskUsedGb}/{metrics.DiskTotalGb} GB ({metrics.DiskUsedPercent.ToString("F1", CultureInfo.InvariantCulture)}%)" : "-",
                    Uptime = metrics.Reachable ? metrics.Uptime : "-",
                    Error = metrics.Error ?? string.Empty
                });

                if (metrics.Reachable && metrics.DiskUsedPercent >= AppSettings.DiskWarnPercent)
                {
                    _runtime.Notifications.Notify(NotificationSeverity.Warning, "Disk Threshold Warning", $"{srv.Id} disk at {metrics.DiskUsedPercent.ToString("F1", CultureInfo.InvariantCulture)}%", null);
                }
            }

            return $"Collected metrics for {ServerMetrics.Count} server(s).";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RunBaselineAuditAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("Server OS baseline audit", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var report = await _runtime.ServerAuditExecutor.RunBaselineAuditAsync(session, srv, ct).ConfigureAwait(true);
            BaselineItems.Clear();
            foreach (var chk in report.Checks)
            {
                BaselineItems.Add(chk);
            }

            return $"Baseline audit for {srv.Id}: {report.Checks.Count(c => c.Status == PreflightStatus.Fail)} fail(s), {report.Checks.Count(c => c.Status == PreflightStatus.Warning)} warning(s), pending security updates={report.PendingSecurityUpdates}, reboot required={report.RebootRequired}.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        await RunOperationAsync("Save settings", async ct =>
        {
            var settings = new AppSettings
            {
                Language = SettingsLanguage,
                Theme = SettingsTheme,
                IdleLockMinutes = Math.Clamp(SettingsIdleLockMinutes, 30, 1440),
                EnableWindowsToasts = SettingsEnableToasts,
                CertWarnDays = Math.Max(1, SettingsCertWarnDays),
                CertCriticalDays = Math.Max(0, SettingsCertCriticalDays),
                DiskWarnPercent = Math.Clamp(SettingsDiskWarnPercent, 50, 99),
                HealthCheckIntervalMinutes = Math.Max(5, SettingsHealthIntervalMinutes),
                SelfBackup = new SelfBackupSettings
                {
                    Enabled = SettingsSelfBackupEnabled,
                    DestinationDirectory = string.IsNullOrWhiteSpace(SettingsSelfBackupDir) ? null : SettingsSelfBackupDir.Trim(),
                    PassphraseSecretRef = AppSettings.SelfBackup?.PassphraseSecretRef,
                    KeepSnapshots = Math.Max(1, SettingsSelfBackupKeep),
                    LastBackupAtUtc = AppSettings.SelfBackup?.LastBackupAtUtc
                },
                SchedulerLastRunsUtc = AppSettings.SchedulerLastRunsUtc ?? new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase)
            };

            await _runtime.SettingsStore.SaveAsync(settings, ct).ConfigureAwait(true);
            AppSettings = settings;
            ThemeAndLocaleManager.ApplyTheme(settings.Theme);
            ThemeAndLocaleManager.ApplyLanguage(settings.Language);
            return $"Settings saved (theme={settings.Theme}, language={settings.Language}, idleLock={settings.IdleLockMinutes}m).";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ExportAuditFileAsync()
    {
        var path = DialogService.PickSaveFile("JSON audit export (*.json)|*.json", $"localee-audit-{DateTimeOffset.UtcNow:yyyyMMdd}.json");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        await RunOperationAsync("Export audit log", async ct =>
        {
            await _runtime.RunStore.ExportAuditLogAsync(path, ct).ConfigureAwait(true);
            return $"Exported audit trail to {path}.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ExportLastRunReportAsync()
    {
        var last = RecentRuns.FirstOrDefault();
        if (last is null)
        {
            StatusMessage = "No runs recorded yet.";
            return;
        }

        var path = DialogService.PickSaveFile("Markdown report (*.md)|*.md", $"localee-run-{last.RunId}.md");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        await RunOperationAsync("Export run report", async ct =>
        {
            await _runtime.RunStore.ExportRunReportAsync(last.RunId, path, ct).ConfigureAwait(true);
            return $"Exported run report for {last.RunId} to {path}.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task AddServerAsync()
    {
        if (string.IsNullOrWhiteSpace(NewServerId) || string.IsNullOrWhiteSpace(NewServerHost))
        {
            StatusMessage = "Server ID and Host are required.";
            return;
        }

        await RunOperationAsync("Add server", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            if (ws.FindServer(NewServerId.Trim()) is not null)
            {
                return $"Server '{NewServerId.Trim()}' already exists.";
            }

            var port = int.TryParse(NewServerPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 22;
            var srv = new ServerDefinition
            {
                Id = NewServerId.Trim(),
                Alias = string.IsNullOrWhiteSpace(NewServerAlias) ? NewServerId.Trim() : NewServerAlias.Trim(),
                Host = NewServerHost.Trim(),
                Port = port,
                Username = string.IsNullOrWhiteSpace(NewServerUser) ? "root" : NewServerUser.Trim(),
                PrivilegeMode = NewServerPrivilegeSudo ? PrivilegeMode.Sudo : PrivilegeMode.Root,
                KeyPath = string.IsNullOrWhiteSpace(NewServerKeyPath) ? null : NewServerKeyPath.Trim(),
                HostKeyFingerprintSha256 = string.IsNullOrWhiteSpace(NewServerHostKeyFingerprint) ? null : NewServerHostKeyFingerprint.Trim(),
                JumpHostId = string.IsNullOrWhiteSpace(NewServerJumpHostId) ? null : NewServerJumpHostId.Trim()
            };
            ws.Servers.Add(srv);
            await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, ct).ConfigureAwait(true);
            await RefreshAllDataAsync().ConfigureAwait(true);
            return $"Added server '{srv.Id}' ({srv.Username}@{srv.Host}:{srv.Port}).";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task TestAndPinServerAsync()
    {
        var srv = SelectedServer;
        if (srv is null)
        {
            StatusMessage = "Select a server first.";
            return;
        }

        await RunOperationAsync("Test SSH & pin host key", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindServer(srv.Id) ?? srv;
            await _runtime.SshExecutor.InvalidatePoolAsync(target.Id).ConfigureAwait(true);
            var (ok, message, observedFingerprint, algorithm) = await _runtime.SshExecutor.TestConnectionAsync(ws, target, ct).ConfigureAwait(true);
            if (!ok && !string.IsNullOrWhiteSpace(observedFingerprint) && (target.HostKeyFingerprintSha256 is null || string.IsNullOrWhiteSpace(target.HostKeyFingerprintSha256)))
            {
                var pinned = DialogService.ConfirmHostKeyPin(target.Host, algorithm ?? "ssh", observedFingerprint);
                if (pinned)
                {
                    target.HostKeyFingerprintSha256 = observedFingerprint;
                    target.HostKeyAlgorithm = algorithm;
                    await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, ct).ConfigureAwait(true);
                    var verify = await _runtime.SshExecutor.TestConnectionAsync(ws, target, ct).ConfigureAwait(true);
                    await RefreshAllDataAsync().ConfigureAwait(true);
                    return verify.Ok ? $"Host key pinned and SSH verified: {verify.Message}" : $"Pinned host key but verification failed: {verify.Message}";
                }

                return "Host key was not pinned by operator.";
            }

            return ok ? $"SSH OK: {message}" : $"SSH failed: {message}";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task AddAppAsync()
    {
        if (string.IsNullOrWhiteSpace(NewAppId))
        {
            StatusMessage = "App ID is required.";
            return;
        }

        await RunOperationAsync("Add app", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            if (ws.FindApp(NewAppId.Trim()) is not null)
            {
                return $"App '{NewAppId.Trim()}' already exists.";
            }

            var app = new AppDefinition
            {
                Id = NewAppId.Trim(),
                Name = string.IsNullOrWhiteSpace(NewAppName) ? NewAppId.Trim() : NewAppName.Trim(),
                GitHubRepo = string.IsNullOrWhiteSpace(NewAppGitHubRepo) ? null : NewAppGitHubRepo.Trim()
            };
            ws.Apps.Add(app);
            await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, ct).ConfigureAwait(true);
            await RefreshAllDataAsync().ConfigureAwait(true);
            return $"Added app '{app.Id}'.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task CreateAppFromTemplateAsync()
    {
        var tpl = SelectedTemplate;
        if (tpl is null || string.IsNullOrWhiteSpace(NewAppId))
        {
            StatusMessage = "Select a template and specify an App ID.";
            return;
        }

        await RunOperationAsync("Create app from template", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var appId = NewAppId.Trim();
            if (ws.FindApp(appId) is not null)
            {
                return $"App '{appId}' already exists.";
            }

            var app = new AppDefinition
            {
                Id = appId,
                Name = string.IsNullOrWhiteSpace(NewAppName) ? appId : NewAppName.Trim(),
                SettingsSchema = tpl.Kind,
                DeploySteps = [.. tpl.DefaultDeploySteps],
                GitHubRepo = string.IsNullOrWhiteSpace(NewAppGitHubRepo) ? null : NewAppGitHubRepo.Trim(),
                Runbooks =
                [
                    new RunbookChecklist
                    {
                        Id = "standard-deploy",
                        Title = $"Deployment checklist ({tpl.Name})",
                        Items =
                        [
                            "Confirm target tag & release notes diff",
                            "Verify preflight checks passed (DNS, SSH, secrets)",
                            "Confirm smoke URLs healthy after deploy"
                        ]
                    }
                ]
            };
            ws.Apps.Add(app);
            await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, ct).ConfigureAwait(true);
            await RefreshAllDataAsync().ConfigureAwait(true);
            return $"Created app '{appId}' from template '{tpl.Id}' (kind={tpl.Kind}).";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task AddCustomStepAsync()
    {
        var env = SelectedEnvironment;
        if (env is null || string.IsNullOrWhiteSpace(NewCustomStepCommand) || string.IsNullOrWhiteSpace(NewCustomStepName))
        {
            StatusMessage = "Select an environment and enter custom step name & command.";
            return;
        }

        await RunOperationAsync("Add custom deploy step", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var app = ws.FindApp(env.AppId);
            if (app is null)
            {
                return $"App '{env.AppId}' not found.";
            }

            var stepId = PosixShell.SanitizeUnitToken(NewCustomStepName);
            app.CustomSteps.Add(new CustomStepDefinition
            {
                Id = stepId,
                Name = NewCustomStepName.Trim(),
                Phase = string.IsNullOrWhiteSpace(NewCustomStepPhase) ? "post-up" : NewCustomStepPhase.Trim(),
                Command = NewCustomStepCommand.Trim(),
                Mutating = true
            });
            await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, ct).ConfigureAwait(true);
            await RefreshAllDataAsync().ConfigureAwait(true);
            return $"Added custom deploy step '{stepId}' to app '{app.Id}'.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task AddRunbookAsync()
    {
        var env = SelectedEnvironment;
        if (env is null || string.IsNullOrWhiteSpace(NewRunbookTitle) || string.IsNullOrWhiteSpace(NewRunbookItemsText))
        {
            StatusMessage = "Select an environment and enter runbook title & checklist lines.";
            return;
        }

        await RunOperationAsync("Add runbook checklist", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var app = ws.FindApp(env.AppId);
            if (app is null)
            {
                return $"App '{env.AppId}' not found.";
            }

            var items = NewRunbookItemsText
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            app.Runbooks.Add(new RunbookChecklist
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                Title = NewRunbookTitle.Trim(),
                EnvironmentFilter = env.Id,
                Items = items
            });
            await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, ct).ConfigureAwait(true);
            await RefreshAllDataAsync().ConfigureAwait(true);
            return $"Added runbook '{NewRunbookTitle.Trim()}' with {items.Count} item(s) for {env.Name}.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task AddEnvironmentFromFormAsync()
    {
        if (string.IsNullOrWhiteSpace(NewEnvId) || string.IsNullOrWhiteSpace(NewEnvAppId) || string.IsNullOrWhiteSpace(NewEnvServerId) || string.IsNullOrWhiteSpace(NewEnvDeployPath))
        {
            StatusMessage = "Environment ID, App, Server, and Deploy Path are required.";
            return;
        }

        await RunOperationAsync("Add environment", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            if (ws.FindEnvironment(NewEnvId.Trim()) is not null)
            {
                return $"Environment '{NewEnvId.Trim()}' already exists.";
            }

            var envId = NewEnvId.Trim();
            var name = envId.Contains('@') ? envId[(envId.IndexOf('@') + 1)..] : "prod";
            var env = new EnvironmentDefinition
            {
                Id = envId,
                AppId = NewEnvAppId.Trim(),
                ServerId = NewEnvServerId.Trim(),
                Name = name,
                DeployPath = NewEnvDeployPath.Trim(),
                ComposeProject = string.IsNullOrWhiteSpace(NewEnvComposeProject) ? PosixShell.SanitizeUnitToken(envId) : NewEnvComposeProject.Trim(),
                ComposeFile = string.IsNullOrWhiteSpace(NewEnvComposeFile) ? "docker-compose.yml" : NewEnvComposeFile.Trim(),
                EnvFile = string.IsNullOrWhiteSpace(NewEnvEnvFile) ? ".env.prod" : NewEnvEnvFile.Trim(),
                NginxUpstream = string.IsNullOrWhiteSpace(NewEnvNginxUpstream) ? null : NewEnvNginxUpstream.Trim(),
                GhcrTokenSecretRef = string.IsNullOrWhiteSpace(NewEnvGhcrSecretRef) ? null : WrapSecretRef(NewEnvGhcrSecretRef.Trim()),
                Domains = [.. (NewEnvDomains ?? string.Empty).Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
            };

            if (!string.IsNullOrWhiteSpace(NewEnvDatabase))
            {
                env.BackupPolicy.Databases.Add(NewEnvDatabase.Trim());
            }

            foreach (var image in ParseImageRepositories(NewEnvImagesText))
            {
                env.Images[image.Key] = image.Value;
            }

            var (varCount, secretCount) = await ApplyNewEnvVariablesAsync(env, ct).ConfigureAwait(true);
            ws.Environments.Add(env);
            await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, ct).ConfigureAwait(true);
            await RefreshAllDataAsync().ConfigureAwait(true);
            if (AutoScanEnabled)
            {
                _pendingSelectedAppRefresh = true;
            }
            if (!string.IsNullOrWhiteSpace(NewEnvAppId))
            {
                var newApp = Apps.FirstOrDefault(a => string.Equals(a.Id, NewEnvAppId, StringComparison.OrdinalIgnoreCase));
                if (newApp is not null && !ReferenceEquals(SelectedApp, newApp))
                {
                    SelectedApp = newApp;
                }
            }

            SelectedEnvironment = Environments.FirstOrDefault(e => string.Equals(e.Id, envId, StringComparison.OrdinalIgnoreCase));
            return $"Added environment '{envId}' on server '{env.ServerId}' at '{env.DeployPath}' with {varCount} env var(s) ({secretCount} stored as vault secrets).";
        }).ConfigureAwait(true);
    }

    private static string WrapSecretRef(string raw)
    {
        return SecretReferences.TryExtractSingleId(raw, out _) ? raw : SecretReferences.Format(raw);
    }

    [RelayCommand]
    private async Task BootstrapDryRunAsync()
    {
        await BootstrapInternalAsync(true).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task BootstrapExecuteAsync()
    {
        await BootstrapInternalAsync(false).ConfigureAwait(true);
    }

    private async Task BootstrapInternalAsync(bool dryRun)
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        var mode = dryRun ? ExecutionMode.DryRun : ExecutionMode.Execute;
        await RunOperationAsync(dryRun ? "Bootstrap dry-run" : "Bootstrap environment", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var res = await _runtime.BootstrapExecutor.BootstrapEnvironmentAsync(ws, target, mode, BootstrapResume, CreateLiveSink(), ct).ConfigureAwait(true);
            return res.Run.Summary ?? (res.Succeeded ? "Bootstrap finished." : "Bootstrap failed.");
        }, confirm: !dryRun, confirmDetails: $"Bootstrap environment {env.Name} on server '{env.ServerId}'?\nSteps: DNS preflight, OS baseline audit, dirs, .env generation, Postgres role/db, network, nginx site, initial deploy, certbot, systemd timers.").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task FleetDeployAsync()
    {
        await RunOperationAsync("Fleet ordered deploy", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var results = await _runtime.FleetExecutor.DeployOrderedAsync(ws, FleetEnvironmentName, FleetTag, ExecutionMode.Execute, CreateLiveSink(), ct).ConfigureAwait(true);
            return $"Fleet deploy '{FleetEnvironmentName}' tag '{FleetTag}': {results.Count(r => r.Succeeded)}/{results.Count} apps succeeded.";
        }, confirm: true, confirmDetails: $"Deploy tag '{FleetTag}' across all apps in environment '{FleetEnvironmentName}' in dependency order?").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task FleetPruneAsync()
    {
        await RunOperationAsync("Fleet image prune", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var results = await _runtime.FleetExecutor.PruneAllServersAsync(ws, ct).ConfigureAwait(true);
            return $"Pruned unused Docker images on {results.Values.Count(v => v.Succeeded)}/{results.Count} server(s).";
        }, confirm: true, confirmDetails: "Run 'docker image prune -f' on every server in the workspace?").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task SafeRebootAsync()
    {
        var srv = SelectedServer;
        if (srv is null)
        {
            StatusMessage = "Select a server first.";
            return;
        }

        await RunOperationAsync("Safe server reboot", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindServer(srv.Id) ?? srv;
            var res = await _runtime.FleetExecutor.SafeServerRebootAsync(ws, target, ExecutionMode.Execute, CreateLiveSink(), ct).ConfigureAwait(true);
            return res.Run.Summary ?? (res.Succeeded ? "Server rebooted and healthy." : "Safe reboot failed.");
        }, confirm: true, confirmDetails: $"Stop all stacks on '{srv.Id}', reboot server '{srv.Host}', wait for SSH to return, and restart stacks in dependency order?").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ReloadVaultMetadataAsync()
    {
        await RunOperationAsync("Reload vault metadata", async ct =>
        {
            await _runtime.Vault.PopulateRedactorAsync(_runtime.Redactor, ct).ConfigureAwait(true);
            await RefreshSecretsAsync().ConfigureAwait(true);
            return $"Loaded {Secrets.Count} secret metadata item(s).";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private void GenerateSecretValue()
    {
        NewSecretValue = SecretGenerator.Generate(36, SecretCharset.Alphanumeric);
        StatusMessage = "Generated a fresh CSPRNG secret value in memory.";
    }

    [RelayCommand]
    private async Task SaveSecretAsync()
    {
        if (!IsVaultUnlocked)
        {
            StatusMessage = "Unlock the vault first.";
            return;
        }

        if (string.IsNullOrWhiteSpace(NewSecretId))
        {
            StatusMessage = "Secret ID is required.";
            return;
        }

        var secretId = NewSecretId.Trim();
        var enteredValue = NewSecretValue ?? string.Empty;

        await RunOperationAsync("Save secret", async ct =>
        {
            var existingValue = await _runtime.Vault.GetSecretAsync(secretId, false, ct).ConfigureAwait(true);
            var isUpdate = existingValue is not null;
            var valueToStore = !string.IsNullOrEmpty(enteredValue) ? enteredValue : existingValue;
            if (string.IsNullOrEmpty(valueToStore))
            {
                return $"Secret value is required for new secret '{secretId}'.";
            }

            DateTimeOffset? expires = null;
            if (int.TryParse(NewSecretExpiresDays, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) && days > 0)
            {
                expires = DateTimeOffset.UtcNow.AddDays(days);
            }

            var metas = await _runtime.Vault.ListMetadataAsync(ct).ConfigureAwait(true);
            var existingMeta = metas.FirstOrDefault(m => string.Equals(m.Id, secretId, StringComparison.OrdinalIgnoreCase));
            var meta = new SecretMetadata
            {
                Id = secretId,
                Scope = existingMeta?.Scope ?? "global",
                Description = string.IsNullOrWhiteSpace(NewSecretDescription) ? null : NewSecretDescription.Trim(),
                ExpiresAtUtc = expires
            };
            var note = string.IsNullOrEmpty(enteredValue)
                ? "metadata updated from UI"
                : (isUpdate ? "value updated from UI" : "saved from UI");
            await _runtime.Vault.SetSecretAsync(secretId, valueToStore, meta, note, ct).ConfigureAwait(true);
            _runtime.Redactor.RegisterSecret(secretId, valueToStore);
            NewSecretValue = string.Empty;
            RevealedSecretValue = string.Empty;
            await RefreshSecretsAsync().ConfigureAwait(true);
            return isUpdate
                ? $"Updated secret '{secretId}' (masked; version {(existingMeta?.Versions.Count ?? 0) + 1} recorded)."
                : $"Stored secret '{secretId}' (masked in UI/logs; reveal requires confirmation and is audited).";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private void LoadSelectedSecretIntoForm()
    {
        var sel = SelectedSecret;
        if (sel is null)
        {
            StatusMessage = "Select a secret first.";
            return;
        }

        NewSecretId = sel.Id;
        NewSecretDescription = sel.Description ?? string.Empty;
        NewSecretExpiresDays = sel.ExpiresAtUtc.HasValue
            ? Math.Max(0, (int)Math.Ceiling((sel.ExpiresAtUtc.Value - DateTimeOffset.UtcNow).TotalDays)).ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        NewSecretValue = string.Empty;
        StatusMessage = $"Loaded '{sel.Id}' into the form. Enter a new value (or change description/expiry) and click Save Secret.";
    }

    [RelayCommand]
    private async Task EditSelectedSecretValueAsync()
    {
        var sel = SelectedSecret;
        if (sel is null)
        {
            StatusMessage = "Select a secret first.";
            return;
        }

        if (!IsVaultUnlocked)
        {
            StatusMessage = "Unlock the vault first.";
            return;
        }

        var newValue = DialogService.PromptInput("Edit Secret Value", $"Enter new value for '{sel.Id}':", string.Empty, isPassword: true);
        if (string.IsNullOrEmpty(newValue))
        {
            StatusMessage = newValue is null ? "Edit cancelled." : "Empty secret value ignored.";
            return;
        }

        await RunOperationAsync("Update secret value", async ct =>
        {
            var meta = new SecretMetadata
            {
                Id = sel.Id,
                Scope = sel.Scope,
                Description = sel.Description,
                ExpiresAtUtc = sel.ExpiresAtUtc
            };
            await _runtime.Vault.SetSecretAsync(sel.Id, newValue, meta, "value updated from UI", ct).ConfigureAwait(true);
            _runtime.Redactor.RegisterSecret(sel.Id, newValue);
            RevealedSecretValue = string.Empty;
            await RefreshSecretsAsync().ConfigureAwait(true);
            return $"Updated value for secret '{sel.Id}' (masked; new version recorded).";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task EditSelectedSecretExpiryAsync()
    {
        var sel = SelectedSecret;
        if (sel is null)
        {
            StatusMessage = "Select a secret first.";
            return;
        }

        if (!IsVaultUnlocked)
        {
            StatusMessage = "Unlock the vault first.";
            return;
        }

        var currentDays = sel.ExpiresAtUtc.HasValue
            ? Math.Max(0, (int)Math.Ceiling((sel.ExpiresAtUtc.Value - DateTimeOffset.UtcNow).TotalDays)).ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        var input = DialogService.PromptInput("Edit Secret Expiry", "Expires in days from now (leave blank = never):", currentDays, isPassword: false);
        if (input is null)
        {
            return;
        }

        DateTimeOffset? expires = null;
        if (!string.IsNullOrWhiteSpace(input))
        {
            if (!int.TryParse(input.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) || days <= 0)
            {
                StatusMessage = "Enter a positive number of days or leave blank.";
                return;
            }

            expires = DateTimeOffset.UtcNow.AddDays(days);
        }

        await RunOperationAsync("Update secret expiry", async ct =>
        {
            var existingValue = await _runtime.Vault.GetSecretAsync(sel.Id, false, ct).ConfigureAwait(true);
            if (existingValue is null)
            {
                return $"Secret '{sel.Id}' not found in vault.";
            }

            var meta = new SecretMetadata
            {
                Id = sel.Id,
                Scope = sel.Scope,
                Description = sel.Description,
                ExpiresAtUtc = expires
            };
            await _runtime.Vault.SetSecretAsync(sel.Id, existingValue, meta, "expiry updated from UI", ct).ConfigureAwait(true);
            await RefreshSecretsAsync().ConfigureAwait(true);
            return expires.HasValue ? $"Secret '{sel.Id}' expires {expires.Value:yyyy-MM-dd}." : $"Secret '{sel.Id}' expiry cleared.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RevealSelectedSecretAsync()
    {
        var sel = SelectedSecret;
        if (sel is null || !IsVaultUnlocked)
        {
            StatusMessage = "Select a secret (vault unlocked) first.";
            return;
        }

        var approved = DialogService.ConfirmDestructive("Reveal secret", $"Reveal plaintext value for '{sel.Id}'?\nThis action will be recorded in the local audit trail.");
        if (!approved)
        {
            return;
        }

        await RunOperationAsync("Reveal secret", async ct =>
        {
            var value = await _runtime.Vault.GetSecretAsync(sel.Id, recordRevealAudit: true, ct).ConfigureAwait(true);
            RevealedSecretValue = value ?? "(missing)";
            return $"Revealed '{sel.Id}' (audit entry written).";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DeleteSelectedSecretAsync()
    {
        var sel = SelectedSecret;
        if (sel is null || !IsVaultUnlocked)
        {
            StatusMessage = "Select a secret (vault unlocked) first.";
            return;
        }

        await RunOperationAsync("Delete secret", async ct =>
        {
            var removed = await _runtime.Vault.DeleteSecretAsync(sel.Id, ct).ConfigureAwait(true);
            RevealedSecretValue = string.Empty;
            await RefreshSecretsAsync().ConfigureAwait(true);
            return removed ? $"Deleted secret '{sel.Id}'." : $"Secret '{sel.Id}' not found.";
        }, confirm: true, confirmDetails: $"Permanently delete secret '{sel.Id}' from the encrypted local vault?").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RotateSecretDryRunAsync()
    {
        await RotateSecretInternalAsync(true).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RotateSecretExecuteAsync()
    {
        await RotateSecretInternalAsync(false).ConfigureAwait(true);
    }

    private async Task RotateSecretInternalAsync(bool dryRun)
    {
        var env = SelectedEnvironment;
        var sel = SelectedSecret;
        if (env is null || string.IsNullOrWhiteSpace(RotateEnvVarKey))
        {
            StatusMessage = "Select an environment, a secret, and enter the env var key to rotate.";
            return;
        }

        var secretId = sel?.Id ?? NewSecretId?.Trim();
        if (string.IsNullOrWhiteSpace(secretId))
        {
            StatusMessage = "Select a secret to rotate.";
            return;
        }

        var mode = dryRun ? ExecutionMode.DryRun : ExecutionMode.Execute;
        await RunOperationAsync(dryRun ? "Secret rotation dry-run" : "Secret rotation", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var res = await _runtime.SecretLifecycle.RotateSecretAsync(
                ws,
                target,
                secretId,
                RotateEnvVarKey.Trim(),
                string.IsNullOrWhiteSpace(RotatePostgresRole) ? null : RotatePostgresRole.Trim(),
                mode,
                CreateLiveSink(),
                ct).ConfigureAwait(true);
            await RefreshSecretsAsync().ConfigureAwait(true);
            return res.Run.Summary ?? (res.Succeeded ? "Secret rotation completed." : "Secret rotation failed.");
        }, confirm: !dryRun, confirmDetails: $"Rotate secret '{secretId}': update remote .env key '{RotateEnvVarKey}' on {env.Name}{(string.IsNullOrWhiteSpace(RotatePostgresRole) ? string.Empty : " + Postgres role '" + RotatePostgresRole.Trim() + "'")}, then restart & verify health?").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ChangeMasterPasswordAsync()
    {
        if (!IsVaultUnlocked)
        {
            StatusMessage = "Unlock the vault first.";
            return;
        }

        var current = DialogService.PromptInput("Change Master Password", "Current master password (leave blank if DPAPI-only):", string.Empty, isPassword: true);
        if (current is null)
        {
            return;
        }

        var next = DialogService.PromptInput("Change Master Password", "New master password (leave blank to revert to DPAPI-only):", string.Empty, isPassword: true);
        if (next is null)
        {
            return;
        }

        await RunOperationAsync("Change master password", async ct =>
        {
            await _runtime.Vault.ChangeMasterPasswordAsync(current, next, ct).ConfigureAwait(true);
            RefreshVaultModeText();
            return string.IsNullOrEmpty(next)
                ? "Vault switched to DPAPI-only mode."
                : "Master password updated (PBKDF2-SHA512 + AES-256-GCM wrapping key replaced).";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ExportBundleAsync()
    {
        if (!IsVaultUnlocked)
        {
            StatusMessage = "Unlock the vault first.";
            return;
        }

        var path = string.IsNullOrWhiteSpace(BundlePath)
            ? DialogService.PickSaveFile("Localee encrypted bundle (*.localee-bundle)|*.localee-bundle", $"localee-export-{DateTimeOffset.UtcNow:yyyyMMdd}.localee-bundle")
            : BundlePath.Trim();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var pass = BundlePassphrase;
        if (string.IsNullOrWhiteSpace(pass))
        {
            pass = DialogService.PromptInput("Export Encrypted Bundle", "Enter export passphrase:", string.Empty, isPassword: true);
            if (string.IsNullOrWhiteSpace(pass))
            {
                return;
            }
        }

        await RunOperationAsync("Export encrypted workspace bundle", async ct =>
        {
            await _runtime.Portability.ExportEncryptedBundleAsync(path, pass, ct).ConfigureAwait(true);
            BundlePassphrase = string.Empty;
            return $"Encrypted bundle exported to {path}.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ImportBundleAsync()
    {
        if (!IsVaultUnlocked)
        {
            StatusMessage = "Unlock the vault first.";
            return;
        }

        var path = string.IsNullOrWhiteSpace(BundlePath)
            ? DialogService.PickOpenFile("Localee encrypted bundle (*.localee-bundle)|*.localee-bundle|All files (*.*)|*.*")
            : BundlePath.Trim();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var pass = BundlePassphrase;
        if (string.IsNullOrWhiteSpace(pass))
        {
            pass = DialogService.PromptInput("Import Encrypted Bundle", "Enter bundle passphrase:", string.Empty, isPassword: true);
            if (string.IsNullOrWhiteSpace(pass))
            {
                return;
            }
        }

        await RunOperationAsync("Import encrypted workspace bundle", async ct =>
        {
            await _runtime.Portability.ImportEncryptedBundleAsync(path, pass, overwriteExisting: false, ct).ConfigureAwait(true);
            BundlePassphrase = string.Empty;
            await RefreshAllDataAsync().ConfigureAwait(true);
            return $"Imported workspace & secrets from {path}.";
        }, confirm: true, confirmDetails: $"Import bundle '{path}'? Existing workspace items are merged (not overwritten).").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RunSelfBackupAsync()
    {
        if (!IsVaultUnlocked)
        {
            StatusMessage = "Unlock the vault first.";
            return;
        }

        var pass = SelfBackupPassphraseInput;
        if (string.IsNullOrWhiteSpace(pass))
        {
            pass = BundlePassphrase;
        }

        if (string.IsNullOrWhiteSpace(pass))
        {
            pass = DialogService.PromptInput("Localee Self-Backup", "Enter encryption passphrase for the self-backup bundle:", string.Empty, isPassword: true);
            if (string.IsNullOrWhiteSpace(pass))
            {
                return;
            }
        }

        await RunOperationAsync("Localee self-backup", async ct =>
        {
            var file = await _runtime.SelfBackup.RunSelfBackupAsync(pass, ct).ConfigureAwait(true);
            SelfBackupPassphraseInput = string.Empty;
            BundlePassphrase = string.Empty;
            return $"Encrypted self-backup saved to {file}.";
        }).ConfigureAwait(true);
    }

    public async Task ScheduledHealthTickAsync()
    {
        await CollectMetricsAsync().ConfigureAwait(true);
    }

    public async Task ScheduledCertTickAsync()
    {
        await ScanCertificatesAsync().ConfigureAwait(true);
    }

    public async Task ScheduledDriftTickAsync()
    {
        await CheckAllDriftAsync().ConfigureAwait(true);
    }
}
