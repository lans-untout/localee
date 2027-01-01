using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Localee.App.Services;
using Localee.Core.Abstractions;
using Localee.Core.Diff;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;
using Localee.Core.Shell;

namespace Localee.App.ViewModels;

public sealed partial class EnvVarRow : ObservableObject
{
    [ObservableProperty]
    private string _key = string.Empty;

    [ObservableProperty]
    private string _value = string.Empty;

    [ObservableProperty]
    private bool _isSecretRef;

    partial void OnValueChanged(string value)
    {
        IsSecretRef = SecretReferences.ExtractAllIds(value).Count > 0;
    }
}

public sealed partial class MainViewModel
{
    private static readonly string[] SensitiveKeyMarkers = ["SECRET", "PASSWORD", "PASSWD", "TOKEN", "API_KEY", "APIKEY", "ACCESS_KEY", "PRIVATE_KEY", "JWT_KEY", "ENCRYPTION_KEY", "VAULT_KEY", "_KEY", "AUTHORIZATION"];

    private CancellationTokenSource _envPullCts;

    [ObservableProperty]
    private string _envDeployPathInput = string.Empty;

    [ObservableProperty]
    private string _envComposeProjectInput = string.Empty;

    [ObservableProperty]
    private string _envComposeFileInput = string.Empty;

    [ObservableProperty]
    private string _envEnvFileInput = string.Empty;

    [ObservableProperty]
    private string _envDomainsInput = string.Empty;

    [ObservableProperty]
    private string _envHealthUrlsInput = string.Empty;

    [ObservableProperty]
    private string _envNginxUpstreamInput = string.Empty;

    [ObservableProperty]
    private string _envDockerNetworkInput = string.Empty;

    [ObservableProperty]
    private string _envGhcrSecretRefInput = string.Empty;

    [ObservableProperty]
    private string _envGitHubSecretRefInput = string.Empty;

    [ObservableProperty]
    private string _envDatabasesInput = string.Empty;

    [ObservableProperty]
    private string _envStatusSummary = "No environment selected.";

    [ObservableProperty]
    private string _envHealthSummary = "No health checks run yet.";

    [ObservableProperty]
    private string _envRenderedPreview = string.Empty;

    [ObservableProperty]
    private string _envPushDiffText = string.Empty;

    [ObservableProperty]
    private string _envParamsSourceStatus = "Environment variables load from workspace templates; remote .env is auto-pulled over SSH when reachable.";

    [ObservableProperty]
    private EnvVarRow _selectedEnvVarRow;

    [ObservableProperty]
    private string _newEnvVarKey = string.Empty;

    [ObservableProperty]
    private string _newEnvVarValue = string.Empty;

    [ObservableProperty]
    private bool _restartAfterEnvPush = true;

    [ObservableProperty]
    private RunRecord _selectedEnvRun;

    [ObservableProperty]
    private string _logFilterText = string.Empty;

    public ObservableCollection<EnvVarRow> EnvVarRows { get; } = [];
    public ObservableCollection<HttpProbeResult> EnvHealthProbes { get; } = [];
    public ObservableCollection<CertStatus> EnvCertificates { get; } = [];
    public ObservableCollection<RunRecord> EnvRuns { get; } = [];
    public ObservableCollection<AuditEntry> EnvAuditEntries { get; } = [];
    public ObservableCollection<RunEvent> EnvRunEvents { get; } = [];

    partial void OnLogFilterTextChanged(string value)
    {
        RebuildLiveLog();
    }

    [RelayCommand]
    private void ClearLogFilter()
    {
        LogFilterText = string.Empty;
    }

    partial void OnSelectedEnvRunChanged(RunRecord value)
    {
        _ = LoadSelectedRunEventsSafeAsync(value);
    }

    private async Task LoadSelectedRunEventsSafeAsync(RunRecord value)
    {
        EnvRunEvents.Clear();
        if (value is null)
        {
            return;
        }

        try
        {
            var events = await _runtime.RunStore.ReadRunEventsAsync(value.RunId).ConfigureAwait(true);
            foreach (var ev in events)
            {
                EnvRunEvents.Add(ev);
            }
        }
        catch (Exception ex)
        {
            AppendLog("Run events load failed: " + _runtime.Redactor.Redact(ex.Message));
        }
    }

