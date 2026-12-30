using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;

namespace Yinwyr.Desktop;

internal readonly record struct DesktopPreferences(bool KeepInTrayOnClose = true, bool StartWithWindows = false);

[SupportedOSPlatform("windows")]
internal static class DesktopPreferencesStore
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "YINWYR";

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YINWYR", "desktop-prefs.json");

    internal static DesktopPreferences Load()
    {
        bool closeToTray = true;
        try
        {
            if (File.Exists(FilePath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
                if (doc.RootElement.TryGetProperty("keepInTrayOnClose", out var prop) &&
                    prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    closeToTray = prop.GetBoolean();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            closeToTray = true;
        }
        bool startWithWindows = ReadStartupEnabled();
        // The Run value holds a full exe path. Re-point it at this build so an install
        // that moved does not leave startup silently broken.
        if (startWithWindows) ApplyStartupEnabled(true);
        return new DesktopPreferences(closeToTray, startWithWindows);
    }

    internal static void Save(DesktopPreferences prefs)
    {
        try
        {
            string dir = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(dir);
            string json = $"{{\"keepInTrayOnClose\":{(prefs.KeepInTrayOnClose ? "true" : "false")}}}";
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        ApplyStartupEnabled(prefs.StartWithWindows);
    }

    private static bool ReadStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch { return false; }
    }

    private static void ApplyStartupEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null) return;
            if (!enabled)
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
                return;
            }
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe))
                key.SetValue(RunValueName, $"\"{exe}\" --tray");
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"Startup registration failed: {ex.GetType().Name}."); }
    }
}

