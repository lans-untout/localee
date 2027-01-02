using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Localee.App.ViewModels;

namespace Localee.App.Views;

public partial class EnvironmentDeployView : UserControl
{
    public EnvironmentDeployView()
    {
        InitializeComponent();
    }

    private bool _appSettingsClosing;
    private bool _machineSettingsClosing;

    private MainViewModel Main => (DataContext as PageViewModelBase)?.Main;

    private async void OnOpenAppSettingsClick(object sender, RoutedEventArgs e)
    {
        var main = Main;
        if (main is null)
        {
            return;
        }

        _appSettingsClosing = false;
        GitHubTokenBox.Password = string.Empty;
        HetznerTokenBox.Password = string.Empty;
        main.OpenAppSettingsCommand.Execute(null);
        try
        {
            var tokens = await main.GetStoredTokensAsync().ConfigureAwait(true);
            GitHubTokenBox.Password = tokens.GitHubToken;
            HetznerTokenBox.Password = tokens.HetznerToken;
        }
        catch
        {
            // Leave inputs empty if stored tokens cannot be read.
        }

        GitHubTokenBox.Focus();

        var duration = new Duration(TimeSpan.FromMilliseconds(220));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        AppSettingsOverlayScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.06, 1, duration) { EasingFunction = ease });
        AppSettingsOverlayScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.06, 1, duration) { EasingFunction = ease });
    }

    private void OnCloseAppSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_appSettingsClosing)
        {
            return;
        }

        var main = Main;
        if (main is null)
        {
            return;
        }

        _appSettingsClosing = true;
        var startX = AppSettingsOverlayScale.ScaleX;
        var startY = AppSettingsOverlayScale.ScaleY;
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
            GitHubTokenBox.Password = string.Empty;
            HetznerTokenBox.Password = string.Empty;
            main.CloseAppSettingsCommand.Execute(null);
            _appSettingsClosing = false;
        };
        AppSettingsOverlayScale.BeginAnimation(ScaleTransform.ScaleXProperty, animationX);
        AppSettingsOverlayScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(startY, 0.06, duration) { EasingFunction = ease });
    }

    private void OnEnvCardClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ReleaseEnvSummary summary })
        {
            Main?.SelectReleaseEnvironmentCommand.Execute(summary);
        }
    }

    private void OnMachineCardClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsInsideButton(source))
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: InfrastructureMachine machine })
        {
            if (e.ClickCount >= 2)
            {
                var originX = 1.0;
                var originY = 0.0;
                if (sender is FrameworkElement card && Window.GetWindow(this)?.Content is FrameworkElement root && root.ActualWidth > 0 && root.ActualHeight > 0)
                {
                    var point = card.TranslatePoint(new Point(card.ActualWidth / 2, card.ActualHeight / 2), root);
                    originX = Math.Clamp(point.X / root.ActualWidth, 0.0, 1.0);
                    originY = Math.Clamp(point.Y / root.ActualHeight, 0.0, 1.0);
                }

                Main?.OpenMachineDetailsAt(machine, originX, originY);
            }
            else
            {
                Main?.RefreshMachineCommand.Execute(machine);
            }
        }
    }

    private async void OnMachineSettingsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: InfrastructureMachine machine })
        {
            return;
        }

        var main = Main;
        if (main is null)
        {
            return;
        }

        _machineSettingsClosing = false;
        await main.OpenMachineSettingsCommand.ExecuteAsync(machine).ConfigureAwait(true);
        MachinePassphraseBox.Password = main.MachineSettingsPassphrase ?? string.Empty;
        var duration = new Duration(TimeSpan.FromMilliseconds(220));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        MachineSettingsOverlayScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.06, 1, duration) { EasingFunction = ease });
        MachineSettingsOverlayScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.06, 1, duration) { EasingFunction = ease });
    }

    private async void OnSaveMachineSettingsClick(object sender, RoutedEventArgs e)
    {
        var main = Main;
        if (main is null)
        {
            return;
        }

        main.MachineSettingsPassphrase = MachinePassphraseBox.Password;
        await main.SaveMachineSettingsCommand.ExecuteAsync(null).ConfigureAwait(true);
        MachinePassphraseBox.Password = string.Empty;
        CloseMachineSettingsAnimated();
    }

    private void OnCloseMachineSettingsClick(object sender, RoutedEventArgs e)
    {
        CloseMachineSettingsAnimated();
    }

    private void CloseMachineSettingsAnimated()
    {
        if (_machineSettingsClosing)
        {
            return;
        }

        var main = Main;
        if (main is null)
        {
            return;
        }

        _machineSettingsClosing = true;
        var startX = MachineSettingsOverlayScale.ScaleX;
        var startY = MachineSettingsOverlayScale.ScaleY;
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
            MachinePassphraseBox.Password = string.Empty;
            main.CloseMachineSettingsCommand.Execute(null);
            _machineSettingsClosing = false;
        };
        MachineSettingsOverlayScale.BeginAnimation(ScaleTransform.ScaleXProperty, animationX);
        MachineSettingsOverlayScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(startY, 0.06, duration) { EasingFunction = ease });
    }

    private static bool IsInsideButton(DependencyObject source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is Button)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private async void OnSaveAppCredentialsClick(object sender, RoutedEventArgs e)
    {
        await SaveCredentialsAsync();
    }

    private void OnCredentialBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = SaveCredentialsAsync();
        }
    }

    private async Task SaveCredentialsAsync()
    {
        var main = Main;
        if (main is null)
        {
            return;
        }

        var ok = await main.SaveApiTokensAsync(GitHubTokenBox.Password, HetznerTokenBox.Password).ConfigureAwait(true);
        if (ok)
        {
            GitHubTokenBox.Password = string.Empty;
            HetznerTokenBox.Password = string.Empty;
        }
    }
}
