#if DEBUG
using System.Diagnostics;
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

    internal async Task<bool> DebugSyncAndRefreshAsync(CancellationToken ct)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendMessages ||
            lifecycle is not { } service || service.SessionExpiresAtUnixSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ||
            shell is not { } workspace || vault is not { } store)
            return false;

        var peers = store.BuildWorkspaceSnapshot(false, true, summariesOnly: true).Conversations
            .Where(c => !c.IsArchived && c.Trust == FriendTrustState.Verified && c.PeerAccountId is not null)
            .Select(c => Convert.FromHexString(c.PeerAccountId!)).DistinctBy(Convert.ToHexString).ToArray();
        int received = 0;
        foreach (var peer in peers)
        {
            ct.ThrowIfCancellationRequested();
            if (!CanUseWorkspace() || !ReferenceEquals(lifecycle, service)) break;
            try { received += await service.ReceiveDirectMessagesAsync(peer, ct); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
            {
                Trace.WriteLine($"Local Worker refresh failed ({ex.GetType().Name}).");
                break;
            }
        }
        ct.ThrowIfCancellationRequested();
        if (received > 0 && CanUseWorkspace() && ReferenceEquals(shell, workspace))
            await workspace.RefreshLocalWorkspaceAsync();
        return received > 0;
    }
}
#endif