[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsTrayIcon : IDisposable
{
    private const uint WmAppTray = 0x8001;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint NimAdd = 0x00000000;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmRightButton = 0x0002;
    private const int CmdOpen = 1;
    private const int CmdExit = 2;

    private static WindowsTrayIcon? active;
    private static uint taskbarCreatedMessage;
    private readonly Action onOpen;
    private readonly Action onExit;
    private readonly string tooltip;
    private Thread? thread;
    private nint hwnd;
    private nint iconHandle;
    private bool added;
    private bool disposed;
    private readonly ManualResetEventSlim ready = new(false);

    internal WindowsTrayIcon(string tooltip, Action onOpen, Action onExit)
    {
        this.tooltip = tooltip;
        this.onOpen = onOpen;
        this.onExit = onExit;
        active = this;
        taskbarCreatedMessage = RegisterTaskbarMessage();
        thread = new Thread(MessageLoop) { IsBackground = true, Name = "YinwyrTray" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));
    }

    // Explorer broadcasts this when it restarts. If the call is unavailable the icon still
    // works, it just cannot come back on a shell restart.
    private static uint RegisterTaskbarMessage()
    {
        try { return RegisterWindowMessageW("TaskbarCreated"); }
        catch (EntryPointNotFoundException) { return 0; }
    }

    private void MessageLoop()
    {
        try
        {
            nint hInst = GetModuleHandleW(0);
            fixed (char* cls = "YinwyrTrayHost")
            {
                var wc = new WndClassW
                {
                    WndProc = &WndProc,
                    Instance = hInst,
                    ClassName = cls
                };
                RegisterClassW(in wc);
                hwnd = CreateWindowExW(0, cls, cls, 0, 0, 0, 0, 0, (nint)(-3), 0, hInst, 0);
            }
            if (hwnd == 0) return;

            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                nint large = 0, small = 0;
                if (ExtractIconExW(exe, 0, &large, &small, 1) > 0)
                {
                    iconHandle = small != 0 ? small : large;
                    if (small != 0 && large != 0) DestroyIcon(large);
                }
            }
            if (iconHandle == 0) iconHandle = LoadIconW(0, 32512);
            AddIcon();
        }
        finally
        {
            ready.Set();
        }

        if (hwnd == 0) return;
        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            TranslateMessage(in msg);
            DispatchMessageW(in msg);
        }
    }

    // Explorer drops every tray icon when it restarts, so this runs again from WndProc.
    private void AddIcon()
    {
        if (hwnd == 0 || iconHandle == 0) return;
        var data = new NotifyIconDataW
        {
            CbSize = (uint)sizeof(NotifyIconDataW),
            HWnd = hwnd,
            UId = 1,
            UFlags = NifMessage | NifIcon | NifTip,
            UCallbackMessage = WmAppTray,
            HIcon = iconHandle
        };
        int length = Math.Min(tooltip.Length, 127);
        for (int i = 0; i < length; i++) data.SzTip[i] = tooltip[i];
        data.SzTip[length] = '\0';
        added = Shell_NotifyIconW(NimAdd, in data) != 0;
    }

    private void ShowContextMenu()
    {
        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            fixed (char* openText = "Open YINWYR", exitText = "Exit")
            {
                AppendMenuW(menu, MfString, CmdOpen, openText);
                AppendMenuW(menu, MfSeparator, 0, null);
                AppendMenuW(menu, MfString, CmdExit, exitText);
            }
            GetCursorPos(out var pt);
            SetForegroundWindow(hwnd);
            uint cmd = TrackPopupMenu(menu, TpmReturnCmd | TpmRightButton, pt.X, pt.Y, 0, hwnd, 0);
            PostMessageW(hwnd, 0, 0, 0);
            if (cmd == CmdOpen) onOpen();
            else if (cmd == CmdExit) onExit();
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint WndProc(nint hWnd, uint msg, nint wp, nint lp)
    {
        if (taskbarCreatedMessage != 0 && msg == taskbarCreatedMessage && active is { disposed: false } restarted)
        {
            restarted.AddIcon();
            return 0;
        }
        if (msg == WmAppTray && active is { disposed: false } self)
        {
            uint mouse = (uint)(lp & 0xFFFF);
            if (mouse is WmLButtonUp or WmLButtonDblClk) self.onOpen();
            else if (mouse == WmRButtonUp) self.ShowContextMenu();
            return 0;
        }
        if (msg == 0x0002)
        {
            PostQuitMessage(0);
            return 0;
        }
        return DefWindowProcW(hWnd, msg, wp, lp);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (added && hwnd != 0)
        {
            var data = new NotifyIconDataW { CbSize = (uint)sizeof(NotifyIconDataW), HWnd = hwnd, UId = 1 };
            Shell_NotifyIconW(NimDelete, in data);
            added = false;
        }
        if (hwnd != 0)
        {
            PostMessageW(hwnd, 0x0010, 0, 0);
            hwnd = 0;
        }
        if (iconHandle != 0)
        {
            DestroyIcon(iconHandle);
            iconHandle = 0;
        }
        if (ReferenceEquals(active, this)) active = null;
        ready.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointI { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam, LParam;
        public uint Time;
        public PointI Pt;
        public uint Private;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WndClassW
    {
        public uint Style;
        public delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint> WndProc;
        public int ClsExtra, WndExtra;
        public nint Instance, Icon, Cursor, Background;
        public char* MenuName, ClassName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconDataW
    {
        public uint CbSize;
        public nint HWnd;
        public uint UId;
        public uint UFlags;
        public uint UCallbackMessage;
        public nint HIcon;
        public fixed char SzTip[128];
        public uint DwState;
        public uint DwStateMask;
        public fixed char SzInfo[256];
        public uint UTimeoutOrVersion;
        public fixed char SzInfoTitle[64];
        public uint DwInfoFlags;
        public Guid GuidItem;
        public nint HBalloonIcon;
    }

    [DllImport("kernel32.dll")] private static extern nint GetModuleHandleW(nint name);
    [DllImport("shell32.dll")] private static extern int Shell_NotifyIconW(uint message, in NotifyIconDataW data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint ExtractIconExW(string file, int index, nint* large, nint* small, uint count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassW(in WndClassW wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint exStyle, char* cls, char* name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint hwnd, uint msg, nint wp, nint lp);
    [DllImport("user32.dll")] private static extern int GetMessageW(out Msg msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern int TranslateMessage(in Msg msg);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(in Msg msg);
    [DllImport("user32.dll")] private static extern int PostMessageW(nint hwnd, uint msg, nint wp, nint lp);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern nint LoadIconW(nint inst, nint name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern int DestroyIcon(nint hIcon);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int AppendMenuW(nint menu, uint flags, nuint id, char* text);
    [DllImport("user32.dll")] private static extern int DestroyMenu(nint menu);
    [DllImport("user32.dll")] private static extern int GetCursorPos(out PointI pt);
    [DllImport("user32.dll")] private static extern int SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);
}
