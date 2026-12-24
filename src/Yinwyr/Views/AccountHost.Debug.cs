#if DEBUG
using System.Security.Cryptography;
using Avalonia.Threading;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    internal bool DebugHasVault => Store().Presence == VaultPresence.Present;
    internal AppShellView? DebugShell => shell;
    internal AccountLifecycle? DebugLifecycle => lifecycle;
    internal EncryptedVault? DebugVault => vault;
    internal bool DebugIsContentPrivate => IsContentPrivate;
    internal bool DebugPlatformContentHidden => platformContentHidden;

    internal void DebugStartOpen() { if (shell is null && operation is null) Begin(DebugOpenAsync); }

    // Local profiles use a file protector instead of a device envelope.
    private async Task DebugOpenAsync(CancellationToken ct)
    {
        if (!CanSignInLocal()) throw new CryptographicException("Vault unlock is unavailable.");
        vault = await Store().OpenAsync(ct);
        ct.ThrowIfCancellationRequested();
        await OpenAfterVaultAsync(ct, fromDeviceKey: false);
    }

    internal Task<bool> DebugConfirmRecoveryAsync(string record, CancellationToken ct = default) => ConfirmRecoveryAsync(record, ct);

    internal async Task DebugRunCallDiagnosticsAsync(ICallMedia media)
    {
        while (ReferenceEquals(activeCall, media))
        {
            int tx = media.DebugTransmitFrames;
            int rx = media.DebugReceiveFrames;
            int fail = media.DebugDecryptFailures;
            Dispatcher.UIThread.Post(() => shell?.DebugUpdateCallDiagnostics(tx, rx, fail));
            try { await Task.Delay(250).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }
}
#endif
