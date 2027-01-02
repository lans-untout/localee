using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Localee.App.Services;
using Localee.Core.Abstractions;
using Localee.Core.Diff;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;
using Localee.Core.Shell;
using Localee.Core.Templates;
using Localee.Executors.Ops;

namespace Localee.App.ViewModels;

public sealed class DashboardRow
{
    public string EnvironmentId { get; set; } = string.Empty;
    public string ServerId { get; set; } = string.Empty;
    public string ReleaseTag { get; set; } = "(none)";
    public string DriftState { get; set; } = "Unknown";
    public string CertSummary { get; set; } = "-";
    public string MaintenanceState { get; set; } = "off";
    public string BackupState { get; set; } = "-";
}

public sealed class ServerMetricRow
{
    public string ServerId { get; set; } = string.Empty;
    public bool Reachable { get; set; }
    public string CpuText { get; set; } = "-";
    public string MemoryText { get; set; } = "-";
    public string DiskText { get; set; } = "-";
    public string Uptime { get; set; } = "-";
    public string Error { get; set; } = string.Empty;
}

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const int MaxLiveLogLines = 2000;
    private readonly List<string> _allLogLines = [];
    private readonly ConcurrentQueue<string> _pendingUiLogLines = new();
    private int _uiLogFlushScheduled;
    private readonly LocaleeRuntime _runtime;
    private readonly Dictionary<string, PageViewModelBase> _pages;
    private readonly Dictionary<string, DriftReport> _lastDriftByEnv = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BackupRecord> _lastBackupByEnv = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource _operationCts;
    private CancellationTokenSource _logCts;
    private readonly object _refreshCtsLock = new();
    private readonly HashSet<CancellationTokenSource> _refreshCts = [];
    private bool _uiReady;
    private bool _initialized;
    private bool _disposed;
    private readonly string _logFilePath;

    public LocaleeRuntime Runtime => _runtime;

    public ObservableCollection<EnvironmentDefinition> Environments { get; } = [];
    public ObservableCollection<EnvironmentDefinition> FilteredEnvironments { get; } = [];
    public ObservableCollection<ServerDefinition> Servers { get; } = [];
    public ObservableCollection<AppDefinition> Apps { get; } = [];

    [ObservableProperty]
    private AppDefinition _selectedApp;

    [ObservableProperty]
    private string _workspaceSummaryText = "Loading workspace...";

    partial void OnSelectedAppChanged(AppDefinition value)
    {
        IsDeploySheetVisible = false;
        RebuildFilteredEnvironments();
        ResetGitHubActionsForApp(value);
        if (AutoScanEnabled && _uiReady && !IsLocked && IsVaultUnlocked)
        {
            _ = RefreshSelectedAppDataAsync(false);
        }
    }

    private void RebuildFilteredEnvironments()
    {
        FilteredEnvironments.Clear();
        IEnumerable<EnvironmentDefinition> source = SelectedApp is null
            ? Environments
            : Environments.Where(e => string.Equals(e.AppId, SelectedApp.Id, StringComparison.OrdinalIgnoreCase));

        foreach (var env in source)
        {
            FilteredEnvironments.Add(env);
        }

        if (SelectedEnvironment is null || !FilteredEnvironments.Contains(SelectedEnvironment))
        {
            SelectedEnvironment = FilteredEnvironments.FirstOrDefault();
        }

        if (Apps.Count > 0 || Environments.Count > 0)
        {
            WorkspaceSummaryText = $"Workspace loaded: {Apps.Count} app(s) · {Environments.Count} environment(s) · {Servers.Count} server(s) · {SelectedApp?.Id ?? "-"} → {FilteredEnvironments.Count} env(s) ({string.Join(", ", FilteredEnvironments.Select(e => e.Name))}).";
        }

        RebuildReleaseBoard();
    }
    public ObservableCollection<string> LiveLog { get; } = [];
    public ObservableCollection<ContainerStatus> Containers { get; } = [];
    public ObservableCollection<ContainerStats> ContainerStatsList { get; } = [];
    public ObservableCollection<RunRecord> RecentRuns { get; } = [];
    public ObservableCollection<AuditEntry> AuditEntries { get; } = [];
    public ObservableCollection<NotificationItem> NotificationHistory { get; } = [];
    public ObservableCollection<CertStatus> Certificates { get; } = [];
    public ObservableCollection<DnsCheckResult> DnsResults { get; } = [];
    public ObservableCollection<DriftItem> DriftItems { get; } = [];
    public ObservableCollection<BackupRecord> Backups { get; } = [];
    public ObservableCollection<TimerStatus> Timers { get; } = [];
    public ObservableCollection<ServerMetricRow> ServerMetrics { get; } = [];
    public ObservableCollection<GhcrTagInfo> GhcrTags { get; } = [];
    public ObservableCollection<CommitSummary> ReleaseCommits { get; } = [];
    public ObservableCollection<CrossEnvKeyDiffItem> CrossEnvDiffItems { get; } = [];
    public ObservableCollection<SecretMetadata> Secrets { get; } = [];
    public ObservableCollection<SecretUsageReference> SecretUsages { get; } = [];
    public ObservableCollection<ExpiringSecretAlert> ExpiringSecrets { get; } = [];
    public ObservableCollection<TunnelInfo> ActiveTunnels { get; } = [];
    public ObservableCollection<AppTemplateDefinition> Templates { get; } = [];
    public ObservableCollection<string> RunbookItems { get; } = [];
    public ObservableCollection<BaselineCheckItem> BaselineItems { get; } = [];
    public ObservableCollection<DashboardRow> DashboardRows { get; } = [];
    public ObservableCollection<PreflightCheckResult> PreflightChecks { get; } = [];

    [ObservableProperty]
    private string _currentNavKey = "deploy";

    [ObservableProperty]
    private PageViewModelBase _currentPage;

    [ObservableProperty]
    private string _statusMessage = "Ready.";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isVaultUnlocked;

    [ObservableProperty]
    private bool _isLocked;

    [ObservableProperty]
    private bool _isAuthSetupRequired;

    [ObservableProperty]
    private bool _isWindowsHelloAvailable;

    [ObservableProperty]
    private string _vaultModeText = "Vault locked";

    [ObservableProperty]
    private string _activeOperation = string.Empty;

    [ObservableProperty]
    private string _lastRunSummary = string.Empty;

    [ObservableProperty]
    private string _driftSummaryText = "No drift scan yet.";

    [ObservableProperty]
    private string _certSummaryText = "No certificate scan yet.";

    [ObservableProperty]
    private string _backupSummaryText = "No backup listing yet.";

    [ObservableProperty]
    private AppSettings _appSettings = new();

    [ObservableProperty]
    private string _settingsLanguage = "en";

    [ObservableProperty]
    private string _settingsTheme = "Dark";

    [ObservableProperty]
    private int _settingsIdleLockMinutes = 30;

    [ObservableProperty]
    private bool _settingsEnableToasts = true;

    [ObservableProperty]
    private int _settingsCertWarnDays = 21;

    [ObservableProperty]
    private int _settingsCertCriticalDays = 7;

    [ObservableProperty]
    private int _settingsDiskWarnPercent = 85;

    [ObservableProperty]
    private int _settingsHealthIntervalMinutes = 15;

    [ObservableProperty]
    private bool _settingsSelfBackupEnabled;

    [ObservableProperty]
    private string _settingsSelfBackupDir = string.Empty;

    [ObservableProperty]
    private int _settingsSelfBackupKeep = 10;

    [ObservableProperty]
    private EnvironmentDefinition _selectedEnvironment;

    [ObservableProperty]
    private ServerDefinition _selectedServer;

    public MainViewModel(LocaleeRuntime runtime, AppSettings settings)
    {
        _runtime = runtime;
        _pages = new Dictionary<string, PageViewModelBase>(StringComparer.OrdinalIgnoreCase)
        {
            ["status"] = new StatusPage(this),
            ["deploy"] = new EnvironmentDeployPage(this),
            ["parameters"] = new EnvironmentParametersPage(this),
            ["logs"] = new EnvironmentLogsPage(this),
            ["audit"] = new EnvironmentAuditPage(this),
            ["secrets"] = new SecretsVaultPage(this),
            ["operations"] = new OperationsPage(this),
            ["settings"] = new SettingsPage(this),
            ["server"] = new ServerDetailPage(this)
        };

        CurrentPage = _pages["deploy"];
        AppSettings = settings ?? new AppSettings();
        ApplySettingsToFormFields(AppSettings);
        _logFilePath = Path.Combine(runtime.Paths.LogsDirectory, $"app-{DateTime.UtcNow:yyyyMMdd}.log");
        _runtime.Notifications.NotificationAdded += OnNotificationAdded;
    }

    public void BeginLocked()
    {
        IsAuthSetupRequired = !_runtime.AppLock.HasPassword;
        IsLocked = true;
        IsVaultUnlocked = false;
        RefreshVaultModeText();
        StatusMessage = IsAuthSetupRequired
            ? "Create an app password to protect Localee."
            : "Enter your app password to unlock Localee.";
        _ = RefreshWindowsHelloAvailabilityAsync();
    }

    public async Task RefreshWindowsHelloAvailabilityAsync()
    {
        if (IsAuthSetupRequired || !_runtime.AppLock.HasPassword)
        {
            IsWindowsHelloAvailable = false;
            return;
        }

        IsWindowsHelloAvailable = await WindowsHelloAuthService.IsAvailableAsync().ConfigureAwait(true);
    }

    public async Task<bool> SubmitWindowsHelloAuthAsync(IntPtr windowHandle)
    {
        if (IsAuthSetupRequired || !_runtime.AppLock.HasPassword)
        {
            StatusMessage = "Set an app password first.";
            return false;
        }

        var verified = await WindowsHelloAuthService.VerifyAsync(windowHandle, "Unlock Localee").ConfigureAwait(true);
        if (!verified)
        {
            StatusMessage = "Fingerprint / Windows Hello verification was not completed.";
            return false;
        }

        try
        {
            IsLocked = false;
            if (!_initialized)
            {
                await InitializeAsync().ConfigureAwait(true);
            }
            else
            {
                await UnlockVaultAfterAuthAsync(null).ConfigureAwait(true);
                if (IsVaultUnlocked)
                {
                    await RefreshSecretsAsync().ConfigureAwait(true);
                }
            }

            StatusMessage = "Unlocked.";
            return true;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Unlock failed: {_runtime.Redactor.Redact(ex.Message)}";
            return false;
        }
    }

    public async Task InitializeAsync(string vaultPassword = null)
    {
        _initialized = true;
        IsLocked = false;
        await UnlockVaultAfterAuthAsync(vaultPassword).ConfigureAwait(true);

        await RefreshAllDataAsync().ConfigureAwait(true);
        await ImportAllLocalRepoEnvsAsync().ConfigureAwait(true);
        _uiReady = true;
        if (SelectedEnvironment is not null)
        {
            _ = AutoPullEnvFromServerAsync(SelectedEnvironment);
        }

        if (AutoScanEnabled && SelectedApp is not null && !IsBusy)
        {
            await AutoRefreshSelectedAppAsync().ConfigureAwait(true);
        }
    }

    private async Task UnlockVaultAfterAuthAsync(string vaultPassword)
    {
        try
        {
            var unlocked = await _runtime.Vault.UnlockAsync(null).ConfigureAwait(true);
            if (!unlocked && !string.IsNullOrEmpty(vaultPassword))
            {
                unlocked = await _runtime.Vault.UnlockAsync(vaultPassword).ConfigureAwait(true);
            }

            IsVaultUnlocked = unlocked;
            if (unlocked)
            {
                await _runtime.Vault.PopulateRedactorAsync(_runtime.Redactor).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Vault unlock note: {_runtime.Redactor.Redact(ex.Message)}");
            IsVaultUnlocked = false;
        }

        RefreshVaultModeText();
    }

    private void RefreshVaultModeText()
    {
        if (!_runtime.Vault.IsUnlocked)
        {
            VaultModeText = "Vault locked";
            return;
        }

        VaultModeText = _runtime.Vault.Mode == VaultMode.DpapiAndMasterPassword
            ? "Vault unlocked (master password)"
            : "Vault unlocked (Windows)";
    }

    public async Task<bool> SubmitAuthAsync(string password, string confirmPassword = null)
    {
        try
        {
            if (IsAuthSetupRequired)
            {
                if (string.IsNullOrWhiteSpace(password) || password.Length < 6)
                {
                    StatusMessage = "Password must be at least 6 characters.";
                    return false;
                }

                if (!string.Equals(password, confirmPassword, StringComparison.Ordinal))
                {
                    StatusMessage = "Passwords do not match.";
                    return false;
                }

                await _runtime.AppLock.SetPasswordAsync(password).ConfigureAwait(true);
                IsAuthSetupRequired = false;
                await RefreshWindowsHelloAvailabilityAsync().ConfigureAwait(true);
            }
            else
            {
                var ok = await _runtime.AppLock.VerifyPasswordAsync(password).ConfigureAwait(true);
                if (!ok)
                {
                    StatusMessage = "Incorrect password.";
                    return false;
                }
            }

            IsLocked = false;
            if (!_initialized)
            {
                await InitializeAsync(password).ConfigureAwait(true);
            }
            else
            {
                await UnlockVaultAfterAuthAsync(password).ConfigureAwait(true);
                if (IsVaultUnlocked)
                {
                    await RefreshSecretsAsync().ConfigureAwait(true);
                }
            }

            StatusMessage = "Unlocked.";
            return true;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Unlock failed: {_runtime.Redactor.Redact(ex.Message)}";
            return false;
        }
    }

    public void LockApp(string reason = null)
    {
        CancelActiveRefreshes();
        _runtime.Vault.Lock();
        IsVaultUnlocked = false;
        IsLocked = true;
        IsAuthSetupRequired = false;
        RevealedSecretValue = string.Empty;
        RefreshVaultModeText();
        StatusMessage = reason ?? "Localee is locked. Enter your app password to continue.";
        AppendLog(">>> App locked (" + (reason ?? "manual lock") + ")");
        _ = RefreshWindowsHelloAvailabilityAsync();
    }

    public void Dispose()
    {
        _disposed = true;
        CancelActiveRefreshes();
        _runtime.Notifications.NotificationAdded -= OnNotificationAdded;
        _envPullCts?.Cancel();
        _envPullCts?.Dispose();
        _operationCts?.Dispose();
        _logCts?.Dispose();
    }

    [RelayCommand]
    private void Navigate(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        if (_pages.TryGetValue(key, out var page))
        {
            CurrentNavKey = key;
            CurrentPage = page;
        }
    }

    [RelayCommand]
    private async Task RefreshAllAsync()
    {
        if (AutoScanEnabled)
        {
            await SyncGitHubAppsAsync().ConfigureAwait(true);
        }

        await RefreshAllDataAsync().ConfigureAwait(true);
        await RefreshRunsAndAuditAsync().ConfigureAwait(true);
        if (AutoScanEnabled)
        {
            await RefreshSelectedAppDataAsync(false).ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private async Task RefreshDashboardAsync()
    {
        await RefreshAllDataAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void CancelRun()
    {
        try
        {
            _operationCts?.Cancel();
            _logCts?.Cancel();
            CancelActiveRefreshes();
            StatusMessage = "Cancellation requested.";
            AppendLog(">>> Cancellation requested by operator.");
        }
        catch (ObjectDisposedException)
        {
            // Already completed
        }
    }

    private async Task RefreshAllDataAsync()
    {
        var previousAppId = SelectedApp?.Id;
        var ws = await _runtime.WorkspaceStore.LoadAsync().ConfigureAwait(true);

        Environments.Clear();
        foreach (var e in ws.Environments)
        {
            Environments.Add(e);
        }

        Servers.Clear();
        foreach (var s in ws.Servers)
        {
            Servers.Add(s);
        }

        Apps.Clear();
        foreach (var a in ws.Apps)
        {
            Apps.Add(a);
        }

        Templates.Clear();
        foreach (var t in BuiltInTemplates.GetDefaults())
        {
            Templates.Add(t);
        }

        foreach (var t in ws.CustomTemplates)
        {
            Templates.Add(t);
        }

        SelectedApp = Apps.FirstOrDefault(a => !string.IsNullOrWhiteSpace(previousAppId) && string.Equals(a.Id, previousAppId, StringComparison.OrdinalIgnoreCase))
            ?? Apps.FirstOrDefault();
        RebuildFilteredEnvironments();

        if (SelectedServer is null || !Servers.Contains(SelectedServer))
        {
            SelectedServer = Servers.FirstOrDefault();
        }

        await RefreshSecretsAsync().ConfigureAwait(true);
        await RefreshRunsAndAuditAsync().ConfigureAwait(true);
        RebuildDashboardRows();
        RefreshRunbooks();
    }

    private async Task RefreshSecretsAsync()
    {
        Secrets.Clear();
        if (!IsVaultUnlocked)
        {
            ExpiringSecrets.Clear();
            return;
        }

        var metas = await _runtime.Vault.ListMetadataAsync().ConfigureAwait(true);
        foreach (var m in metas)
        {
            Secrets.Add(m);
        }

        ExpiringSecrets.Clear();
        var alerts = SecretLifecycleAnalyzer.FindExpiringSecrets(metas, DateTimeOffset.UtcNow, 30);
        foreach (var a in alerts)
        {
            ExpiringSecrets.Add(a);
        }
    }

    private async Task RefreshRunsAndAuditAsync()
    {
        var runs = await _runtime.RunStore.ListRunsAsync(50, null).ConfigureAwait(true);
        RecentRuns.Clear();
        foreach (var r in runs)
        {
            RecentRuns.Add(r);
        }

        var audits = await _runtime.RunStore.ListAuditAsync(100).ConfigureAwait(true);
        AuditEntries.Clear();
        foreach (var a in audits)
        {
            AuditEntries.Add(a);
        }

        NotificationHistory.Clear();
        foreach (var n in _runtime.Notifications.History)
        {
            NotificationHistory.Add(n);
        }

        UpdateUnreadAlerts();
        RefreshEnvScopedCollections();
        RebuildDashboardRows();
    }

    private void RefreshRunbooks()
    {
        RunbookItems.Clear();
        var env = SelectedEnvironment;
        if (env is null)
        {
            return;
        }

        var app = Apps.FirstOrDefault(a => string.Equals(a.Id, env.AppId, StringComparison.OrdinalIgnoreCase));
        if (app is null)
        {
            return;
        }

        foreach (var rb in app.Runbooks)
        {
            if (!string.IsNullOrWhiteSpace(rb.EnvironmentFilter) &&
                !string.Equals(rb.EnvironmentFilter, env.Id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            RunbookItems.Add($"[{rb.Title}]");
            foreach (var item in rb.Items)
            {
                RunbookItems.Add($"  [ ] {item}");
            }
        }
    }

    private void RebuildDashboardRows()
    {
        DashboardRows.Clear();
        foreach (var env in Environments)
        {
            var row = new DashboardRow
            {
                EnvironmentId = env.Id,
                ServerId = env.ServerId,
                ReleaseTag = env.CurrentRelease?.Tag ?? "(none)",
                MaintenanceState = env.Maintenance.Enabled ? "ON" : "off",
                DriftState = _lastDriftByEnv.TryGetValue(env.Id, out var drift) ? (drift.HasDrift ? $"DRIFT ({drift.Items.Count})" : "Clean") : "Unknown"
            };

            var envCerts = Certificates.Where(c => string.Equals(c.EnvironmentId, env.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            if (envCerts.Count > 0)
            {
                var min = envCerts.Min(c => c.DaysLeft);
                row.CertSummary = $"{min}d ({envCerts.Count} domain(s))";
            }

            if (_lastBackupByEnv.TryGetValue(env.Id, out var backup))
            {
                row.BackupState = $"{backup.Kind} {LocalTime.Format(backup.CreatedAtUtc, "yyyy-MM-dd HH:mm")}";
            }

            DashboardRows.Add(row);
        }
    }

    private void ApplySettingsToFormFields(AppSettings s)
    {
        SettingsLanguage = string.IsNullOrWhiteSpace(s.Language) ? "en" : s.Language;
        SettingsTheme = string.IsNullOrWhiteSpace(s.Theme) ? "Dark" : s.Theme;
        SettingsIdleLockMinutes = s.IdleLockMinutes < 30 ? 30 : s.IdleLockMinutes;
        SettingsEnableToasts = s.EnableWindowsToasts;
        SettingsCertWarnDays = s.CertWarnDays;
        SettingsCertCriticalDays = s.CertCriticalDays;
        SettingsDiskWarnPercent = s.DiskWarnPercent;
        SettingsHealthIntervalMinutes = s.HealthCheckIntervalMinutes;
        SettingsSelfBackupEnabled = s.SelfBackup.Enabled;
        SettingsSelfBackupDir = s.SelfBackup.DestinationDirectory ?? string.Empty;
        SettingsSelfBackupKeep = s.SelfBackup.KeepSnapshots;
    }

    private void OnNotificationAdded(object sender, NotificationItem item)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        dispatcher.BeginInvoke(new Action(() =>
        {
            NotificationHistory.Insert(0, item);
            if (NotificationHistory.Count > 200)
            {
                NotificationHistory.RemoveAt(NotificationHistory.Count - 1);
            }

            UpdateUnreadAlerts();
        }));
    }

    public void AppendLog(string line)
    {
        AppendLogBatch([line]);
    }

    public void AppendLogBatch(IEnumerable<string> lines)
    {
        if (_disposed)
        {
            return;
        }

        var source = lines?.ToList() ?? [];
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess() && !dispatcher.HasShutdownStarted)
        {
            dispatcher.BeginInvoke(new Action(() => AppendLogBatch(source)));
            return;
        }

        var safeLines = new List<string>();
        foreach (var line in source)
        {
            var safe = _runtime.Redactor.Redact(line ?? string.Empty);
            safeLines.Add(safe);
            _allLogLines.Add(safe);
            if (_allLogLines.Count > MaxLiveLogLines)
            {
                _allLogLines.RemoveAt(0);
            }

            if (MatchesLogFilter(safe))
            {
                LiveLog.Add(safe);
                while (LiveLog.Count > MaxLiveLogLines)
                {
                    LiveLog.RemoveAt(0);
                }
            }
        }

        if (safeLines.Count == 0)
        {
            return;
        }

        try
        {
            if (!string.IsNullOrEmpty(_logFilePath))
            {
                var stamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                var sb = new System.Text.StringBuilder();
                foreach (var safe in safeLines)
                {
                    sb.Append(stamp).Append('Z').Append(' ').AppendLine(safe);
                }

                File.AppendAllText(_logFilePath, sb.ToString());
            }
        }
        catch
        {
            // Best-effort diagnostics log
        }
    }

    public void EnqueueOutputStreamLine(string line)
    {
        if (_disposed)
        {
            return;
        }

        var parts = (line ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return;
        }

        foreach (var part in parts)
        {
            _pendingUiLogLines.Enqueue(part);
        }

        if (Interlocked.CompareExchange(ref _uiLogFlushScheduled, 1, 0) != 0)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            _uiLogFlushScheduled = 0;
            return;
        }

        dispatcher.BeginInvoke(new Action(() => { _ = FlushOutputStreamLinesAsync(); }));
    }

    private async Task FlushOutputStreamLinesAsync()
    {
        await Task.Delay(80).ConfigureAwait(true);
        _uiLogFlushScheduled = 0;
        var batch = new List<string>();
        while (_pendingUiLogLines.TryDequeue(out var line))
        {
            batch.Add(line);
        }

        if (batch.Count == 0)
        {
            return;
        }

        const int maxPerFlush = 120;
        if (batch.Count > maxPerFlush)
        {
            var omitted = batch.Count - maxPerFlush;
            var tail = batch.GetRange(batch.Count - maxPerFlush, maxPerFlush);
            tail.Insert(0, $"... {omitted} output line(s) omitted for responsiveness ...");
            AppendLogBatch(tail);
        }
        else
        {
            AppendLogBatch(batch);
        }
    }

    private bool MatchesLogFilter(string line)
    {
        if (string.IsNullOrWhiteSpace(LogFilterText))
        {
            return true;
        }

        return line.Contains(LogFilterText.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private void RebuildLiveLog()
    {
        LiveLog.Clear();
        foreach (var line in _allLogLines)
        {
            if (MatchesLogFilter(line))
            {
                LiveLog.Add(line);
            }
        }
    }

    private async Task RunOperationAsync(
        string operationName,
        Func<CancellationToken, Task<string>> operation,
        bool confirm = false,
        string confirmDetails = null)
    {
        if (IsBusy)
        {
            StatusMessage = "An operation is already running. Cancel it or wait for completion.";
            return;
        }

        if (confirm)
        {
            var approved = DialogService.ConfirmDestructive(operationName, confirmDetails ?? operationName);
            if (!approved)
            {
                StatusMessage = $"{operationName} cancelled at confirmation prompt.";
                return;
            }
        }

        _operationCts?.Dispose();
        _operationCts = new CancellationTokenSource();
        IsBusy = true;
        ActiveOperation = operationName;
        StatusMessage = "Running: " + operationName;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            AppendLog(">>> START " + operationName);
            var resultSummary = await operation(_operationCts.Token).ConfigureAwait(true);
            sw.Stop();
            StatusMessage = string.IsNullOrWhiteSpace(resultSummary)
                ? $"{operationName} completed in {sw.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s."
                : resultSummary;
            AppendLog("<<< DONE " + StatusMessage);
            LastRunSummary = StatusMessage;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            StatusMessage = $"{operationName} cancelled after {sw.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s.";
            AppendLog("<<< CANCELLED " + StatusMessage);
            _runtime.Notifications.Notify(NotificationSeverity.Warning, operationName, "Cancelled by operator.");
        }
        catch (HostKeyUnpinnedException ex)
        {
            sw.Stop();
            var shouldPin = DialogService.ConfirmHostKeyPin(ex.Host, ex.Algorithm, ex.Fingerprint);
            if (shouldPin)
            {
                try
                {
                    var ws = await _runtime.WorkspaceStore.LoadAsync(CancellationToken.None).ConfigureAwait(true);
                    var srv = ws.Servers.FirstOrDefault(s => string.Equals(s.Host, ex.Host, StringComparison.OrdinalIgnoreCase));
                    if (srv is not null)
                    {
                        srv.HostKeyFingerprintSha256 = ex.Fingerprint;
                        srv.HostKeyAlgorithm = ex.Algorithm;
                        await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, CancellationToken.None).ConfigureAwait(true);
                        await _runtime.SshExecutor.InvalidatePoolAsync(srv.Id).ConfigureAwait(true);
                        StatusMessage = $"Host key pinned for '{srv.Id}' ({ex.Fingerprint}). Retry the action.";
                        AppendLog("<<< HOSTKEY " + StatusMessage);
                        _runtime.Notifications.Notify(NotificationSeverity.Success, "SSH Host Key Pinned", StatusMessage);
                        await RefreshAllDataAsync().ConfigureAwait(true);
                        return;
                    }
                }
                catch (Exception pinEx)
                {
                    StatusMessage = $"Host key pin failed: {_runtime.Redactor.Redact(pinEx.Message)}";
                    AppendLog("<<< HOSTKEY " + StatusMessage);
                    return;
                }
            }

            StatusMessage = "Host key not pinned. Connection refused.";
            AppendLog("<<< HOSTKEY " + StatusMessage);
            _runtime.Notifications.Notify(NotificationSeverity.Warning, "SSH Host Key Unpinned", StatusMessage);
        }
        catch (HostKeyMismatchException ex)
        {
            sw.Stop();
            StatusMessage = $"HOST KEY MISMATCH for {ex.Host}: expected {ex.ExpectedFingerprint}, got {ex.ActualFingerprint}. Connection aborted!";
            AppendLog("<<< HOSTKEY " + StatusMessage);
            _runtime.Notifications.Notify(NotificationSeverity.Error, "SSH Host Key Mismatch", StatusMessage);
        }
        catch (RemoteLockHeldException ex)
        {
            sw.Stop();
            StatusMessage = ex.Message;
            AppendLog("<<< LOCKED " + StatusMessage);
            _runtime.Notifications.Notify(NotificationSeverity.Warning, "Remote Environment Locked", StatusMessage);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var safeMessage = _runtime.Redactor.Redact(ex.Message);
            StatusMessage = $"{operationName} failed: {safeMessage}";
            AppendLog("<<< ERROR " + safeMessage);
            _runtime.Notifications.Notify(NotificationSeverity.Error, operationName, safeMessage);
        }
        finally
        {
            IsBusy = false;
            ActiveOperation = string.Empty;
            _operationCts?.Dispose();
            _operationCts = null;
            await RefreshRunsAndAuditAsync().ConfigureAwait(true);
        }
    }

    private void CancelActiveRefreshes()
    {
        CancellationTokenSource[] snapshot;
        lock (_refreshCtsLock)
        {
            snapshot = [.. _refreshCts];
        }

        foreach (var cts in snapshot)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task RunRefreshAsync(string operationName, Func<CancellationToken, Task<string>> operation)
    {
        if (_disposed)
        {
            return;
        }

        using var cts = new CancellationTokenSource();
        lock (_refreshCtsLock)
        {
            _refreshCts.Add(cts);
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            AppendLog(">>> START " + operationName);
            var resultSummary = await operation(cts.Token).ConfigureAwait(true);
            sw.Stop();
            var summary = string.IsNullOrWhiteSpace(resultSummary)
                ? $"{operationName} completed in {sw.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s."
                : resultSummary;
            StatusMessage = summary;
            AppendLog("<<< DONE " + summary);
            LastRunSummary = summary;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            StatusMessage = $"{operationName} cancelled after {sw.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s.";
            AppendLog("<<< CANCELLED " + StatusMessage);
        }
        catch (HostKeyUnpinnedException ex)
        {
            sw.Stop();
            var shouldPin = DialogService.ConfirmHostKeyPin(ex.Host, ex.Algorithm, ex.Fingerprint);
            if (shouldPin)
            {
                try
                {
                    var ws = await _runtime.WorkspaceStore.LoadAsync(CancellationToken.None).ConfigureAwait(true);
                    var srv = ws.Servers.FirstOrDefault(s => string.Equals(s.Host, ex.Host, StringComparison.OrdinalIgnoreCase));
                    if (srv is not null)
                    {
                        srv.HostKeyFingerprintSha256 = ex.Fingerprint;
                        srv.HostKeyAlgorithm = ex.Algorithm;
                        await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, CancellationToken.None).ConfigureAwait(true);
                        await _runtime.SshExecutor.InvalidatePoolAsync(srv.Id).ConfigureAwait(true);
                        StatusMessage = $"Host key pinned for '{srv.Id}' ({ex.Fingerprint}). Retry the action.";
                        AppendLog("<<< HOSTKEY " + StatusMessage);
                        _runtime.Notifications.Notify(NotificationSeverity.Success, "SSH Host Key Pinned", StatusMessage);
                        await RefreshAllDataAsync().ConfigureAwait(true);
                        return;
                    }
                }
                catch (Exception pinEx)
                {
                    StatusMessage = $"Host key pin failed: {_runtime.Redactor.Redact(pinEx.Message)}";
                    AppendLog("<<< HOSTKEY " + StatusMessage);
                    return;
                }
            }

            StatusMessage = "Host key not pinned. Connection refused.";
            AppendLog("<<< HOSTKEY " + StatusMessage);
            _runtime.Notifications.Notify(NotificationSeverity.Warning, "SSH Host Key Unpinned", StatusMessage);
        }
        catch (HostKeyMismatchException ex)
        {
            sw.Stop();
            StatusMessage = $"HOST KEY MISMATCH for {ex.Host}: expected {ex.ExpectedFingerprint}, got {ex.ActualFingerprint}. Connection aborted!";
            AppendLog("<<< HOSTKEY " + StatusMessage);
            _runtime.Notifications.Notify(NotificationSeverity.Error, "SSH Host Key Mismatch", StatusMessage);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var safeMessage = _runtime.Redactor.Redact(ex.Message);
            StatusMessage = $"{operationName} failed: {safeMessage}";
            AppendLog("<<< ERROR " + safeMessage);
            _runtime.Notifications.Notify(NotificationSeverity.Error, operationName, safeMessage);
        }
        finally
        {
            lock (_refreshCtsLock)
            {
                _refreshCts.Remove(cts);
            }
        }
    }

    private UiRunEventSink CreateLiveSink()
    {
        return new UiRunEventSink(this);
    }

    private sealed class UiRunEventSink(MainViewModel vm) : IRunEventSink
    {
        public Task EmitAsync(RunEvent runEvent, CancellationToken ct = default)
        {
            var line = $"[{runEvent.Kind}] {runEvent.Message}";
            vm.EnqueueOutputStreamLine(line);
            return Task.CompletedTask;
        }
    }
}
