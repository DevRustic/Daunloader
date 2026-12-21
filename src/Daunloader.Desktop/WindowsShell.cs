// Handles Windows tray commands, notifications, taskbar progress and startup registration.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Win32;

namespace Daunloader.Desktop;

[SupportedOSPlatform("windows")]
internal sealed class WindowsShell : IDisposable
{
    private const uint TrayMessage = 0x8000 + 42;
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly NamedWaitHandleOptions Scope = new() { CurrentUserOnly = true, CurrentSessionOnly = true };
    private readonly EventWaitHandle restoreSignal = new(false, EventResetMode.AutoReset, RestoreName(Environment.ProcessId), Scope);
    private RegisteredWaitHandle? restoreWait;
    private readonly uint explorerReady = RegisterWindowMessageW("TaskbarCreated");
    private readonly Window window;
    private IconData data;
    private ITaskbarList3? taskbar;
    private bool added;
    private int lastProgress = -3;

    public WindowsShell(Window window, IntPtr handle)
    {
        this.window = window;
        data.Size = (uint)Marshal.SizeOf<IconData>();
        data.Window = handle;
        data.Id = 1;
        data.Message = TrayMessage;
        data.Tip = "Daunloader";
        if (Environment.ProcessPath is { } executable)
        {
            // Use the executable's small icon at the system's current tray size.
            _ = ExtractIconExW(executable, 0, IntPtr.Zero, out data.Icon, 1);
        }
        Win32Properties.AddWndProcHookCallback(window, WindowMessage);
        restoreWait = ThreadPool.RegisterWaitForSingleObject(restoreSignal, (_, _) => Dispatcher.UIThread.Post(Restore),
            null, Timeout.Infinite, executeOnlyOnce: false);
    }

    private static string RestoreName(int id) => $"Daunloader.Restore.{id}";

    public static void RequestRestore()
    {
        // Tray windows can have no visible main handle. Target the process listening for this signal.
        using var current = Process.GetCurrentProcess();
        foreach (var candidate in Process.GetProcessesByName(current.ProcessName))
        {
            using (candidate)
            {
                if (candidate.Id == current.Id ||
                    !EventWaitHandle.TryOpenExisting(RestoreName(candidate.Id), Scope, out var signal)) continue;
                using (signal)
                {
                    _ = AllowSetForegroundWindow(candidate.Id);
                    signal.Set();
                }
            }
        }
    }

    public static bool StartsAtLogin => Registry.CurrentUser.OpenSubKey(RunKey) is { } key && Registered(key);

    private static bool Registered(RegistryKey key)
    {
        using (key)
        {
            return key.GetValue("Daunloader") as string == $"\"{Environment.ProcessPath}\"";
        }
    }

    public static void SetStartup(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
        {
            key.SetValue("Daunloader", $"\"{Environment.ProcessPath}\"");
        }
        else if (StartsAtLogin)
        {
            key.DeleteValue("Daunloader", throwOnMissingValue: false);
        }
    }

    public bool SetTray(bool show)
    {
        if (show && !added)
        {
            data.Flags = 1 | 2 | 4;
            added = Shell_NotifyIconW(0, ref data);
        }
        else if (!show && added)
        {
            _ = Shell_NotifyIconW(2, ref data);
            added = false;
        }

        return added;
    }

    public void Notify(string text)
    {
        if (SetTray(true))
        {
            data.Flags = 16;
            data.InfoTitle = "Daunloader";
            data.Info = text;
            data.InfoFlags = 1;
            _ = Shell_NotifyIconW(1, ref data);
        }
    }

    public void Progress(int percentage)
    {
        if (percentage == lastProgress)
        {
            return;
        }

        lastProgress = percentage;
        try
        {
            if (taskbar == null)
            {
                var type = Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11D0-958A-006097C9A090"), true)!;
                taskbar = (ITaskbarList3)Activator.CreateInstance(type)!;
                taskbar.HrInit();
            }

            taskbar.SetProgressState(data.Window, percentage switch { -2 => 0, -1 => 1, _ => 2 });
            if (percentage >= 0)
            {
                taskbar.SetProgressValue(data.Window, (ulong)percentage, 100);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or TypeLoadException)
        {
            // The shell is optional, for example during an Explorer restart.
            taskbar = null;
        }
    }

    private IntPtr WindowMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == TrayMessage && lParam.ToInt64() is 0x202 or 0x205 or 0x405)
        {
            handled = true;
            if (lParam.ToInt64() == 0x205)
            {
                Dispatcher.UIThread.Post(ShowTrayMenu);
            }
            else
            {
                Dispatcher.UIThread.Post(Restore);
            }
        }
        else if (message == explorerReady && explorerReady != 0)
        {
            lastProgress = -3;
            var restore = added;
            added = false;
            if (restore && !SetTray(true))
            {
                Dispatcher.UIThread.Post(Restore);
            }
        }

        return IntPtr.Zero;
    }

    private void Restore()
    {
        if (restoreWait == null) return;
        if (!window.IsVisible)
        {
            window.Show();
        }

        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        var active = window.OwnedWindows.LastOrDefault(dialog => dialog.IsVisible) ?? window;
        active.Activate();
    }

    private void ShowTrayMenu()
    {
        if (!GetCursorPos(out var cursor))
        {
            return;
        }

        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            Restore();
            return;
        }

        try
        {
            _ = AppendMenuW(menu, 0, 1, "Open Daunloader");
            _ = AppendMenuW(menu, 0, 2, "Exit Daunloader");
            _ = SetForegroundWindow(data.Window);
            var selected = TrackPopupMenu(menu, 0x100 | 0x02, cursor.X, cursor.Y, 0, data.Window, IntPtr.Zero);
            if (selected is 1 or 2)
            {
                Restore();
                if (selected == 2)
                {
                    window.Close();
                }
            }
        }
        finally
        {
            _ = DestroyMenu(menu);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetCursorPos(out CursorPoint point);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool AppendMenuW(IntPtr menu, uint flags, nuint id, string name);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr owner, IntPtr rect);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool DestroyMenu(IntPtr menu);

    public void Dispose()
    {
        restoreWait?.Unregister(null);
        restoreWait = null;
        restoreSignal.Dispose();
        SetTray(false);
        Win32Properties.RemoveWndProcHookCallback(window, WindowMessage);
        if (data.Icon != IntPtr.Zero)
        {
            _ = DestroyIcon(data.Icon);
            data.Icon = IntPtr.Zero;
        }

        if (taskbar != null)
        {
            Marshal.ReleaseComObject(taskbar);
            taskbar = null;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct IconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id, Flags, Message;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Timeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public IntPtr BalloonIcon;
    }

    // The inherited ITaskbarList and ITaskbarList2 slots precede ITaskbarList3.
    [ComImport, Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr window);
        void DeleteTab(IntPtr window);
        void ActivateTab(IntPtr window);
        void SetActiveAlt(IntPtr window);
        void MarkFullscreenWindow(IntPtr window, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr window, ulong completed, ulong total);
        void SetProgressState(IntPtr window, int state);
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool Shell_NotifyIconW(uint operation, ref IconData data);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint RegisterWindowMessageW(string name);

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint ExtractIconExW(string file, int index, IntPtr large, out IntPtr small, uint count);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool DestroyIcon(IntPtr icon);
}
