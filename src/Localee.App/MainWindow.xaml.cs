using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Localee.App.ViewModels;

namespace Localee.App;

public partial class MainWindow : Window
{
    private static readonly string[] NavKeys = ["status", "deploy", "parameters", "logs", "secrets", "audit", "operations", "settings"];

    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _idleTimer;
    private DateTimeOffset _lastActivityUtc = DateTimeOffset.UtcNow;
    private bool _consoleExpanded;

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

        Loaded += (_, _) =>
        {
            if (_viewModel.IsLocked)
            {
                LockPasswordBox.Focus();
            }
            else
            {
                LiveLogList.ScrollIntoView(_viewModel.LiveLog.Count > 0 ? _viewModel.LiveLog[^1] : null);
            }
        };
    }

    private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsLocked) || e.PropertyName == nameof(MainViewModel.IsVaultUnlocked))
        {
            _lastActivityUtc = DateTimeOffset.UtcNow;
        }

        if (e.PropertyName == nameof(MainViewModel.IsLocked) && _viewModel.IsLocked)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LockPasswordBox.Password = string.Empty;
                ConfirmPasswordBox.Password = string.Empty;
                LockPasswordBox.Focus();
            }));
        }
    }

    private void OnToggleConsoleClick(object sender, RoutedEventArgs e)
    {
        SetConsoleExpanded(!_consoleExpanded);
    }

    private void SetConsoleExpanded(bool expanded)
    {
        _consoleExpanded = expanded;
        LiveLogList.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        var key = expanded ? "BtnHideConsole" : "BtnShowConsole";
        LogToggleButton.Content = TryFindResource(key) as string ?? (expanded ? "Hide Console" : "Show Console");
        if (expanded && _viewModel.LiveLog.Count > 0)
        {
            LiveLogList.ScrollIntoView(_viewModel.LiveLog[^1]);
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
            var lastLine = _viewModel.LiveLog[^1];
            if (!_consoleExpanded &&
                (lastLine.StartsWith(">>> STREAM", StringComparison.Ordinal) ||
                 lastLine.StartsWith("[RunStarted]", StringComparison.Ordinal) ||
                 lastLine.StartsWith("[StepStarted]", StringComparison.Ordinal)))
            {
                SetConsoleExpanded(true);
                return;
            }

            if (_consoleExpanded)
            {
                LiveLogList.ScrollIntoView(lastLine);
            }
        }
    }

    private void OnUnlockClick(object sender, RoutedEventArgs e)
    {
        _ = SubmitUnlockAsync();
    }

    private void OnLockBoxKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = SubmitUnlockAsync();
        }
    }

    private async Task SubmitUnlockAsync()
    {
        var password = LockPasswordBox.Password;
        var confirm = ConfirmPasswordBox.Password;
        var ok = await _viewModel.SubmitAuthAsync(password, confirm).ConfigureAwait(true);
        if (ok)
        {
            LockPasswordBox.Password = string.Empty;
            ConfirmPasswordBox.Password = string.Empty;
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

        if (_viewModel.IsLocked)
        {
            return;
        }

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
        var minutes = Math.Max(30, _viewModel.AppSettings?.IdleLockMinutes ?? 30);
        if (_viewModel.IsLocked)
        {
            return;
        }

        if ((DateTimeOffset.UtcNow - _lastActivityUtc).TotalMinutes >= minutes)
        {
            _viewModel.LockApp($"Locked after {minutes} minutes of inactivity.");
            _lastActivityUtc = DateTimeOffset.UtcNow;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _idleTimer.Stop();
        _viewModel.LiveLog.CollectionChanged -= OnLiveLogChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        base.OnClosing(e);
    }
}
