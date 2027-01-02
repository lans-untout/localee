using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Localee.App.Services;
using Localee.App.ViewModels;
using Localee.Executors.Ops;

namespace Localee.App;

#pragma warning disable CA1001 // Disposable fields are disposed in OnExit
public partial class App : System.Windows.Application
{
    private LocaleeRuntime _runtime;
    private MainViewModel _viewModel;
    private TrayAndSchedulerService _tray;
    private MainWindow _mainWindow;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        try
        {
            _runtime = new LocaleeRuntime();
            var settings = await _runtime.SettingsStore.LoadAsync().ConfigureAwait(true);
            ThemeAndLocaleManager.ApplyTheme(settings.Theme);
            ThemeAndLocaleManager.ApplyLanguage(settings.Language);

            _viewModel = new MainViewModel(_runtime, settings);
            _viewModel.AutoScanEnabled = true;
            _viewModel.BeginLocked();

            _mainWindow = new MainWindow(_viewModel);
            MainWindow = _mainWindow;
            _mainWindow.Show();

            _tray = new TrayAndSchedulerService(
                _runtime,
                onRestoreWindow: () =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        _mainWindow.Show();
                        _mainWindow.WindowState = WindowState.Normal;
                        _mainWindow.Activate();
                    });
                },
                onExitRequested: () =>
                {
                    Dispatcher.Invoke(() => _mainWindow.Close());
                },
                onHealthTickAsync: () => Dispatcher.InvokeAsync(MainViewModel.ScheduledHealthTickAsync).Task.Unwrap(),
                onCertTickAsync: () => Dispatcher.InvokeAsync(MainViewModel.ScheduledCertTickAsync).Task.Unwrap(),
                onDriftTickAsync: () => Dispatcher.InvokeAsync(MainViewModel.ScheduledDriftTickAsync).Task.Unwrap());
            _tray.Start();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"Localee failed to start: {ex.Message}",
                "Localee Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        if (_tray is not null)
        {
            _tray.Dispose();
        }

        _viewModel?.Dispose();
        if (_runtime is not null)
        {
            _runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var safeMessage = _runtime is not null ? _runtime.Redactor.Redact(e.Exception.Message) : e.Exception.Message;
        _viewModel?.AppendLog("!!! UNHANDLED: " + safeMessage);
        _viewModel?.Runtime?.Notifications.Notify(Core.Models.NotificationSeverity.Error, "Unhandled UI Exception", safeMessage);
        e.Handled = true;
    }
}
