using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Localee.App.Services;

public static class WindowThemeHelper
{
    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void ApplyTitleBarTheme(Window window, bool dark)
    {
        if (window is null)
        {
            return;
        }

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var value = dark ? 1 : 0;
        try
        {
            var result = DwmSetWindowAttribute(handle, 20, ref value, sizeof(int));
            if (result != 0)
            {
                _ = DwmSetWindowAttribute(handle, 19, ref value, sizeof(int));
            }
        }
        catch
        {
            // Older Windows builds may not support the immersive title bar attribute.
        }
    }
}
