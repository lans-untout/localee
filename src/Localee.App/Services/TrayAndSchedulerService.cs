using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Localee.Core.Models;
using Localee.Executors.Ops;
using Microsoft.Win32;

namespace Localee.App.Services;

/// <summary>
/// Manages system-tray icon, Windows balloon/toast notifications, and resilient local background checks
/// with missed-run catch-up after Windows sleep/resume.
/// </summary>
public sealed class TrayAndSchedulerService : IDisposable
{
    private readonly LocaleeRuntime _runtime;
    private readonly Action _onRestoreWindow;
    private readonly Action _onExitRequested;
    private readonly Func<Task> _onHealthTickAsync;
    private readonly Func<Task> _onCertTickAsync;
    private readonly Func<Task> _onDriftTickAsync;

    private NotifyIcon _notifyIcon;
    private CancellationTokenSource _schedulerCts;
    private Task _schedulerTask;
    private bool _disposed;

    public TrayAndSchedulerService(
        LocaleeRuntime runtime,
        Action onRestoreWindow,
        Action onExitRequested,
        Func<Task> onHealthTickAsync,
        Func<Task> onCertTickAsync,
        Func<Task> onDriftTickAsync)
    {
        _runtime = runtime;
        _onRestoreWindow = onRestoreWindow;
        _onExitRequested = onExitRequested;
        _onHealthTickAsync = onHealthTickAsync;
        _onCertTickAsync = onCertTickAsync;
        _onDriftTickAsync = onDriftTickAsync;
    }

    public void Start()
    {
        _notifyIcon = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "Localee — Local Operations Dashboard",
            Visible = true
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Localee", null, (_, _) => _onRestoreWindow());
        menu.Items.Add("Run Health Check Now", null, (_, _) => _ = RunCatchUpChecksAsync(forceAll: true));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => _onExitRequested());
        _notifyIcon.ContextMenuStrip = menu;
        _notifyIcon.DoubleClick += (_, _) => _onRestoreWindow();

        _runtime.Notifications.NotificationAdded += OnNotificationAdded;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _schedulerCts = new CancellationTokenSource();
        _schedulerTask = RunSchedulerLoopAsync(_schedulerCts.Token);
    }

    public void ShowBalloon(NotificationSeverity severity, string title, string message)
    {
        if (_notifyIcon is null || _disposed)
        {
            return;
        }

        var tipIcon = severity switch
        {
            NotificationSeverity.Error => ToolTipIcon.Error,
            NotificationSeverity.Warning => ToolTipIcon.Warning,
            _ => ToolTipIcon.Info
        };

        try
        {
            _notifyIcon.ShowBalloonTip(5000, title, message, tipIcon);
        }
        catch
        {
            // Ignore tray notification failures in headless/RDP sessions
        }
    }

    private void OnNotificationAdded(object sender, NotificationItem item)
    {
        if (item.Severity is NotificationSeverity.Warning or NotificationSeverity.Error)
        {
            ShowBalloon(item.Severity, item.Title, item.Message);
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            _runtime.Notifications.Notify(NotificationSeverity.Info, "System Resumed", "Running catch-up scheduled checks after sleep.");
            _ = RunCatchUpChecksAsync(forceAll: false);
        }
    }

    private async Task RunSchedulerLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunCatchUpChecksAsync(forceAll: false, ct).ConfigureAwait(false);
                await timer.WaitForNextTickAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep background scheduler resilient
            }
        }
    }

    public async Task RunCatchUpChecksAsync(bool forceAll, CancellationToken ct = default)
    {
        if (!_runtime.Vault.IsUnlocked)
        {
            return;
        }

        var settings = await _runtime.SettingsStore.LoadAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var dirty = false;

        if (forceAll || IsDue(settings, "health", TimeSpan.FromMinutes(Math.Max(5, settings.HealthCheckIntervalMinutes)), now))
        {
            settings.SchedulerLastRunsUtc["health"] = now;
            dirty = true;
            if (_onHealthTickAsync is not null)
            {
                await _onHealthTickAsync().ConfigureAwait(false);
            }
        }

        if (forceAll || IsDue(settings, "certs", TimeSpan.FromHours(Math.Max(1, settings.CertCheckIntervalHours)), now))
        {
            settings.SchedulerLastRunsUtc["certs"] = now;
            dirty = true;
            if (_onCertTickAsync is not null)
            {
                await _onCertTickAsync().ConfigureAwait(false);
            }
        }

        if (forceAll || IsDue(settings, "drift", TimeSpan.FromHours(Math.Max(1, settings.DriftCheckIntervalHours)), now))
        {
            settings.SchedulerLastRunsUtc["drift"] = now;
            dirty = true;
            if (_onDriftTickAsync is not null)
            {
                await _onDriftTickAsync().ConfigureAwait(false);
            }
        }

        if (dirty)
        {
            await _runtime.SettingsStore.SaveAsync(settings, ct).ConfigureAwait(false);
        }
    }

    private static bool IsDue(AppSettings settings, string jobName, TimeSpan interval, DateTimeOffset now)
    {
        if (!settings.SchedulerLastRunsUtc.TryGetValue(jobName, out var lastRun))
        {
            return true;
        }

        return (now - lastRun) >= interval;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _runtime.Notifications.NotificationAdded -= OnNotificationAdded;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;

        if (_schedulerCts is not null)
        {
            _schedulerCts.Cancel();
            _schedulerCts.Dispose();
        }

        if (_notifyIcon is not null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
    }
}
