#if DEBUG
using Yinwyr.Core.Identity;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    internal bool DebugHasVault => Store().Presence == VaultPresence.Present;
    internal AppShellView? DebugShell => shell;
    internal AccountLifecycle? DebugLifecycle => lifecycle;
    internal EncryptedVault? DebugVault => vault;

    internal void DebugStartOpen() => Begin(OpenAsync);

    internal Task<bool> DebugConfirmRecoveryAsync(string record, CancellationToken ct = default) => ConfirmRecoveryAsync(record, ct);

    internal void DebugStartEnroll(string handle, string displayName, string password) =>
        Begin(ct => EnrollAsync(handle, displayName, password, ct));
}
#endif
