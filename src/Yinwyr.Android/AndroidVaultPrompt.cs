using System.Security.Cryptography;
using Android.App;
using Android.Hardware.Biometrics;
using Android.OS;
using Java.Security;
using Javax.Crypto;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Platform;

namespace Yinwyr.Android;

internal sealed class AndroidVaultPrompt(Activity activity, AndroidVaultKeyProtector protector) : IVaultKeyProtector
{
    public PlatformQualificationReport ProbeQualification() => protector.ProbeQualification();

    public async Task<byte[]> WrapAsync(byte[] key, byte[] context, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            using var cipher = await Task.Run(protector.CreateWrapCipher, cancellation);
            await AuthorizeAsync(cipher, "Protect the vault key", cancellation);
            cancellation.ThrowIfCancellationRequested();
            return protector.WrapWithAuthorizedCipher(cipher, key, context);
        }
        catch (Java.Lang.Exception ex) { throw new CryptographicException("Hardware key protection failed.", ex); }
    }

    public async Task<byte[]> UnwrapAsync(byte[] blob, byte[] context, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            using var cipher = await Task.Run(() => protector.CreateAuthorizedUnwrapCipher(blob), cancellation);
            await AuthorizeAsync(cipher, "Unlock the vault key", cancellation);
            cancellation.ThrowIfCancellationRequested();
            byte[] opened = protector.UnwrapWithAuthorizedCipher(cipher, blob, context);
            if (cancellation.IsCancellationRequested)
            {
                CryptographicOperations.ZeroMemory(opened);
                cancellation.ThrowIfCancellationRequested();
            }
            return opened;
        }
        catch (Java.Lang.Exception ex) { throw new CryptographicException("Hardware key authorization failed.", ex); }
    }

    public Task DestroyAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        protector.DestroyKey();
        return Task.CompletedTask;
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
            try { signal.Cancel(); } catch (Java.Lang.Exception) { }
        });
        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        activity.RunOnUiThread(() =>
        {
            try
            {
                if (cancellation.IsCancellationRequested || activity.IsFinishing || activity.IsDestroyed)
                { result.TrySetCanceled(); return; }
                prompt.Authenticate(crypto, signal, activity.MainExecutor!, callback);
            }
            catch (Java.Lang.Exception) { result.TrySetException(new CryptographicException("Device authentication unavailable.")); }
            finally { launched.TrySetResult(); }
        });
        await launched.Task;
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
        var protector = new AndroidVaultKeyProtector(alias);
        var probe = new AndroidVaultPrompt(activity, protector);
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] context = RandomNumberGenerator.GetBytes(32);
        byte[]? opened = null;
        string tempDir = Path.Combine(activity.CacheDir!.AbsolutePath, "vault-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            var blob = await probe.WrapAsync(key, context, cancellation);
            var report = protector.ProbeQualification();
            opened = await probe.UnwrapAsync(blob, context, cancellation);
            if (!CryptographicOperations.FixedTimeEquals(key, opened)) throw new CryptographicException();

            // Verify native SQLite3MC encrypted vault open, write, integrity check, and fail-closed reopen on device.
            string dbPath = Path.Combine(tempDir, "probe.vault");
            using (var v = EncryptedVault.OpenOrCreate(dbPath, opened))
            {
                v.SaveDraft("probe", "ok", 1);
                if (!string.Equals(v.VerifyIntegrity(), "ok", StringComparison.OrdinalIgnoreCase))
                    throw new CryptographicException("SQLite3MC integrity check failed.");
            }
            using (var reopened = EncryptedVault.OpenExisting(dbPath, opened))
                if (!string.Equals(reopened.VerifyIntegrity(), "ok", StringComparison.OrdinalIgnoreCase))
                    throw new CryptographicException("SQLite3MC reopen integrity check failed.");
            string levelName = report.ProtectionKind.ToString();
            return $"Hardware key ({levelName}) and SQLite3MC vault check passed. Account access remains disabled.";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (opened is not null) CryptographicOperations.ZeroMemory(opened);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            using var store = KeyStore.GetInstance("AndroidKeyStore")!;
            store.Load(null);
            store.DeleteEntry(alias);
        }
    }
}