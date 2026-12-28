using System;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Localee.App.Services;

public static class DialogService
{
    public static bool ConfirmDestructive(string title, string details)
    {
        var res = System.Windows.MessageBox.Show(
            details + "\n\nAre you sure you want to proceed?",
            title,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        return res == MessageBoxResult.Yes;
    }

    public static bool ConfirmHostKeyPin(string host, string algorithm, string fingerprint)
    {
        var msg = $"First connection to '{host}'.\n\nAlgorithm: {algorithm}\nFingerprint: {fingerprint}\n\nVerify this fingerprint out-of-band before pinning it in workspace.json. Trust and pin this host key?";
        var res = System.Windows.MessageBox.Show(
            msg,
            "Pin SSH Host Key (TOFU)",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        return res == MessageBoxResult.Yes;
    }

    public static string PromptInput(string title, string prompt, string defaultValue = "", bool isPassword = false)
    {
        var win = new Window
        {
            Title = title,
            Width = 460,
            Height = 200,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Owner = System.Windows.Application.Current?.MainWindow
        };

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });

        TextBox textBox = null;
        PasswordBox passwordBox = null;
        if (isPassword)
        {
            passwordBox = new PasswordBox { Margin = new Thickness(0, 0, 0, 14), Height = 28 };
            panel.Children.Add(passwordBox);
        }
        else
        {
            textBox = new TextBox { Text = defaultValue, Margin = new Thickness(0, 0, 0, 14), Height = 28 };
            panel.Children.Add(textBox);
        }

        var btnPanel = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var okBtn = new System.Windows.Controls.Button { Content = "OK", Width = 80, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancelBtn = new System.Windows.Controls.Button { Content = "Cancel", Width = 80, IsCancel = true };
        okBtn.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btnPanel.Children.Add(okBtn);
        btnPanel.Children.Add(cancelBtn);
        panel.Children.Add(btnPanel);
        win.Content = panel;

        if (win.ShowDialog() != true)
        {
            return null;
        }

        return isPassword ? passwordBox.Password : textBox.Text;
    }

    public static string PickSaveFile(string filter, string defaultFileName)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = filter,
            FileName = defaultFileName
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    public static string PickOpenFile(string filter)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = filter
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }
}
