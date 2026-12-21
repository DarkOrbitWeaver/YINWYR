using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;

namespace Yinwyr.Desktop;

[SupportedOSPlatform("windows")]
public static partial class WindowsWindowSecurity
{
    private const uint WdaExcludeFromCapture = 0x00000011;
    private const uint LoadLibrarySearchApplicationDir = 0x00000200;
    private const uint LoadLibrarySearchSystem32 = 0x00000800;
    private const uint BaseSearchPathEnableSafeSearchMode = 0x00000001;
    private const uint BaseSearchPathPermanent = 0x00008000;
    private const int ProcessExtensionPointDisablePolicy = 6;
    private const int ProcessImageLoadPolicy = 10;
    private const uint DesktopReadObjects = 0x0001;
    private const int UoiName = 2;

    public static void ApplyProcessHardening()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Terminate immediately on heap corruption and block CWD DLL preloading.
        _ = HeapSetInformation(nint.Zero, 1, nint.Zero, 0);
        _ = SetSearchPathMode(BaseSearchPathEnableSafeSearchMode | BaseSearchPathPermanent);
        _ = SetDefaultDllDirectories(LoadLibrarySearchApplicationDir | LoadLibrarySearchSystem32);

        uint extFlags = 1; // DisableExtensionPoints
        _ = SetProcessMitigationPolicy(ProcessExtensionPointDisablePolicy, ref extFlags, sizeof(uint));

        uint imgFlags = 0b0011; // NoRemoteImages | NoLowMandatoryLabelImages
        _ = SetProcessMitigationPolicy(ProcessImageLoadPolicy, ref imgFlags, sizeof(uint));
    }

    public static bool SetCaptureExclusion(Window window, bool enabled)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var handle = window.TryGetPlatformHandle()?.Handle ?? nint.Zero;
        if (handle == nint.Zero)
            return false;

        uint affinity = enabled ? WdaExcludeFromCapture : 0;
        return OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) &&
            SetWindowDisplayAffinity(handle, affinity) &&
            GetWindowDisplayAffinity(handle, out uint actual) && actual == affinity;
    }

    public static bool TryRegisterLockNotifications(Window window, Action locked, Action unlocked)
    {
        nint hwnd = window.TryGetPlatformHandle()?.Handle ?? nint.Zero;
        if (hwnd == nint.Zero || !WTSRegisterSessionNotification(hwnd, 0)) return false;

        nint Hook(nint h, uint msg, nint wParam, nint lParam, ref bool handled)
        {
            // Session lock/disconnect/logoff and suspend hide the workspace.
            // Unlock/connect/logon and an unlocked resume restore it. Do not
            // consume the native message.
            long value = (long)wParam;
            if (msg == 0x02B1)
            {
                if (value is 2 or 4 or 6 or 7) locked();
                else if (value is 1 or 3 or 5 or 8) unlocked();
            }
            else if (msg == 0x0218)
            {
                if (value == 4) locked();
                else if ((value is 7 or 18) && IsInputDesktopUnlocked()) unlocked();
            }
            return nint.Zero;
        }

        Win32Properties.AddWndProcHookCallback(window, Hook);
        window.Closed += (_, _) =>
        {
            Win32Properties.RemoveWndProcHookCallback(window, Hook);
            _ = WTSUnRegisterSessionNotification(hwnd);
        };
        return true;
    }

    // Resume arrives while the lock screen may still be up. The input desktop
    // is the reliable local check: Winlogon means locked; any failure is locked.
    private static bool IsInputDesktopUnlocked()
    {
        nint desktop = OpenInputDesktop(0, false, DesktopReadObjects);
        if (desktop == nint.Zero) return false;
        const int nameBytes = 128 * sizeof(char);
        nint buffer = Marshal.AllocHGlobal(nameBytes);
        try
        {
            Marshal.Copy(new byte[nameBytes], 0, buffer, nameBytes);
            if (!GetUserObjectInformation(desktop, UoiName, buffer, nameBytes, out int needed) ||
                needed <= sizeof(char))
                return false;
            string? desktopName = Marshal.PtrToStringUni(buffer);
            return !string.IsNullOrEmpty(desktopName) &&
                !string.Equals(desktopName, "Winlogon", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            _ = CloseDesktop(desktop);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint OpenInputDesktop(uint dwFlags, [MarshalAs(UnmanagedType.Bool)] bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(nint hDesktop);

    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(nint hObj, int nIndex, nint pvInfo, int nLength, out int lpnLengthNeeded);

    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSRegisterSessionNotification(nint hwnd, uint flags);

    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSUnRegisterSessionNotification(nint hwnd);

    internal static bool AnimationsEnabled() =>
        SystemParametersInfoW(0x1042, 0, out int enabled, 0) && enabled != 0;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfoW(uint action, uint parameter, out int value, uint flags);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowDisplayAffinity(nint hwnd, uint dwAffinity);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowDisplayAffinity(nint hwnd, out uint affinity);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool HeapSetInformation(nint heapHandle, int heapInformationClass, nint heapInformation, nuint heapInformationLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDefaultDllDirectories(uint directoryFlags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetSearchPathMode(uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessMitigationPolicy(int mitigationPolicy, ref uint buffer, nuint length);
}
