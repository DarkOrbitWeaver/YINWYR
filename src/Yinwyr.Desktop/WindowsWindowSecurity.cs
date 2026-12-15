using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Yinwyr.Core.Platform;

namespace Yinwyr.Desktop;

[SupportedOSPlatform("windows")]
public static partial class WindowsWindowSecurity
{
    private const uint WdaNone = 0x00000000;
    private const uint WdaExcludeFromCapture = 0x00000011;

    public static bool TrySetCaptureExclusion(Window window, bool exclude)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var handle = window.TryGetPlatformHandle()?.Handle ?? nint.Zero;
        if (handle == nint.Zero)
            return false;

        return SetWindowDisplayAffinity(handle, exclude ? WdaExcludeFromCapture : WdaNone);
    }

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

        var report = new WindowsPlatformKeyGuard().ProbeQualification();
        if (report.SecurityLevel != HardwareSecurityLevel.WindowsTpmCngWithDpapi)
            return "Windows couldn’t protect a temporary key with the TPM. Account access remains disabled.";
        return available
            ? "The TPM check passed and Windows Hello is available. Unlocking the vault with Hello still needs verification."
            : "The TPM check passed. Windows didn’t report an available platform authenticator.";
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
}
