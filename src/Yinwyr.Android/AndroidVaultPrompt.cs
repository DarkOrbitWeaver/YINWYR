using System.Security.Cryptography;
using Android.App;
using Android.Hardware.Biometrics;
using Android.OS;
using Java.Security;
using Javax.Crypto;

namespace Yinwyr.Android;

internal sealed class AndroidVaultPrompt(Activity activity, AndroidVaultKeyProtector protector)
{
    public async Task<byte[]> WrapAsync(byte[] key, byte[] context, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var cipher = await Task.Run(protector.CreateWrapCipher, cancellation);
        await AuthorizeAsync(cipher, "Protect the vault key", cancellation);
        cancellation.ThrowIfCancellationRequested();
        return protector.WrapWithAuthorizedCipher(cipher, key, context);
    }

    public async Task<byte[]> UnwrapAsync(byte[] blob, byte[] context, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var cipher = await Task.Run(() => protector.CreateAuthorizedUnwrapCipher(blob), cancellation);
        await AuthorizeAsync(cipher, "Unlock the vault key", cancellation);
        cancellation.ThrowIfCancellationRequested();
        return protector.UnwrapWithAuthorizedCipher(cipher, blob, context);
    }

    private async Task AuthorizeAsync(Cipher cipher, string title, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (activity.IsFinishing || activity.IsDestroyed) throw new System.OperationCanceledException();
        using var signal = new CancellationSignal();
        using var crypto = new BiometricPrompt.CryptoObject(cipher);
        using var prompt = new BiometricPrompt.Builder(activity)
            .SetTitle(title)!
            .SetAllowedAuthenticators(AndroidVaultKeyProtector.Authenticators)!
            .Build()!;
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callback = new ResultCallback(cipher, result);
        using var registration = cancellation.Register(() =>
        {
            result.TrySetCanceled(cancellation);
            signal.Cancel();
        });
        prompt.Authenticate(crypto, signal, activity.MainExecutor!, callback);
        await result.Task;
        GC.KeepAlive(callback);
    }

    private sealed class ResultCallback(Cipher expected, TaskCompletionSource result)
        : BiometricPrompt.AuthenticationCallback
    {
        public override void OnAuthenticationSucceeded(BiometricPrompt.AuthenticationResult? response)
        {
            if (response?.CryptoObject?.Cipher is not Cipher authorized || !expected.Equals(authorized))
                result.TrySetException(new CryptographicException("Authentication did not authorize the requested operation."));
            else
                result.TrySetResult();
        }

        public override void OnAuthenticationError(BiometricErrorCode code, Java.Lang.ICharSequence? message)
        {
            if ((int)code is 5 or 10 or 13) result.TrySetCanceled();
            else result.TrySetException(new CryptographicException("Device authentication unavailable."));
        }
    }

    public static async Task<string> CheckAsync(Activity activity, CancellationToken cancellation)
    {
        string alias = "yinwyr_check_" + Guid.NewGuid().ToString("N");
        var probe = new AndroidVaultPrompt(activity, new AndroidVaultKeyProtector(alias));
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] context = RandomNumberGenerator.GetBytes(32);
        byte[]? opened = null;
        try
        {
            var blob = await probe.WrapAsync(key, context, cancellation);
            opened = await probe.UnwrapAsync(blob, context, cancellation);
            if (!CryptographicOperations.FixedTimeEquals(key, opened)) throw new CryptographicException();
            return "This device protected and unlocked a temporary key. Account access remains disabled.";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (opened is not null) CryptographicOperations.ZeroMemory(opened);
            using var store = KeyStore.GetInstance("AndroidKeyStore")!;
            store.Load(null);
            store.DeleteEntry(alias);
        }
    }
}
