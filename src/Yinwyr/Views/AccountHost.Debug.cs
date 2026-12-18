#if DEBUG
using Avalonia.Threading;
using Yinwyr.Core;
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

    internal void DebugStartEnroll(string handle, string displayName) =>
        Begin(ct => EnrollAsync(handle, displayName, ct));

    internal Task DebugSyncAndRefreshAsync()
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendMessages) return Task.CompletedTask;
        return DebugSyncCoreAsync();
    }

    private async Task DebugSyncCoreAsync()
    {
        if (shell is null || vault is null || lifecycle is null) return;
        var peers = vault.BuildWorkspaceSnapshot(false, true, summariesOnly: true).Conversations
            .Where(c => !c.IsArchived && c.Trust == FriendTrustState.Verified && c.PeerAccountId is not null)
            .Select(c => Convert.FromHexString(c.PeerAccountId!)).DistinctBy(Convert.ToHexString).ToArray();
        int received = 0;
        foreach (var peer in peers)
        {
            try { received += await lifecycle.ReceiveDirectMessagesAsync(peer); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        }
        if (received > 0 && shell is not null)
            await Dispatcher.UIThread.InvokeAsync(() => shell.RefreshLocalWorkspaceAsync());
    }
}
#endif