    private void LoadEnvironmentIntoParameterForms(EnvironmentDefinition env)
    {
        if (env is null)
        {
            EnvStatusSummary = "No environment selected.";
            EnvVarRows.Clear();
            EnvRenderedPreview = string.Empty;
            EnvPushDiffText = string.Empty;
            EnvParamsSourceStatus = "No environment selected.";
            return;
        }

        EnvDeployPathInput = env.DeployPath ?? string.Empty;
        EnvComposeProjectInput = env.ComposeProject ?? string.Empty;
        EnvComposeFileInput = env.ComposeFile ?? string.Empty;
        EnvEnvFileInput = env.EnvFile ?? string.Empty;
        EnvDomainsInput = string.Join(", ", env.Domains);
        EnvHealthUrlsInput = string.Join(", ", env.HealthUrls);
        EnvNginxUpstreamInput = env.NginxUpstream ?? string.Empty;
        EnvDockerNetworkInput = env.Settings.DockerNetwork ?? string.Empty;
        EnvGhcrSecretRefInput = env.GhcrTokenSecretRef ?? string.Empty;
        EnvGitHubSecretRefInput = env.GitHubTokenSecretRef ?? string.Empty;
        EnvDatabasesInput = string.Join(", ", env.BackupPolicy.Databases);

        EnvVarRows.Clear();
        foreach (var kv in env.Settings.EnvVars)
        {
            EnvVarRows.Add(new EnvVarRow
            {
                Key = kv.Key,
                Value = kv.Value,
                IsSecretRef = SecretReferences.ExtractAllIds(kv.Value).Count > 0
            });
        }

        EnvRenderedPreview = string.Empty;
        EnvPushDiffText = string.Empty;
        EnvParamsSourceStatus = $"Source: workspace template ({EnvVarRows.Count} var(s)). Pulling {env.EnvFile} from server…";
        RefreshEnvScopedCollections();
        RebuildEnvSummary();
    }

    private void RefreshEnvScopedCollections()
    {
        var env = SelectedEnvironment;
        EnvCertificates.Clear();
        EnvRuns.Clear();
        EnvAuditEntries.Clear();

        if (env is null)
        {
            return;
        }

        foreach (var c in Certificates)
        {
            if (string.Equals(c.EnvironmentId, env.Id, StringComparison.OrdinalIgnoreCase))
            {
                EnvCertificates.Add(c);
            }
        }

        foreach (var r in RecentRuns)
        {
            if (string.Equals(r.EnvironmentId, env.Id, StringComparison.OrdinalIgnoreCase))
            {
                EnvRuns.Add(r);
            }
        }

        foreach (var a in AuditEntries)
        {
            if (string.Equals(a.EnvironmentId, env.Id, StringComparison.OrdinalIgnoreCase))
            {
                EnvAuditEntries.Add(a);
            }
        }

        RebuildEnvSummary();
    }

