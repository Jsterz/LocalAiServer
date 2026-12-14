using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;

namespace LocalAiServer.Services;

/// <summary>
/// Briefly swallows the user's physical keyboard and mouse input system-wide
/// while one automated action burst (a click, typed text, a key press, a
/// scroll, see the PcTools action methods) is being sent, so a stray mouse
/// movement or keystroke cannot steal the click or change focus mid-burst.
/// The lock is held only for that burst (milliseconds); the user keeps full
/// control for the rest of an agent task (thinking, screenshots, waits).
/// ESC and ENTER stay live during a burst as emergency interrupts: they raise
/// <see cref="InterruptRequested"/> (the chat controller cancels the task)
/// and are swallowed so they do not also land in the app being automated.
///
/// Events injected by this app's own SendInput (click_at/type_text/…) carry
/// the INJECTED flag and always pass through, so the automation is never
/// blocked by its own lock. Hooks are installed on the UI thread (the message
/// pump) and belong to this process, so they are removed by the OS if the
/// app exits, a crash can never leave the user locked out.
/// </summary>
public static class InputLock
{
    /// <summary>Raised when ESC or ENTER is pressed physically while locked.</summary>
    public static event Action? InterruptRequested;

    public static bool IsActive { get; private set; }

    // Kept in typed fields so the delegates can never be garbage-collected
    // while the hooks are installed.
    private static readonly LowLevelHookProc KeyboardProc = KeyboardHookCallback;
    private static readonly LowLevelHookProc MouseProc = MouseHookCallback;
    private static IntPtr _keyboardHook;
    private static IntPtr _mouseHook;

    private delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);

    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;

    private const int WM_KEYDOWN = 0x0100;

    private const uint LLKHF_INJECTED = 0x10;
    private const uint LLMHF_INJECTED = 0x00000001;

    private const int VK_ESCAPE = 0x1B;
    private const int VK_RETURN = 0x0D;

    /// <summary>Installs the hooks (on the UI thread). No-op when already active; false when a hook could not be installed.</summary>
    public static bool Begin()
    {
        if (IsActive) return true;

        var app = Application.Current;
        if (app is not null && !app.Dispatcher.CheckAccess())
        {
            return app.Dispatcher.Invoke(() => Begin());
        }

        var module = GetModuleHandle(null);
        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, KeyboardProc, module, 0);
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, MouseProc, module, 0);

        if (_keyboardHook == IntPtr.Zero || _mouseHook == IntPtr.Zero)
        {
            EndInternal();
            return false;
        }

        IsActive = true;
        return true;
    }

    /// <summary>Removes the hooks. Safe to call when not active.</summary>
    public static void End()
    {
        if (!IsActive) return;

        var app = Application.Current;
        if (app is not null && !app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.Invoke(() => End());
            return;
        }

        EndInternal();
    }

    private static void EndInternal()
    {
        if (_keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        IsActive = false;
    }

    private static IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && wParam == (IntPtr)WM_KEYDOWN)
        {
            var data = Marshal.PtrToStructure<KeyboardHookStruct>(lParam);
            if ((data.Flags & LLKHF_INJECTED) == 0)
            {
                if (data.VkCode == VK_ESCAPE || data.VkCode == VK_RETURN)
                {
                    InterruptRequested?.Invoke();
                }
                return (IntPtr)1; // swallow every physical key while locked
            }
        }

        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private static IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var data = Marshal.PtrToStructure<MouseHookStruct>(lParam);
            if ((data.Flags & LLMHF_INJECTED) == 0)
            {
                return (IntPtr)1; // swallow every physical mouse event while locked
            }
        }

        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookStruct
    {
        public System.Drawing.Point Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr DwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}
