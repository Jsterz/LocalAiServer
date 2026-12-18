using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LocalAiServer.Services;

/// <summary>Applies the Windows title bar shade (dark or light) matching the active app theme.</summary>
public static class WindowTheme
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Sets the title bar for the current <see cref="ThemeManager.IsDark"/> state.</summary>
    public static void ApplyTitleBar(Window window) => SetDarkTitleBar(window, ThemeManager.IsDark);

    /// <summary>Re-applies the title bar shade to every open window after a theme switch.</summary>
    public static void ApplyToAllWindows()
    {
        var app = Application.Current;
        if (app is null) return;

        foreach (Window window in app.Windows)
        {
            try
            {
                ApplyTitleBar(window);
            }
            catch
            {
                // Best effort; a window whose handle is not ready yet is updated on SourceInitialized.
            }
        }
    }

    private static void SetDarkTitleBar(Window window, bool dark)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;

            var enabled = dark ? 1 : 0;
            if (DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeBefore20H1, ref enabled, sizeof(int));
            }
        }
        catch
        {
            // Older Windows builds simply keep the default title bar.
        }
    }
}