    private void RebuildEnvSummary()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            EnvStatusSummary = "No environment selected.";
            return;
        }

        var driftText = _lastDriftByEnv.TryGetValue(env.Id, out var drift)
            ? (drift.HasDrift ? $"Drift: {drift.Items.Count} item(s)" : "Drift: clean")
            : "Drift: not scanned";
        var certText = EnvCertificates.Count > 0
            ? $"Certs: min {EnvCertificates.Min(c => c.DaysLeft)}d ({EnvCertificates.Count} domain(s))"
            : "Certs: not scanned";
        var backupText = _lastBackupByEnv.TryGetValue(env.Id, out var backup)
            ? $"Last backup: {backup.Kind} {backup.CreatedAtUtc:yyyy-MM-dd HH:mm} UTC"
            : "Backup: not listed yet";
        var containerText = Containers.Count > 0
            ? $"Containers: {Containers.Count} ({Containers.Count(c => string.Equals(c.State, "running", StringComparison.OrdinalIgnoreCase))} running, {Containers.Count(c => c.IsExit137 || string.Equals(c.Health, "unhealthy", StringComparison.OrdinalIgnoreCase))} attention)"
            : "Containers: not refreshed";

        EnvStatusSummary =
            $"Server {env.ServerId} Â· Release {(env.CurrentRelease?.Tag ?? "(none)")} Â· Maintenance {(env.Maintenance.Enabled ? "ON" : "off")} Â· {driftText} Â· {certText} Â· {backupText} Â· {containerText}";
    }

    [RelayCommand]
    private async Task RefreshEnvStatusAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("Environment status & health", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var srv = ws.FindServer(target.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);

            var statuses = await _runtime.ComposeExecutor.GetStatusAsync(session, target, ct).ConfigureAwait(true);
            Containers.Clear();
            foreach (var s in statuses)
            {
                Containers.Add(s);
            }

            var stats = await _runtime.ComposeExecutor.GetStatsAsync(session, target, ct).ConfigureAwait(true);
            ContainerStatsList.Clear();
            foreach (var st in stats)
            {
                ContainerStatsList.Add(st);
            }

            ServerMetrics.Clear();
            var metrics = await _runtime.ServerAuditExecutor.CollectMetricsAsync(session, srv, ct).ConfigureAwait(true);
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

            await ProbeEnvHealthUrlsAsync(target, ct).ConfigureAwait(true);
            RebuildEnvSummary();
            return $"Environment {target.Name}: {statuses.Count} container(s), {EnvHealthProbes.Count(p => p.Success)}/{EnvHealthProbes.Count} health URL(s) OK.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ProbeHealthUrlsAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("Health URL probes", async ct =>
        {
            await ProbeEnvHealthUrlsAsync(env, ct).ConfigureAwait(true);
            return $"Health probes: {EnvHealthProbes.Count(p => p.Success)}/{EnvHealthProbes.Count} OK.";
        }).ConfigureAwait(true);
    }

    private async Task ProbeEnvHealthUrlsAsync(EnvironmentDefinition env, CancellationToken ct)
    {
        EnvHealthProbes.Clear();
        var list = await ProbeHealthChecksAsync(env, ct).ConfigureAwait(true);
        foreach (var res in list)
        {
            EnvHealthProbes.Add(res);
            AppendLog($"[HEALTH] {res.Url} -> HTTP {res.StatusCode} ({res.LatencyMs} ms) {(res.Success ? "OK" : "FAIL " + res.Error)}");
        }

        EnvHealthSummary = EnvHealthProbes.Count == 0
            ? "No HealthUrls or SmokeChecks configured for this environment."
            : $"{EnvHealthProbes.Count(p => p.Success)}/{EnvHealthProbes.Count} endpoint(s) healthy.";
    }

    private async Task<List<HttpProbeResult>> ProbeHealthChecksAsync(EnvironmentDefinition env, CancellationToken ct)
    {
        var results = new List<HttpProbeResult>();
        var checks = env.SmokeChecks
            .Select(s => new SmokeCheckDefinition { Url = s.Url, ExpectedStatus = s.ExpectedStatus, ExpectedBodyContains = s.ExpectedBodyContains, TimeoutSeconds = s.TimeoutSeconds })
            .ToList();
        foreach (var url in env.HealthUrls)
        {
            if (!checks.Any(c => string.Equals(c.Url, url, StringComparison.OrdinalIgnoreCase)))
            {
                checks.Add(new SmokeCheckDefinition { Url = url, ExpectedStatus = 200 });
            }
        }

        foreach (var check in checks)
        {
            var res = await _runtime.HttpProbe.ProbeAsync(check.Url, check.ExpectedStatus, check.ExpectedBodyContains, TimeSpan.FromSeconds(check.TimeoutSeconds), ct).ConfigureAwait(true);
            results.Add(res);
        }

        return results;
    }

    [RelayCommand]
    private async Task AddEnvVarAsync()
    {
        var key = NewEnvVarKey?.Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            StatusMessage = "Enter a variable name first.";
            return;
        }

        if (EnvVarRows.Any(r => string.Equals(r.Key, key, StringComparison.Ordinal)))
        {
            StatusMessage = $"Variable '{key}' already exists in the list.";
            return;
        }

        EnvVarRows.Add(new EnvVarRow
        {
            Key = key,
            Value = NewEnvVarValue ?? string.Empty,
            IsSecretRef = SecretReferences.ExtractAllIds(NewEnvVarValue).Count > 0
        });
        NewEnvVarKey = string.Empty;
        NewEnvVarValue = string.Empty;
        await Task.CompletedTask.ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task EditSelectedEnvVarSecretAsync()
    {
        var row = SelectedEnvVarRow;
        if (row is null)
        {
            StatusMessage = "Select a parameter row first.";
            return;
        }

        var ids = SecretReferences.ExtractAllIds(row.Value);
        if (ids.Count == 0)
        {
            StatusMessage = $"'{row.Key}' is a literal value — edit it with the Value box or by double-clicking the cell. Only ${{secret:...}} rows edit a vault secret.";
            return;
        }

        if (!IsVaultUnlocked)
        {
            StatusMessage = "Unlock the vault first.";
            return;
        }

        var env = SelectedEnvironment;
        var secretId = ids[0];
        var newValue = DialogService.PromptInput("Edit Vault Secret", $"Enter new value for vault secret '{secretId}' (used by {row.Key}):", string.Empty, isPassword: true);
        if (string.IsNullOrEmpty(newValue))
        {
            StatusMessage = newValue is null ? "Edit cancelled." : "Empty secret value ignored.";
            return;
        }

        await RunOperationAsync("Update vault secret", async ct =>
        {
            var metas = await _runtime.Vault.ListMetadataAsync(ct).ConfigureAwait(true);
            var existingMeta = metas.FirstOrDefault(m => string.Equals(m.Id, secretId, StringComparison.OrdinalIgnoreCase));
            var meta = new SecretMetadata
            {
                Id = secretId,
                Scope = existingMeta?.Scope ?? (env is not null ? $"env:{env.Id}" : "global"),
                Description = existingMeta?.Description,
                ExpiresAtUtc = existingMeta?.ExpiresAtUtc
            };
            await _runtime.Vault.SetSecretAsync(secretId, newValue, meta, "updated from Parameters", ct).ConfigureAwait(true);
            _runtime.Redactor.RegisterSecret(secretId, newValue);
            await RefreshSecretsAsync().ConfigureAwait(true);
            return $"Updated vault secret '{secretId}' (masked).";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task StoreSecretForNewEnvVarAsync()
    {
        var env = SelectedEnvironment;
        var key = NewEnvVarKey?.Trim();
        if (env is null || string.IsNullOrWhiteSpace(key))
        {
            StatusMessage = "Select an environment and enter a variable name first.";
            return;
        }

        if (!IsVaultUnlocked)
        {
            StatusMessage = "Unlock the vault first to generate and store a secret.";
            return;
        }

        await RunOperationAsync("Generate & store secret for parameter", async ct =>
        {
            var secretId = $"{env.AppId}/{env.Name}/{key}";
            var value = SecretGenerator.Generate(36, SecretCharset.Alphanumeric);
            await _runtime.Vault.SetSecretAsync(secretId, value, new SecretMetadata { Id = secretId, Scope = $"env:{env.Id}", Description = $"Generated for {env.Name} {key}" }, "generated from Parameters", ct).ConfigureAwait(true);
            _runtime.Redactor.RegisterSecret(secretId, value);
            NewEnvVarValue = SecretReferences.Format(secretId);
            await RefreshSecretsAsync().ConfigureAwait(true);
            return $"Generated CSPRNG secret '{secretId}' in vault; parameter reference set to {NewEnvVarValue}.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private void RemoveSelectedEnvVar()
    {
        var row = SelectedEnvVarRow;
        if (row is null)
        {
            StatusMessage = "Select a variable row to remove.";
            return;
        }

        EnvVarRows.Remove(row);
        SelectedEnvVarRow = null;
        StatusMessage = $"Removed parameter '{row.Key}' from the local list. Save or push to persist.";
    }

    [RelayCommand]
    private async Task PullEnvVarsFromServerAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        if (!IsVaultUnlocked)
        {
            StatusMessage = "Unlock the vault first to import secrets from the remote .env.";
            return;
        }

        await RunOperationAsync("Pull .env from server", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var envFilePath = ResolveEnvFilePath(env);

            if (!await session.FileExistsAsync(envFilePath, ct).ConfigureAwait(true))
            {
                return $"Remote file {envFilePath} does not exist yet. Use Push to Server to create it.";
            }

            var summary = await PullRemoteEnvCoreAsync(env, ws, session, envFilePath, ct).ConfigureAwait(true);
            await RefreshSecretsAsync().ConfigureAwait(true);
            return summary;
        }).ConfigureAwait(true);
    }

    private async Task ImportAllLocalRepoEnvsAsync()
    {
        if (!IsVaultUnlocked)
        {
            return;
        }

        try
        {
            var ct = CancellationToken.None;
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var importedById = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var env in ws.Environments)
            {
                var app = ws.FindApp(env.AppId);
                if (app is null)
                {
                    continue;
                }

                var localFile = FindLocalEnvFile(env, app);
                if (localFile is null)
                {
                    continue;
                }

                var info = new FileInfo(localFile);
                if (!info.Exists || info.Length == 0)
                {
                    continue;
                }

                var content = await File.ReadAllTextAsync(localFile, ct).ConfigureAwait(true);
                if (string.IsNullOrWhiteSpace(content))
                {
                    continue;
                }

                await ApplyEnvContentAsync(env, ws, content, $"local {localFile}", ct, updateUi: false).ConfigureAwait(true);
                importedById[env.Id] = new Dictionary<string, string>(env.Settings.EnvVars, StringComparer.Ordinal);
            }

            if (importedById.Count == 0)
            {
                return;
            }

            await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, ct).ConfigureAwait(true);
            foreach (var env in Environments)
            {
                if (importedById.TryGetValue(env.Id, out var map))
                {
                    env.Settings.EnvVars = new Dictionary<string, string>(map, StringComparer.Ordinal);
                }
            }

            if (SelectedEnvironment is not null && importedById.ContainsKey(SelectedEnvironment.Id))
            {
                LoadEnvironmentIntoParameterForms(SelectedEnvironment);
            }

            await RefreshSecretsAsync().ConfigureAwait(true);
            AppendLog($"[PARAMS] Imported local repo .env files for {importedById.Count} environment(s) into workspace + vault.");
        }
        catch (Exception ex)
        {
            AppendLog("[PARAMS] Local repo env import skipped: " + _runtime.Redactor.Redact(ex.Message));
        }
    }

    private async Task AutoPullEnvFromServerAsync(EnvironmentDefinition env)
    {
        if (env is null || !IsVaultUnlocked)
        {
            return;
        }

        try
        {
            _envPullCts?.Cancel();
            _envPullCts?.Dispose();
            _envPullCts = new CancellationTokenSource();
            var ct = _envPullCts.Token;

            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);

            // 1. Local repo .env fallback first (instant, works offline)
            await TryLoadLocalRepoEnvAsync(env, ws, ct).ConfigureAwait(true);

            // 2. Remote .env over SSH (authoritative; overrides local when reachable)
            var srv = ws.FindServer(env.ServerId);
            if (srv is null)
            {
                return;
            }

            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var envFilePath = ResolveEnvFilePath(env);
            if (!await session.FileExistsAsync(envFilePath, ct).ConfigureAwait(true))
            {
                AppendLog($"[PARAMS] Remote {envFilePath} not found for {env.Name}; keeping current parameters.");
                EnvParamsSourceStatus = $"Remote {envFilePath} not found. {EnvParamsSourceStatus}";
                return;
            }

            var summary = await PullRemoteEnvCoreAsync(env, ws, session, envFilePath, ct).ConfigureAwait(true);
            if (!string.Equals(SelectedEnvironment?.Id, env.Id, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            AppendLog($"[PARAMS] Auto-loaded remote {envFilePath}: {summary}");
            await RefreshSecretsAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Superseded by another environment selection
        }
        catch (HostKeyUnpinnedException ex)
        {
            EnvParamsSourceStatus = $"Remote .env not loaded: SSH host key for {ex.Host} is not pinned. Pin it in Operations → Inventory & Templates → Test SSH & Pin Host Key. {EnvParamsSourceStatus}";
            AppendLog($"[PARAMS] Auto-load remote .env for {env.Name} skipped: {ex.Message}");
        }
        catch (Exception ex)
        {
            var safe = _runtime.Redactor.Redact(ex.Message);
            EnvParamsSourceStatus = $"Remote .env not loaded ({safe}). {EnvParamsSourceStatus}";
            AppendLog($"[PARAMS] Auto-load .env for {env.Name} skipped: {safe}");
        }
    }

    private async Task TryLoadLocalRepoEnvAsync(EnvironmentDefinition env, Workspace ws, CancellationToken ct)
    {
        if (SelectedApp is null || string.IsNullOrWhiteSpace(SelectedApp.LocalRepoPath))
        {
            return;
        }

        var localFile = FindLocalEnvFile(env, SelectedApp);
        if (localFile is null)
        {
            return;
        }

        var info = new FileInfo(localFile);
        if (!info.Exists || info.Length == 0)
        {
            return;
        }

        var content = await File.ReadAllTextAsync(localFile, ct).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        var summary = await ApplyEnvContentAsync(env, ws, content, $"local {localFile}", ct).ConfigureAwait(true);
        AppendLog($"[PARAMS] Loaded local env {localFile}: {summary}");
        await RefreshSecretsAsync().ConfigureAwait(true);
    }

    private static string FindLocalEnvFile(EnvironmentDefinition env, AppDefinition app)
    {
        if (string.IsNullOrWhiteSpace(app.LocalRepoPath) || !Directory.Exists(app.LocalRepoPath))
        {
            return null;
        }

        var repo = app.LocalRepoPath;
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(env.EnvFile) && !env.EnvFile.Contains("..", StringComparison.Ordinal) && !env.EnvFile.StartsWith('/'))
        {
            candidates.Add(Path.Combine(repo, env.EnvFile.Replace('/', Path.DirectorySeparatorChar)));
        }

        var byName = ".env." + env.Name;
        candidates.Add(Path.Combine(repo, byName));
        candidates.Add(Path.Combine(repo, "src", "infra", byName));
        candidates.Add(Path.Combine(repo, "infra", "docker", byName));
        candidates.Add(Path.Combine(repo, "infra", "compose", byName));
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private async Task<string> PullRemoteEnvCoreAsync(
        EnvironmentDefinition env,
        Workspace ws,
        ISshSession session,
        string envFilePath,
        CancellationToken ct)
    {
        var content = await _runtime.ConfigManager.ReadRemoteFileAsync(session, envFilePath, ct).ConfigureAwait(true);
        return await ApplyEnvContentAsync(env, ws, content, $"remote {envFilePath}", ct).ConfigureAwait(true);
    }

    private async Task<string> ApplyEnvContentAsync(
        EnvironmentDefinition env,
        Workspace ws,
        string content,
        string sourceLabel,
        CancellationToken ct,
        bool updateUi = true)
    {
        var doc = DotEnvDocument.Parse(content);
        var pairs = doc.ToDictionary();
        var rows = new List<EnvVarRow>();
        var imported = 0;
        var reused = 0;
        var literals = 0;

        // Pre-register sensitive values so non-sensitive literals sharing a weak secret value
        // (e.g. POSTGRES_USER=foo alongside POSTGRES_PASSWORD=foo) are also stored as refs.
        var sensitiveKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in pairs)
        {
            var raw = kv.Value ?? string.Empty;
            if (raw.Length == 0 || SecretReferences.ExtractAllIds(raw).Count > 0)
            {
                continue;
            }

            if (IsSensitiveKey(kv.Key) || IsSensitiveValue(raw))
            {
                sensitiveKeys.Add(kv.Key);
                _runtime.Redactor.RegisterSecret($"{env.AppId}/{env.Name}/{kv.Key}", raw);
            }
        }

        foreach (var kv in pairs)
        {
            var key = kv.Key;
            var raw = kv.Value ?? string.Empty;
            if (SecretReferences.ExtractAllIds(raw).Count > 0)
            {
                rows.Add(new EnvVarRow { Key = key, Value = raw, IsSecretRef = true });
                continue;
            }

            var treatAsSecret = sensitiveKeys.Contains(key) || (raw.Length > 0 && _runtime.Redactor.ContainsAnySecret(raw));
            if (treatAsSecret)
            {
                if (!IsVaultUnlocked)
                {
                    throw new InvalidOperationException("Vault is locked; unlock it to import secrets from " + sourceLabel + ".");
                }

                var secretId = $"{env.AppId}/{env.Name}/{key}";
                var existing = await _runtime.Vault.GetSecretAsync(secretId, false, ct).ConfigureAwait(true);
                if (!string.Equals(existing, raw, StringComparison.Ordinal))
                {
                    await _runtime.Vault.SetSecretAsync(
                        secretId,
                        raw,
                        new SecretMetadata { Id = secretId, Scope = $"env:{env.Id}", Description = $"Imported from {sourceLabel} ({key})" },
                        $"imported from {sourceLabel}",
                        ct).ConfigureAwait(true);
                    imported++;
                }
                else
                {
                    reused++;
                }

                _runtime.Redactor.RegisterSecret(secretId, raw);
                rows.Add(new EnvVarRow { Key = key, Value = SecretReferences.Format(secretId), IsSecretRef = true });
            }
            else
            {
                rows.Add(new EnvVarRow { Key = key, Value = raw, IsSecretRef = false });
                literals++;
            }
        }

        var target = ws.FindEnvironment(env.Id) ?? env;
        target.Settings.EnvVars = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            target.Settings.EnvVars[row.Key] = row.Value;
        }

        if (updateUi)
        {
            EnvVarRows.Clear();
            foreach (var row in rows)
            {
                EnvVarRows.Add(row);
            }

            EnvRenderedPreview = _runtime.Redactor.Redact(content);
            EnvPushDiffText = string.Empty;
            EnvParamsSourceStatus = $"Source: {sourceLabel} — {rows.Count} var(s), {imported + reused} secret ref(s), {literals} literal(s).";
            await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, ct).ConfigureAwait(true);
            if (SelectedEnvironment is not null && string.Equals(SelectedEnvironment.Id, env.Id, StringComparison.OrdinalIgnoreCase))
            {
                SelectedEnvironment.Settings.EnvVars = new Dictionary<string, string>(target.Settings.EnvVars, StringComparer.Ordinal);
            }
        }

        return $"{rows.Count} var(s) ({imported} secret(s) imported to vault, {reused} unchanged, {literals} literal(s)).";
    }

    private static bool IsSensitiveValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (value.Contains("Password=", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("scrypt$", StringComparison.Ordinal) ||
            value.StartsWith("ghp_", StringComparison.Ordinal) ||
            value.StartsWith("github_pat_", StringComparison.Ordinal) ||
            value.StartsWith("sk-", StringComparison.Ordinal))
        {
            return true;
        }

        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0)
        {
            var at = value.IndexOf('@', scheme + 3);
            var colon = value.IndexOf(':', scheme + 3);
            if (at > 0 && colon > 0 && colon < at)
            {
                return true;
            }
        }

        return false;
    }

    [RelayCommand]
    private async Task PreviewEnvPushAsync()
    {
        await ComputeEnvPushPreviewAsync(writeRemote: false).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task PushEnvVarsToServerAsync()
    {
        await ComputeEnvPushPreviewAsync(writeRemote: true).ConfigureAwait(true);
    }

    private async Task ComputeEnvPushPreviewAsync(bool writeRemote)
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        var envFilePath = ResolveEnvFilePath(env);
        var rowsSnapshot = EnvVarRows.ToList();

        await RunOperationAsync(writeRemote ? "Push parameters (.env) to server" : "Preview parameters push", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var srv = ws.FindServer(target.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);

            var resolvedContent = await RenderEnvContentAsync(rowsSnapshot, ct).ConfigureAwait(true);
            var diff = await _runtime.ConfigManager.PreviewUpdateAsync(session, envFilePath, resolvedContent, ct).ConfigureAwait(true);
            EnvRenderedPreview = RedactSensitiveEnvText(resolvedContent);
            EnvPushDiffText = diff.HasChanges ? RedactSensitiveEnvText(diff.UnifiedDiff) : "(no changes)";

            if (!writeRemote)
            {
                return diff.HasChanges
                    ? $"Diff ready for {envFilePath} ({diff.OldHashSha256[..15]} -> {diff.NewHashSha256[..15]}). Review EnvPushDiffText then click Push to Server."
                    : "No changes between local parameters and remote .env.";
            }

            if (!diff.HasChanges)
            {
                await SaveEnvRowsIntoModelAsync(ws, target, rowsSnapshot, ct).ConfigureAwait(true);
                await RefreshAllDataAsync().ConfigureAwait(true);
                return "Remote .env already matches local parameters; saved locally.";
            }

            var approved = DialogService.ConfirmDestructive(
                "Push parameters to server",
                $"Push {rowsSnapshot.Count} parameter(s) to {envFilePath} on '{target.ServerId}' for {target.Name}?\nA timestamped backup snapshot is created before the atomic write (mode 0600).");
            if (!approved)
            {
                return "Push cancelled at confirmation prompt.";
            }

            var snapshot = await _runtime.ConfigManager.ApplyRemoteFileAsync(session, target, envFilePath, resolvedContent, 0x180, dryRun: false, ct).ConfigureAwait(true);
            await SaveEnvRowsIntoModelAsync(ws, target, rowsSnapshot, ct).ConfigureAwait(true);

            var restartNote = string.Empty;
            if (RestartAfterEnvPush)
            {
                var up = await _runtime.ComposeExecutor.StartStackAsync(session, target, ct).ConfigureAwait(true);
                restartNote = up.Succeeded
                    ? " Stack restarted (docker compose up -d)."
                    : $" Stack restart failed: {_runtime.Redactor.Redact(up.StdErr)}";
            }

            await _runtime.RunStore.AppendAuditAsync(new AuditEntry
            {
                Action = "ParametersPushed",
                AppId = target.AppId,
                EnvironmentId = target.Id,
                ServerId = target.ServerId,
                Success = true,
                Details = $"Pushed {rowsSnapshot.Count} parameter(s) to {envFilePath} (snapshot {snapshot.SnapshotId})."
            }, ct).ConfigureAwait(true);

            await RefreshAllDataAsync().ConfigureAwait(true);
            ApplyEnvironmentUpdate(target);
            return $"Pushed {rowsSnapshot.Count} parameter(s) to {envFilePath} (snapshot {snapshot.SnapshotId}).{restartNote}";
        }, confirm: false).ConfigureAwait(true);
    }

    private async Task<string> RenderEnvContentAsync(List<EnvVarRow> rows, CancellationToken ct)
    {
        var doc = new DotEnvDocument();
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Key))
            {
                continue;
            }

            var raw = row.Value ?? string.Empty;
            var ids = SecretReferences.ExtractAllIds(raw);
            var resolvedValue = raw;
            if (ids.Count > 0)
            {
                if (!IsVaultUnlocked)
                {
                    throw new InvalidOperationException("Vault is locked; unlock it to resolve ${secret:...} references before pushing .env.");
                }

                var missing = new List<string>();
                resolvedValue = SecretReferences.ResolveString(
                    raw,
                    id =>
                    {
                        var val = _runtime.Vault.GetSecretAsync(id, false, ct).GetAwaiter().GetResult();
                        if (val is null)
                        {
                            missing.Add(id);
                        }

                        return val;
                    },
                    out _,
                    out var resolvedSecrets);
                _runtime.Redactor.RegisterSecrets(resolvedSecrets);
                if (missing.Count > 0)
                {
                    throw new InvalidOperationException("Missing secret(s) in vault: " + string.Join(", ", missing));
                }
            }

            doc.Set(row.Key.Trim(), resolvedValue);
        }

        return doc.Render();
    }

    private async Task SaveEnvRowsIntoModelAsync(Workspace ws, EnvironmentDefinition target, List<EnvVarRow> rows, CancellationToken ct)
    {
        target.Settings.EnvVars = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!string.IsNullOrWhiteSpace(row.Key))
            {
                target.Settings.EnvVars[row.Key.Trim()] = row.Value ?? string.Empty;
            }
        }

        await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, ct).ConfigureAwait(true);
    }

    private string RedactSensitiveEnvText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var redacted = _runtime.Redactor.Redact(text);
        var sb = new StringBuilder();
        foreach (var line in redacted.Split('\n'))
        {
            var trimmedEnd = line.TrimEnd('\r');
            var prefix = trimmedEnd.Length > 0 ? trimmedEnd[0] : ' ';
            var isDiffHeader = trimmedEnd.StartsWith("---", StringComparison.Ordinal) || trimmedEnd.StartsWith("+++", StringComparison.Ordinal);
            if (!isDiffHeader && (prefix is ' ' or '+' or '-'))
            {
                var body = trimmedEnd.Length > 1 ? trimmedEnd[1..] : string.Empty;
                var eq = body.IndexOf('=');
                if (eq > 0)
                {
                    var key = body[..eq].Trim();
                    if (IsSensitiveKey(key))
                    {
                        sb.Append(prefix).Append(body[..(eq + 1)]).AppendLine("â€¢â€¢â€¢â€¢â€¢â€¢â€¢â€¢");
                        continue;
                    }
                }
            }

            sb.AppendLine(trimmedEnd);
        }

        return sb.ToString();
    }

    private static bool IsSensitiveKey(string key)
    {
        foreach (var marker in SensitiveKeyMarkers)
        {
            if (key.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    [RelayCommand]
    private async Task SaveEnvParametersAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("Save environment parameters", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            ApplyParameterInputsToModel(target);
            target.Settings.EnvVars = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in EnvVarRows)
            {
                if (!string.IsNullOrWhiteSpace(row.Key))
                {
                    target.Settings.EnvVars[row.Key.Trim()] = row.Value ?? string.Empty;
                }
            }

            await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, ct).ConfigureAwait(true);
            ApplyEnvironmentUpdate(target);
            return $"Saved parameters for {target.Name} locally (workspace.json). Use 'Push to Server' to sync .env.";
        }).ConfigureAwait(true);
    }

    private void ApplyParameterInputsToModel(EnvironmentDefinition target)
    {
        target.DeployPath = EnvDeployPathInput.Trim();
        target.ComposeProject = EnvComposeProjectInput.Trim();
        target.ComposeFile = EnvComposeFileInput.Trim();
        target.EnvFile = EnvEnvFileInput.Trim();
        target.Domains = [.. SplitList(EnvDomainsInput)];
        target.HealthUrls = [.. SplitList(EnvHealthUrlsInput)];
        target.NginxUpstream = string.IsNullOrWhiteSpace(EnvNginxUpstreamInput) ? null : EnvNginxUpstreamInput.Trim();
        target.Settings.DockerNetwork = string.IsNullOrWhiteSpace(EnvDockerNetworkInput) ? null : EnvDockerNetworkInput.Trim();
        target.GhcrTokenSecretRef = string.IsNullOrWhiteSpace(EnvGhcrSecretRefInput) ? null : WrapSecretReference(EnvGhcrSecretRefInput.Trim());
        target.GitHubTokenSecretRef = string.IsNullOrWhiteSpace(EnvGitHubSecretRefInput) ? null : WrapSecretReference(EnvGitHubSecretRefInput.Trim());
        target.BackupPolicy.Databases = [.. SplitList(EnvDatabasesInput)];
    }

    private static string WrapSecretReference(string raw)
    {
        return SecretReferences.TryExtractSingleId(raw, out _) ? raw : SecretReferences.Format(raw);
    }

    private static List<string> SplitList(string raw)
    {
        return [.. (raw ?? string.Empty).Split([',', ' ', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    private string ResolveEnvFilePath(EnvironmentDefinition env)
    {
        var deployPath = string.IsNullOrWhiteSpace(EnvDeployPathInput) ? env.DeployPath : EnvDeployPathInput.Trim();
        var envFile = string.IsNullOrWhiteSpace(EnvEnvFileInput) ? env.EnvFile : EnvEnvFileInput.Trim();
        return PosixShell.CombineUnixPath(deployPath, envFile);
    }

    [RelayCommand]
    private async Task ExportSelectedRunReportAsync()
    {
        var run = SelectedEnvRun;
        if (run is null)
        {
            StatusMessage = "Select a run first.";
            return;
        }

        var path = DialogService.PickSaveFile("Markdown report (*.md)|*.md", $"localee-run-{run.RunId}.md");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        await RunOperationAsync("Export run report", async ct =>
        {
            await _runtime.RunStore.ExportRunReportAsync(run.RunId, path, ct).ConfigureAwait(true);
            return $"Exported run report for {run.RunId} to {path}.";
        }).ConfigureAwait(true);
    }
}
