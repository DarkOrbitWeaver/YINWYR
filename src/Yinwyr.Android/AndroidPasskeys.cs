using Android.App;
using Android.Content.PM;
using Android.OS;
using AndroidX.Credentials;
using System.Security.Cryptography;
using Yinwyr.Core;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Transport;

namespace Yinwyr.Android;

internal sealed class AndroidPasskeys(Activity activity, string origin) : IAccountPasskeys
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static IAccountPasskeys? TryCreate(Activity activity)
    {
        string? expected = AccountServiceConfiguration.AndroidOrigin;
        if (expected is null || AccountServiceConfiguration.Origin is null) return null;
        var info = activity.PackageManager?.GetPackageInfo(activity.PackageName!, PackageInfoFlags.SigningCertificates);
        var signers = info?.SigningInfo?.GetApkContentsSigners();
        if (signers is not { Length: 1 }) return null;
        byte[]? cert = signers[0].ToByteArray();
        if (cert is null) return null;
        string actual = "android:apk-key-hash:" + NativePasskeyJson.Base64Url(SHA256.HashData(cert));
        return actual == expected ? new AndroidPasskeys(activity, actual) : null;
    }

    public async Task<PasskeyCreation> CreateAsync(string rpId, byte[] accountId, string handle, byte[] challenge, CancellationToken ct)
    {
        string result = await RunAsync(NativePasskeyJson.CreationOptions(rpId, accountId, handle, challenge), true, ct);
        ct.ThrowIfCancellationRequested();
        try { return NativePasskeyJson.ReadCreation(result, rpId, origin, challenge); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or KeyNotFoundException or InvalidDataException or OverflowException)
        { throw new CryptographicException("Invalid passkey creation response.", ex); }
    }

    public async Task<PasskeyAssertion> AssertAsync(string rpId, byte[] credentialId, byte[] challenge, CancellationToken ct)
    {
        string result = await RunAsync(NativePasskeyJson.AssertionOptions(rpId, credentialId, challenge), false, ct);
        ct.ThrowIfCancellationRequested();
        try { return NativePasskeyJson.ReadAssertion(result, rpId, origin, credentialId, challenge); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or KeyNotFoundException or InvalidDataException or OverflowException)
        { throw new CryptographicException("Invalid passkey assertion response.", ex); }
    }

    private async Task<string> RunAsync(string request, bool creation, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            using var signal = new CancellationSignal();
            var completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = ct.Register(() =>
            {
                completed.TrySetCanceled(ct);
                try { signal.Cancel(); } catch (Java.Lang.Exception) { }
            });
            var callback = new Callback(completed);
            var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            activity.RunOnUiThread(() =>
            {
                try
                {
                    if (ct.IsCancellationRequested || activity.IsDestroyed || activity.IsFinishing)
                    { completed.TrySetCanceled(); return; }
                    var manager = CredentialManager.Create(activity);
                    if (creation)
                        manager.CreateCredentialAsync(activity, new CreatePublicKeyCredentialRequest(request), signal, activity.MainExecutor!, callback);
                    else
                        manager.GetCredentialAsync(activity, new GetCredentialRequest.Builder()
                            .AddCredentialOption(new GetPublicKeyCredentialOption(request)).Build(), signal, activity.MainExecutor!, callback);
                }
                catch (Java.Lang.Exception)
                { completed.TrySetException(new CryptographicException("Android credential provider unavailable.")); }
                finally { launched.TrySetResult(); }
            });
            await launched.Task;
            string result = await completed.Task;
            GC.KeepAlive(callback);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        finally { Gate.Release(); }
    }

    private sealed class Callback(TaskCompletionSource<string> result) : Java.Lang.Object, ICredentialManagerCallback
    {
        public void OnError(Java.Lang.Object e)
        {
            if (e.Class?.Name is "androidx.credentials.exceptions.GetCredentialCancellationException" or
                "androidx.credentials.exceptions.CreateCredentialCancellationException")
                result.TrySetCanceled();
            else result.TrySetException(new CryptographicException("Android passkey ceremony did not complete."));
        }
        public void OnResult(Java.Lang.Object? value)
        {
            string? json = value switch
            {
                CreatePublicKeyCredentialResponse created => created.RegistrationResponseJson,
                GetCredentialResponse { Credential: PublicKeyCredential asserted } => asserted.AuthenticationResponseJson,
                _ => null
            };
            if (json is null) result.TrySetException(new CryptographicException("Unexpected Android credential type."));
            else result.TrySetResult(json);
        }
    }
}
