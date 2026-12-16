using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace LocalAiServer.Services;

/// <summary>
/// A single system-wide hotkey (Win32 RegisterHotKey) bound to a window handle.
/// The handle belongs to the main window, which lives on in the tray when hidden,
/// so the hotkey works whether or not the main window is visible.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int HotkeyId = 0xC001;
    private const int WmHotkey = 0x0312;

    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoReplace = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly IntPtr _hwnd;
    private readonly HwndSource? _source;
    private readonly Action _pressed;
    private string _currentGesture = "";
    private bool _registered;
    private bool _disposed;

    public GlobalHotkeyService(IntPtr hwnd, Action pressed)
    {
        _hwnd = hwnd;
        _pressed = pressed;
        _source = hwnd == IntPtr.Zero ? null : HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProcHook);
    }

    /// <summary>
    /// Replaces the registered hotkey with <paramref name="gesture"/> (empty = disabled).
    /// On failure the previous hotkey is restored and false is returned with an error message.
    /// </summary>
    public bool TryApply(string? gesture, out string error)
    {
        error = "";
        var previous = _currentGesture;

        UnregisterCurrent();

        if (string.IsNullOrWhiteSpace(gesture))
        {
            return true;
        }

        if (TryRegister(gesture, out error))
        {
            return true;
        }

        // Restore the previous hotkey so a failed change never leaves us with none.
        if (!string.IsNullOrWhiteSpace(previous))
        {
            _ = TryRegister(previous, out _);
        }

        return false;
    }

    private bool TryRegister(string gesture, out string error)
    {
        error = "";

        if (!HotkeyGesture.TryParse(gesture, out var modifiers, out var key))
        {
            error = $"\"{gesture}\" is not a valid hotkey. Use Ctrl, Alt or Win plus a key, e.g. \"{HotkeyGesture.DisplayFor(HotkeyGesture.DefaultGesture)}\".";
            return false;
        }

        var win32Modifiers = ModNoReplace | ToWin32Modifiers(modifiers);
        var virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);

        if (!RegisterHotKey(_hwnd, HotkeyId, win32Modifiers, virtualKey))
        {
            var ex = new Win32Exception(Marshal.GetLastWin32Error());
            error = $"Hotkey {HotkeyGesture.FormatDisplay(modifiers, key)} could not be registered ({ex.Message}). Another app may already be using it.";
            return false;
        }

        _currentGesture = gesture;
        _registered = true;
        return true;
    }

    private static uint ToWin32Modifiers(ModifierKeys modifiers)
    {
        uint result = 0;
        if ((modifiers & ModifierKeys.Alt) != 0) result |= ModAlt;
        if ((modifiers & ModifierKeys.Control) != 0) result |= ModControl;
        if ((modifiers & ModifierKeys.Shift) != 0) result |= ModShift;
        if ((modifiers & ModifierKeys.Windows) != 0) result |= ModWin;
        return result;
    }

    /// <summary>
    /// Temporarily unregisters without forgetting the gesture (used while the
    /// settings UI captures a new combination, so pressing the current one
    /// reaches the capture button instead of being swallowed as a hotkey).
    /// <see cref="Resume"/> re-registers it; <see cref="TryApply"/> supersedes it.
    /// </summary>
    public void Suspend()
    {
        if (!_registered) return;
        UnregisterHotKey(_hwnd, HotkeyId);
        _registered = false;
    }

    public void Resume()
    {
        if (_registered || string.IsNullOrWhiteSpace(_currentGesture)) return;
        _ = TryRegister(_currentGesture, out _);
    }

    private void UnregisterCurrent()
    {
        if (_registered) UnregisterHotKey(_hwnd, HotkeyId);
        _registered = false;
        _currentGesture = "";
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            _pressed?.Invoke();
            handled = true;
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        UnregisterCurrent();
        _source?.RemoveHook(WndProcHook);
    }
}
