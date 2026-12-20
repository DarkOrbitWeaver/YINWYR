using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;
using Windows.Security.Credentials.UI;
using Yinwyr.Core.Platform;

namespace Yinwyr.Desktop;

// Windows Hello for the device check before an export. The request belongs to the main window,
// so Windows draws the prompt over YINWYR and not over another app.
internal static class WindowsDeviceVerifier
{
    private const string NotReadyMessage = "Windows Hello isn't ready on this PC. Check it in Windows Settings, then try again.";

    public static async Task<DeviceVerificationResult> VerifyAsync(Window owner, string reason, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var availability = await UserConsentVerifier.CheckAvailabilityAsync().AsTask(ct);
            if (availability != UserConsentVerifierAvailability.Available)
                throw new DeviceVerificationUnavailableException(NotReadyMessage);

            var request = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ct.ThrowIfCancellationRequested();
                nint hwnd = owner.TryGetPlatformHandle()?.Handle ?? nint.Zero;
                if (hwnd == nint.Zero)
                    throw new DeviceVerificationUnavailableException("Windows Hello couldn't open from this window.");
                return UserConsentVerifierInterop.RequestVerificationForWindowAsync(hwnd, reason);
            });
            var result = await request.AsTask(ct);
            ct.ThrowIfCancellationRequested();
            return ToVerificationResult(result);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning($"Windows Hello could not open ({ex.GetType().Name}).");
            throw new DeviceVerificationUnavailableException(NotReadyMessage);
        }
    }

    private static DeviceVerificationResult ToVerificationResult(UserConsentVerificationResult result)
    {
        if (result == UserConsentVerificationResult.Verified) return DeviceVerificationResult.Verified;
        if (result == UserConsentVerificationResult.Canceled) return DeviceVerificationResult.Dismissed;
        if (result == UserConsentVerificationResult.RetriesExhausted)
            throw new DeviceVerificationUnavailableException("Windows Hello is locked after too many failed attempts. Try again later.");
        if (result == UserConsentVerificationResult.DeviceBusy)
            throw new DeviceVerificationUnavailableException("Windows Hello is busy. Try again in a moment.");
        throw new DeviceVerificationUnavailableException(NotReadyMessage);
    }

}
