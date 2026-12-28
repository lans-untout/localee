using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Localee.App.ViewModels;

namespace Localee.App;

public partial class MainWindow : Window
{
    private static readonly string[] NavKeys = ["dashboard", "inventory", "deploy", "control", "config", "certs", "backups", "bootstrap", "secrets", "audit"];

    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _idleTimer;
    private DateTimeOffset _lastActivityUtc = DateTimeOffset.UtcNow;

    public bool ForceClose { get; set; }

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        _viewModel.LiveLog.CollectionChanged += OnLiveLogChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        _idleTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(30)
        };
        _idleTimer.Tick += OnIdleTimerTick;
        _idleTimer.Start();

        Loaded += (_, _) => LiveLogList.ScrollIntoView(_viewModel.LiveLog.Count > 0 ? _viewModel.LiveLog[^1] : null);
    }

    private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsLocked) || e.PropertyName == nameof(MainViewModel.IsVaultUnlocked))
        {
            _lastActivityUtc = DateTimeOffset.UtcNow;
        }
    }

    private void OnLiveLogChanged(object sender, NotifyCollectionChangedEventArgs e)
    {
        if (_viewModel.LiveLog.Count == 0)
        {
            return;
        }

        if (e.Action == NotifyCollectionChangedAction.Add)
        {
            LiveLogList.ScrollIntoView(_viewModel.LiveLog[^1]);
        }
    }

    private async void OnUnlockClick(object sender, RoutedEventArgs e)
    {
        var password = LockPasswordBox.Password;
        var ok = await _viewModel.UnlockWithPasswordAsync(password).ConfigureAwait(true);
        if (ok)
        {
            LockPasswordBox.Password = string.Empty;
            _lastActivityUtc = DateTimeOffset.UtcNow;
        }
    }

    private void OnUserActivity(object sender, RoutedEventArgs e)
    {
        _lastActivityUtc = DateTimeOffset.UtcNow;
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        _lastActivityUtc = DateTimeOffset.UtcNow;

        if (e.Key == Key.F5)
        {
            if (_viewModel.RefreshAllCommand.CanExecute(null))
            {
                _viewModel.RefreshAllCommand.Execute(null);
            }

            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            _viewModel.StopLogStreamCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.L)
            {
                _viewModel.LockVaultCommand.Execute(null);
                e.Handled = true;
                return;
            }

            var keyIndex = e.Key switch
            {
                Key.D1 => 0,
                Key.D2 => 1,
                Key.D3 => 2,
                Key.D4 => 3,
                Key.D5 => 4,
                Key.D6 => 5,
                Key.D7 => 6,
                Key.D8 => 7,
                Key.D9 => 8,
                Key.D0 => 9,
                _ => -1
            };

            if (keyIndex >= 0)
            {
                _viewModel.NavigateCommand.Execute(NavKeys[keyIndex]);
                e.Handled = true;
            }
        }
    }

    private void OnIdleTimerTick(object sender, EventArgs e)
    {
        var minutes = _viewModel.AppSettings?.IdleLockMinutes ?? 0;
        if (minutes <= 0 || !_viewModel.IsVaultUnlocked)
        {
            return;
        }

        if ((DateTimeOffset.UtcNow - _lastActivityUtc).TotalMinutes >= minutes)
        {
            _viewModel.LockVaultCommand.Execute(null);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        var minimizeToTray = _viewModel.AppSettings?.MinimizeToTray ?? false;
        if (!ForceClose && minimizeToTray)
        {
            e.Cancel = true;
            Hide();
            _viewModel.Runtime.Notifications.Notify(Core.Models.NotificationSeverity.Info, "Localee Minimized", "Running in the system tray with scheduled checks active.");
            return;
        }

        _idleTimer.Stop();
        _viewModel.LiveLog.CollectionChanged -= OnLiveLogChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        base.OnClosing(e);
    }
}
