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

    internal Task DebugListenForInboxAsync(CancellationToken ct)
    {
        if (!AccountAvailability.CanSendMessages || lifecycle is not { } service ||
            service.SessionExpiresAtUnixSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            return Task.CompletedTask;
        return service.ListenForInboxWakeAsync(async token =>
        {
            await Dispatcher.UIThread.InvokeAsync(() => DebugSyncAndRefreshAsync(service, token));
            // Each hint still starts a refresh. The pause keeps a burst from running them back to back.
            await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
        }, ct);
    }

    private async Task DebugSyncAndRefreshAsync(AccountLifecycle service, CancellationToken ct)
    {
        while (operation is { } busy)
            await busy.WaitAsync(ct);
        if (!CanUseWorkspace() || !ReferenceEquals(lifecycle, service) ||
            shell is not { } workspace || vault is not { } store)
            return;

        var peers = store.BuildWorkspaceSnapshot(false, true, summariesOnly: true).Conversations
            .Where(c => !c.IsArchived && c.Trust == FriendTrustState.Verified && c.PeerAccountId is not null)
            .Select(c => Convert.FromHexString(c.PeerAccountId!)).DistinctBy(Convert.ToHexString).ToArray();
        int received = 0;
        foreach (var peer in peers)
        {
            while (operation is { } active)
                await active.WaitAsync(ct);
            if (!CanUseWorkspace() || !ReferenceEquals(lifecycle, service)) return;
            received += await service.ReceiveDirectMessagesAsync(peer, ct);
        }
        ct.ThrowIfCancellationRequested();
        while (operation is { } pending)
            await pending.WaitAsync(ct);
        if (received > 0 && CanUseWorkspace() && ReferenceEquals(shell, workspace) && ReferenceEquals(lifecycle, service))
            await workspace.RefreshLocalWorkspaceAsync();
    }
}
#endif
