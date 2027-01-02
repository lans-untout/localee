using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Localee.App.Services;
using Localee.App.ViewModels;

namespace Localee.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _idleTimer;
    private readonly DispatcherTimer _infrastructureTimer;
    private DateTimeOffset _lastActivityUtc = DateTimeOffset.UtcNow;
    private bool _consoleExpanded;
    private bool _helloPromptInProgress;
    private ScrollViewer _liveLogScrollViewer;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        _viewModel.LiveLog.CollectionChanged += OnLiveLogChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        ThemeAndLocaleManager.ThemeApplied += OnThemeApplied;
        SourceInitialized += (_, _) => ApplyTitleBarTheme(ThemeAndLocaleManager.CurrentTheme);

        _idleTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(30)
        };
        _idleTimer.Tick += OnIdleTimerTick;
        _idleTimer.Start();

        _infrastructureTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(5)
        };
        _infrastructureTimer.Tick += OnInfrastructureTimerTick;
        _infrastructureTimer.Start();

        Loaded += (_, _) =>
        {
            if (_viewModel.IsLocked)
            {
                LockPasswordBox.Focus();
                if (_viewModel.IsWindowsHelloAvailable && !_viewModel.IsAuthSetupRequired)
                {
                    _ = PromptWindowsHelloAsync();
                }
            }
            else if (_consoleExpanded)
            {
                ScheduleLiveLogTailScroll();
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

        if ((e.PropertyName == nameof(MainViewModel.IsWindowsHelloAvailable) ||
             e.PropertyName == nameof(MainViewModel.IsLocked)) &&
            _viewModel.IsLocked &&
            _viewModel.IsWindowsHelloAvailable &&
            !_viewModel.IsAuthSetupRequired)
        {
            _ = PromptWindowsHelloAsync();
        }

        if (e.PropertyName == nameof(MainViewModel.IsOverlayOpen))
        {
            if (_viewModel.IsOverlayOpen)
            {
                MainOverlay.RenderTransformOrigin = new Point(
                    Math.Clamp(_viewModel.OverlayOriginX, 0.0, 1.0),
                    Math.Clamp(_viewModel.OverlayOriginY, 0.0, 1.0));
                ShowOverlay(MainOverlay, MainOverlayScale);
            }
            else
            {
                HideOverlay(MainOverlay, MainOverlayScale, () => _viewModel.IsOverlayOpen);
            }
        }

        if (e.PropertyName == nameof(MainViewModel.IsNotificationsOpen))
        {
            if (_viewModel.IsNotificationsOpen)
            {
                ShowOverlay(NotificationsOverlay, NotificationsOverlayScale);
            }
            else
            {
                HideOverlay(NotificationsOverlay, NotificationsOverlayScale, () => _viewModel.IsNotificationsOpen);
            }
        }

        if (e.PropertyName == nameof(MainViewModel.IsVaultUnlocked) && _viewModel.IsVaultUnlocked)
        {
            Dispatcher.BeginInvoke(new Action(TryRefreshAppStatus));
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_viewModel.RefreshInfrastructureNowCommand.CanExecute(null))
                {
                    _viewModel.RefreshInfrastructureNowCommand.Execute(null);
                }
            }));
        }
    }

    private void TryRefreshAppStatus()
    {
        if (_viewModel.IsLocked || _viewModel.IsBusy || _viewModel.SelectedApp is null || !_viewModel.AutoScanEnabled)
        {
            return;
        }

        _ = _viewModel.AutoRefreshSelectedAppAsync();
    }

    private static void ShowOverlay(Border overlay, ScaleTransform scale)
    {
        overlay.Visibility = Visibility.Visible;
        var duration = new Duration(TimeSpan.FromMilliseconds(220));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.06, 1, duration) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.06, 1, duration) { EasingFunction = ease });
    }

    private static void HideOverlay(Border overlay, ScaleTransform scale, Func<bool> isOpen)
    {
        var startX = scale.ScaleX;
        var startY = scale.ScaleY;
        if (double.IsNaN(startX) || startX <= 0)
        {
            startX = 1;
        }

        if (double.IsNaN(startY) || startY <= 0)
        {
            startY = 1;
        }

        var duration = new Duration(TimeSpan.FromMilliseconds(170));
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var animationX = new DoubleAnimation(startX, 0.06, duration) { EasingFunction = ease };
        animationX.Completed += (_, _) =>
        {
            if (!isOpen())
            {
                overlay.Visibility = Visibility.Collapsed;
            }
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, animationX);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(startY, 0.06, duration) { EasingFunction = ease });
    }

    private void OnThemeApplied(string theme)
    {
        ApplyTitleBarTheme(theme);
    }

    private void ApplyTitleBarTheme(string theme)
    {
        WindowThemeHelper.ApplyTitleBarTheme(this, !string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase));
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
            ScheduleLiveLogTailScroll();
        }
    }

    private void OnLiveLogChanged(object sender, NotifyCollectionChangedEventArgs e)
    {
        if (_viewModel.LiveLog.Count == 0 || !_consoleExpanded)
        {
            return;
        }

        if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Reset or NotifyCollectionChangedAction.Replace)
        {
            ScheduleLiveLogTailScroll();
        }
    }

    private void ScheduleLiveLogTailScroll()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ScrollLiveLogToTail));
    }

    private void ScrollLiveLogToTail()
    {
        if (!_consoleExpanded || _viewModel.LiveLog.Count == 0)
        {
            return;
        }

        _liveLogScrollViewer ??= FindVisualChild<ScrollViewer>(LiveLogList);
        if (_liveLogScrollViewer is not null)
        {
            _liveLogScrollViewer.ScrollToEnd();
        }
        else
        {
            LiveLogList.ScrollIntoView(_viewModel.LiveLog[^1]);
        }
    }

    private static T FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is null)
        {
            return null;
        }

        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                return match;
            }

            var nested = FindVisualChild<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private void OnUnlockClick(object sender, RoutedEventArgs e)
    {
        _ = SubmitUnlockAsync();
    }

    private void OnWindowsHelloClick(object sender, RoutedEventArgs e)
    {
        _ = PromptWindowsHelloAsync();
    }

    private async Task PromptWindowsHelloAsync()
    {
        if (_helloPromptInProgress ||
            !_viewModel.IsWindowsHelloAvailable ||
            _viewModel.IsAuthSetupRequired ||
            !_viewModel.IsLocked)
        {
            return;
        }

        _helloPromptInProgress = true;
        try
        {
            await Task.Delay(180).ConfigureAwait(true);
            if (!_viewModel.IsLocked || _viewModel.IsAuthSetupRequired)
            {
                return;
            }

            var handle = new WindowInteropHelper(this).Handle;
            var ok = await _viewModel.SubmitWindowsHelloAuthAsync(handle).ConfigureAwait(true);
            if (ok)
            {
                LockPasswordBox.Password = string.Empty;
                ConfirmPasswordBox.Password = string.Empty;
                _lastActivityUtc = DateTimeOffset.UtcNow;
            }
        }
        finally
        {
            _helloPromptInProgress = false;
        }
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

        if (e.Key == Key.Escape)
        {
            if (_viewModel.IsNotificationsOpen)
            {
                _viewModel.CloseNotificationsCommand.Execute(null);
            }
            else if (_viewModel.IsOverlayOpen)
            {
                _viewModel.CloseOverlayCommand.Execute(null);
            }
            else if (_consoleExpanded)
            {
                SetConsoleExpanded(false);
            }
            else
            {
                _viewModel.StopLogStreamCommand.Execute(null);
            }

            e.Handled = true;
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

        if (Keyboard.Modifiers == ModifierKeys.Control && _consoleExpanded && LiveLogList.IsKeyboardFocusWithin)
        {
            if (e.Key == Key.C && LiveLogList.SelectedItems.Count > 0)
            {
                var text = string.Join(Environment.NewLine, LiveLogList.SelectedItems.Cast<object>());
                try
                {
                    Clipboard.SetText(text);
                    _viewModel.StatusMessage = $"Copied {LiveLogList.SelectedItems.Count} console line(s).";
                }
                catch (Exception ex)
                {
                    _viewModel.StatusMessage = "Copy failed: " + ex.Message;
                }

                e.Handled = true;
                return;
            }

            if (e.Key == Key.A)
            {
                LiveLogList.SelectAll();
                e.Handled = true;
            }
        }
    }

    private void OnInfrastructureTimerTick(object sender, EventArgs e)
    {
        if (!_viewModel.IsLocked)
        {
            _ = _viewModel.RefreshInfrastructureIfDueAsync();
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
        _infrastructureTimer.Stop();
        _viewModel.LiveLog.CollectionChanged -= OnLiveLogChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ThemeAndLocaleManager.ThemeApplied -= OnThemeApplied;
        base.OnClosing(e);
    }
}
