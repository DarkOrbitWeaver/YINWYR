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

    public static bool TrySetCaptureExclusion(Window window)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var handle = window.TryGetPlatformHandle()?.Handle ?? nint.Zero;
        if (handle == nint.Zero)
            return false;

        return OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) &&
            SetWindowDisplayAffinity(handle, WdaExcludeFromCapture) &&
            GetWindowDisplayAffinity(handle, out uint affinity) && affinity == WdaExcludeFromCapture;
    }

    public static bool TryRegisterLockNotifications(Window window, Action locked)
    {
        nint hwnd = window.TryGetPlatformHandle()?.Handle ?? nint.Zero;
        if (hwnd == nint.Zero || !WTSRegisterSessionNotification(hwnd, 0)) return false;

        nint Hook(nint h, uint msg, nint wParam, nint lParam, ref bool handled)
        {
            // Lock, logoff, session disconnect, suspend and resume all retire
            // the current unlock generation. Do not consume the native message.
            if ((msg == 0x02B1 && (long)wParam is 2 or 4 or 6 or 7) ||
                (msg == 0x0218 && (long)wParam is 4 or 7 or 18))
                locked();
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

    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSRegisterSessionNotification(nint hwnd, uint flags);

    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSUnRegisterSessionNotification(nint hwnd);

    internal static string CheckProtection()
    {
        bool available;
        try
        {
            available = WebAuthNIsUserVerifyingPlatformAuthenticatorAvailable(out int present) == 0 && present != 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            available = false;
        }

        return available
            ? "Windows Hello is available for service sign-in. Independent vault protection is not yet qualified."
            : "Windows did not report a platform authenticator. Independent vault protection is not yet qualified.";
    }

    internal static bool AnimationsEnabled() =>
        SystemParametersInfoW(0x1042, 0, out int enabled, 0) && enabled != 0;

    [LibraryImport("webauthn.dll")]
    private static partial int WebAuthNIsUserVerifyingPlatformAuthenticatorAvailable(out int available);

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
