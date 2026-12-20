using Android.App;
using Android.Content;
using Android.Hardware.Biometrics;
using Android.OS;
using Yinwyr.Core.Platform;

namespace Yinwyr.Android;

internal static class AndroidDeviceVerifier
{
    private const int Authenticators = (int)(BiometricManagerAuthenticators.BiometricStrong | BiometricManagerAuthenticators.DeviceCredential);
    private const string NotAvailableMessage = "Device verification isn't available on this phone right now.";
    private const string NoScreenLockMessage = "Set up a screen lock on this phone to save copies.";

    public static async Task<DeviceVerificationResult> VerifyAsync(Activity activity, string reason, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (activity.IsFinishing || activity.IsDestroyed) return DeviceVerificationResult.Dismissed;
        using var signal = new CancellationSignal();
        using var prompt = BuildPrompt(activity, reason);
        var outcome = new TaskCompletionSource<DeviceVerificationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callback = new ResultCallback(outcome);
        using var registration = ct.Register(() =>
        {
            outcome.TrySetCanceled(ct);
            CancelSignal(signal);
        });
        activity.RunOnUiThread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                if (activity.IsFinishing || activity.IsDestroyed)
                {
                    outcome.TrySetResult(DeviceVerificationResult.Dismissed);
                    return;
                }
                CheckAvailability(activity);
                prompt.Authenticate(signal, activity.MainExecutor!, callback);
            }
            catch (System.OperationCanceledException) when (ct.IsCancellationRequested) { outcome.TrySetCanceled(ct); }
            catch (DeviceVerificationUnavailableException ex) { outcome.TrySetException(ex); }
            catch (Java.Lang.Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Device verification could not start ({ex.GetType().Name}).");
                outcome.TrySetException(new DeviceVerificationUnavailableException(NotAvailableMessage));
            }
            finally { launched.TrySetResult(); }
        });
        await launched.Task;
        DeviceVerificationResult result = await outcome.Task;
        ct.ThrowIfCancellationRequested();
        GC.KeepAlive(callback);
        return result;
    }

    private static void CheckAvailability(Context context)
    {
        if (context.GetSystemService(Context.BiometricService) is not BiometricManager manager)
            throw new DeviceVerificationUnavailableException(NotAvailableMessage);
        var status = manager.CanAuthenticate(Authenticators);
        if (status == BiometricCode.Success) return;
        if (status == BiometricCode.ErrorNoneEnrolled)
            throw new DeviceVerificationUnavailableException(NoScreenLockMessage);
        throw new DeviceVerificationUnavailableException(NotAvailableMessage);
    }

    private static BiometricPrompt BuildPrompt(Activity activity, string reason)
    {
        try
        {
            return new BiometricPrompt.Builder(activity)
                .SetTitle("Verify to save a copy")!
                .SetDescription(reason)!
                .SetAllowedAuthenticators(Authenticators)!
                .Build()!;
        }
        catch (Java.Lang.Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Device verification prompt could not be built ({ex.GetType().Name}).");
            throw new DeviceVerificationUnavailableException(NotAvailableMessage);
        }
    }

    private static void CancelSignal(CancellationSignal signal)
    {
        try
        {
            signal.Cancel();
        }
        catch (Java.Lang.Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Device verification prompt could not be cancelled ({ex.GetType().Name}).");
        }
    }

    private sealed class ResultCallback(TaskCompletionSource<DeviceVerificationResult> outcome)
        : BiometricPrompt.AuthenticationCallback
    {
        public override void OnAuthenticationSucceeded(BiometricPrompt.AuthenticationResult? result)
        {
            if (result is not null) outcome.TrySetResult(DeviceVerificationResult.Verified);
            else outcome.TrySetException(new DeviceVerificationUnavailableException(NotAvailableMessage));
        }

        public override void OnAuthenticationError(BiometricErrorCode errorCode, Java.Lang.ICharSequence? message)
        {
            // Dismissal, or the system ending the prompt when the app leaves the screen, is not a failure.
            if (errorCode is BiometricErrorCode.Canceled or BiometricErrorCode.UserCanceled)
            {
                outcome.TrySetResult(DeviceVerificationResult.Dismissed);
                return;
            }
            outcome.TrySetException(new DeviceVerificationUnavailableException(DescribeError(errorCode)));
        }
    }

    private static string DescribeError(BiometricErrorCode errorCode) => errorCode switch
    {
        BiometricErrorCode.Lockout => "Too many failed attempts. Try again later.",
        BiometricErrorCode.LockoutPermanent => "Unlock this phone with its screen lock, then try again.",
        BiometricErrorCode.NoDeviceCredential or BiometricErrorCode.NoBiometrics => NoScreenLockMessage,
        _ => NotAvailableMessage
    };
}
