using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Localee.App.Services;

public partial class AppDialogWindow : Window
{
    public string InputValue { get; private set; }

    public AppDialogWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    public void ConfigureConfirm(
        string title,
        string message,
        string confirmText,
        string cancelText,
        bool destructive,
        string iconGlyph,
        string badgeBrushKey,
        bool defaultCancel,
        string subtitle = null,
        string detail = null)
    {
        TitleText.Text = title ?? string.Empty;
        MessageText.Text = message ?? string.Empty;
        IconGlyph.Text = string.IsNullOrWhiteSpace(iconGlyph) ? "!" : iconGlyph;
        IconBadge.Background = TryFindResource(badgeBrushKey ?? "WarningBrush") as Brush ?? IconBadge.Background;
        ConfirmButton.Content = string.IsNullOrWhiteSpace(confirmText) ? "Confirm" : confirmText;
        CancelButton.Content = string.IsNullOrWhiteSpace(cancelText) ? "Cancel" : cancelText;
        if (destructive)
        {
            ConfirmButton.Style = TryFindResource("DangerButton") as Style ?? ConfirmButton.Style;
        }

        SubtitleText.Text = subtitle ?? string.Empty;
        SubtitleText.Visibility = string.IsNullOrWhiteSpace(subtitle) ? Visibility.Collapsed : Visibility.Visible;
        DetailText.Text = detail ?? string.Empty;
        DetailBox.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;

        if (defaultCancel)
        {
            CancelButton.IsDefault = true;
            ConfirmButton.IsDefault = false;
            _initialFocusTarget = CancelButton;
        }
        else
        {
            ConfirmButton.IsDefault = true;
            CancelButton.IsDefault = false;
            _initialFocusTarget = ConfirmButton;
        }
    }

    public void ConfigurePrompt(string title, string prompt, string defaultValue, bool isPassword)
    {
        TitleText.Text = title ?? string.Empty;
        MessageText.Text = prompt ?? string.Empty;
        IconGlyph.Text = isPassword ? "*" : "?";
        IconBadge.Background = TryFindResource("AccentBrush") as Brush ?? IconBadge.Background;
        InputPanel.Visibility = Visibility.Visible;
        ConfirmButton.Content = "OK";
        CancelButton.Content = "Cancel";
        ConfirmButton.IsDefault = true;
        CancelButton.IsDefault = false;
        if (isPassword)
        {
            PasswordInputBox.Visibility = Visibility.Visible;
            PasswordInputBox.Password = defaultValue ?? string.Empty;
            _initialFocusTarget = PasswordInputBox;
        }
        else
        {
            InputBox.Visibility = Visibility.Visible;
            InputBox.Text = defaultValue ?? string.Empty;
            _initialFocusTarget = InputBox;
        }
    }

    private FrameworkElement _initialFocusTarget;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialFocusTarget is System.Windows.Controls.TextBox textBox)
        {
            textBox.Focus();
            textBox.SelectAll();
            return;
        }

        if (_initialFocusTarget is System.Windows.Controls.PasswordBox passwordBox)
        {
            passwordBox.Focus();
            passwordBox.SelectAll();
            return;
        }

        _initialFocusTarget?.Focus();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        InputValue = PasswordInputBox.Visibility == Visibility.Visible ? PasswordInputBox.Password : InputBox.Text;
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnDragAreaMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
            }
        }
    }
}
