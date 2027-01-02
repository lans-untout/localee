using System;
using System.Windows;
using Microsoft.Win32;

namespace Localee.App.Services;

public static class DialogService
{
    public static bool ConfirmDestructive(string title, string details)
    {
        var dialog = CreateWindow();
        if (dialog is null)
        {
            return false;
        }

        dialog.ConfigureConfirm(
            title,
            details,
            "Continue",
            "Cancel",
            destructive: true,
            iconGlyph: "!",
            badgeBrushKey: "WarningBrush",
            defaultCancel: true,
            subtitle: "Confirmation required",
            detail: "Are you sure you want to proceed?");
        return dialog.ShowDialog() == true;
    }

    public static bool ConfirmHostKeyPin(string host, string algorithm, string fingerprint)
    {
        var dialog = CreateWindow();
        if (dialog is null)
        {
            return false;
        }

        dialog.ConfigureConfirm(
            "Pin SSH Host Key (TOFU)",
            $"First connection to '{host}'. Verify this fingerprint out-of-band before pinning it in workspace.json. Trust and pin this host key?",
            "Trust & pin",
            "Cancel",
            destructive: false,
            iconGlyph: "?",
            badgeBrushKey: "AccentBrush",
            defaultCancel: true,
            subtitle: host,
            detail: $"Algorithm: {algorithm}\r\nFingerprint: {fingerprint}");
        return dialog.ShowDialog() == true;
    }

    public static string PromptInput(string title, string prompt, string defaultValue = "", bool isPassword = false)
    {
        var dialog = CreateWindow();
        if (dialog is null)
        {
            return null;
        }

        dialog.ConfigurePrompt(title, prompt, defaultValue, isPassword);
        return dialog.ShowDialog() == true ? dialog.InputValue : null;
    }

    public static string PickSaveFile(string filter, string defaultFileName)
    {
        var dlg = new SaveFileDialog
        {
            Filter = filter,
            FileName = defaultFileName
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    public static string PickOpenFile(string filter)
    {
        var dlg = new OpenFileDialog
        {
            Filter = filter
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    private static AppDialogWindow CreateWindow()
    {
        if (Application.Current is null)
        {
            return null;
        }

        var owner = Application.Current.MainWindow;
        var dialog = new AppDialogWindow();
        if (owner is not null && owner.IsVisible)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        return dialog;
    }
}
