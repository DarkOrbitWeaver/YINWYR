using Avalonia.Threading;
using Yinwyr.Core;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private readonly PeerAvatarCache peerAvatarCache = new();
    private readonly PresenceTracker presenceTracker = new();
    private DispatcherTimer? presenceTimer;
    private DispatcherTimer? pingTimer;
    private CancellationTokenSource? groupTypingSend;
    private bool groupTypingEnabled;
    private readonly Dictionary<string, DateTimeOffset> lastPingSentUtc = new(StringComparer.Ordinal);

    private void WireGroupAndPresenceShell(AppShellView target)
    {
        target.SetPeerAvatarSource(peerAvatarCache, LoadPeerAvatarBytes);
        target.NewGroupRequested += RequestCreateGroup;
        target.RenameGroupRequested += RequestRenameGroup;
        target.AddGroupMemberRequested += RequestAddGroupMember;
        target.RemoveGroupMemberRequested += RequestRemoveGroupMember;
        target.LeaveGroupRequested += RequestLeaveGroup;
        target.TypingChanged += RequestSendTyping;
        target.OnlineStatusVisibilityRequested += RequestOnlineStatusVisibility;
        target.TypingIndicatorsRequested += RequestTypingIndicators;
        target.GroupTypingIndicatorsRequested += RequestGroupTypingIndicators;

        if (presenceTimer is null)
        {
            presenceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            presenceTimer.Tick += (_, _) => RefreshVisiblePresence();
            presenceTimer.Start();
        }
        if (pingTimer is null)
        {
            pingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(180) };
            pingTimer.Tick += (_, _) => BroadcastPresencePings();
            pingTimer.Start();
        }
    }

    private void UnwireGroupAndPresenceShell(AppShellView closingShell)
    {
        closingShell.NewGroupRequested -= RequestCreateGroup;
        closingShell.RenameGroupRequested -= RequestRenameGroup;
        closingShell.AddGroupMemberRequested -= RequestAddGroupMember;
        closingShell.RemoveGroupMemberRequested -= RequestRemoveGroupMember;
        closingShell.LeaveGroupRequested -= RequestLeaveGroup;
        closingShell.TypingChanged -= RequestSendTyping;
        closingShell.OnlineStatusVisibilityRequested -= RequestOnlineStatusVisibility;
        closingShell.TypingIndicatorsRequested -= RequestTypingIndicators;
        closingShell.GroupTypingIndicatorsRequested -= RequestGroupTypingIndicators;
        groupTypingSend?.Cancel();
        groupTypingEnabled = false;
        presenceTimer?.Stop();
        presenceTimer = null;
        pingTimer?.Stop();
        pingTimer = null;
        lastPingSentUtc.Clear();
        peerAvatarCache.Clear();
        presenceTracker.Clear();
    }

    private (byte[] Bytes, long Revision)? LoadPeerAvatarBytes(string accountIdHex)
    {
        if (vault is not { } activeVault) return null;
        try
        {
            byte[] aid = Convert.FromHexString(accountIdHex);
            return activeVault.ReadPeerAvatar(aid);
        }
        catch (Exception ex) when (ex is FormatException or IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            return null;
        }
    }

    internal void HandleIncomingTyping(string chatId, string senderAccountId, bool isTyping)
    {
        presenceTracker.RecordTyping(chatId, senderAccountId, isTyping, DateTimeOffset.UtcNow);
        Dispatcher.UIThread.Post(RefreshVisiblePresence);
    }

    private void HandleIncomingGroupTyping(AccountLifecycle source, string chatId, string senderAccountId, long expiresAt)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!groupTypingEnabled || !ReferenceEquals(lifecycle, source) || !GroupTypingWorkspaceVisible()) return;
            var now = DateTimeOffset.UtcNow;
            var expiry = DateTimeOffset.FromUnixTimeSeconds(expiresAt);
            presenceTracker.RecordGroupTyping(chatId, senderAccountId, expiry, now);
            RefreshVisiblePresence();
        });
    }

    private bool GroupTypingWorkspaceVisible() =>
        !stopped && !stopping && locking is null && !pinLocked && !platformContentHidden &&
        shell is not null && ReferenceEquals(Content, shell) && isForeground?.Invoke() == true;

    public void SuspendGroupTyping()
    {
        groupTypingSend?.Cancel();
        presenceTracker.ClearGroupTyping();
        if (shell is not { } activeShell) return;
        foreach (var group in activeShell.CurrentSnapshot.Conversations)
            if (group.IsGroup) activeShell.SetPeerPresence(group.Id, null);
    }

    internal void HandleIncomingPresencePing(string senderAccountId)
    {
        presenceTracker.RecordPresencePing(senderAccountId, DateTimeOffset.UtcNow);
        Dispatcher.UIThread.Post(RefreshVisiblePresence);
    }

    internal void HandleIncomingProfileUpdate(string senderAccountId, long revision)
    {
        peerAvatarCache.Invalidate(senderAccountId);
        Dispatcher.UIThread.Post(() =>
        {
            if (!CanUseWorkspace() || shell is null) return;
            RefreshWorkspaceAfterBackgroundChange();
        });
    }

    private void BroadcastPresencePings()
    {
        if (!CanUseWorkspace() || pinLocked || signInNeeded || deviceRemoved || lifecycle is not { } activeLifecycle || shell is null) return;
        var now = DateTimeOffset.UtcNow;
        var snap = shell.CurrentSnapshot;
        if (!snap.IsOnline) return;
        _ = FlushGroupSendsAndRefreshAsync(activeLifecycle);
        foreach (var friend in snap.Friends)
        {
            if (friend.Trust != FriendTrustState.Verified) continue;
            if (lastPingSentUtc.TryGetValue(friend.Id, out var prev) && (now - prev).TotalSeconds < 150) continue;
            lastPingSentUtc[friend.Id] = now;
            byte[] peerId;
            try { peerId = Convert.FromHexString(friend.Id); }
            catch (FormatException) { continue; }
            _ = Task.Run(() => activeLifecycle.SendPresencePingAsync(peerId, CancellationToken.None));
        }
    }

    private void RefreshVisiblePresence()
    {
        if (shell is null || stopped || stopping) return;
        var snap = shell.CurrentSnapshot;
        var now = DateTimeOffset.UtcNow;
        bool showGroupTyping = groupTypingEnabled && GroupTypingWorkspaceVisible();
        bool showDirectPresence = CanUseWorkspace();
        foreach (var conv in snap.Conversations)
        {
            if (conv.IsSelfConversation) continue;
            if (conv.IsGroup)
            {
                string? typing = showGroupTyping
                    ? presenceTracker.DescribeGroupTyping(conv.Id, conv.Members, now) : null;
                shell.SetPeerPresence(conv.Id, typing);
            }
            else if (showDirectPresence)
            {
                string? status = presenceTracker.IsAnyoneTyping(conv.Id, now, out _)
                    ? "typing..." : presenceTracker.DescribePresence(conv.ContactId, now);
                shell.SetPeerPresence(conv.Id, status);
            }
        }
    }

    private void RequestCreateGroup(string title, IReadOnlyList<string> memberHexIds)
    {
        if (!CanUseWorkspace() || vault is not { } activeVault) return;
        BeginWorkspace(async ct =>
        {
            var ids = new List<byte[]>();
            foreach (string hex in memberHexIds)
            {
                try { ids.Add(Convert.FromHexString(hex)); }
                catch (FormatException) { }
            }
            if (ids.Count == 0) return;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string chatId = await Task.Run(() => activeVault.CreateLocalGroup(title, ids, now, notifyMembers: true), ct);
            if (lifecycle is { } lc) _ = FlushGroupSendsAndRefreshAsync(lc);
            if (!ct.IsCancellationRequested && shell is not null)
            {
                await shell.RefreshLocalWorkspaceAsync();
                shell.SelectConversation(chatId);
            }
        });
    }

    private void RequestRenameGroup(string chatId, string newTitle)
    {
        if (!CanUseWorkspace() || vault is not { } activeVault) return;
        BeginWorkspace(async ct =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await Task.Run(() => activeVault.RenameLocalGroup(chatId, newTitle, now), ct);
            if (lifecycle is { } lc) _ = FlushGroupSendsAndRefreshAsync(lc);
            if (!ct.IsCancellationRequested && shell is not null) await shell.RefreshLocalWorkspaceAsync();
        });
    }

    private void RequestAddGroupMember(string chatId, string memberHexId)
    {
        if (!CanUseWorkspace() || vault is not { } activeVault) return;
        BeginWorkspace(async ct =>
        {
            byte[] aid = Convert.FromHexString(memberHexId);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await Task.Run(() => activeVault.AddLocalGroupMembers(chatId, [aid], now), ct);
            if (lifecycle is { } lc) _ = FlushGroupSendsAndRefreshAsync(lc);
            if (!ct.IsCancellationRequested && shell is not null) await shell.RefreshLocalWorkspaceAsync();
        });
    }

    private void RequestRemoveGroupMember(string chatId, string memberHexId)
    {
        if (!CanUseWorkspace() || vault is not { } activeVault) return;
        BeginWorkspace(async ct =>
        {
            byte[] aid = Convert.FromHexString(memberHexId);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            // The new roster is queued for the removed person and everyone who stays.
            await Task.Run(() => activeVault.RemoveLocalGroupMember(chatId, aid, now), ct);
            if (lifecycle is { } lc) _ = FlushGroupSendsAndRefreshAsync(lc);
            if (!ct.IsCancellationRequested && shell is not null) await shell.RefreshLocalWorkspaceAsync();
        });
    }

    private void RequestLeaveGroup(string chatId)
    {
        if (!CanUseWorkspace() || vault is not { } activeVault) return;
        BeginWorkspace(async ct =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            bool left = await Task.Run(() => activeVault.LeaveLocalGroup(chatId, now), ct);
            if (left && lifecycle is { } lc && !signInNeeded && !deviceRemoved)
                _ = FlushGroupSendsAndRefreshAsync(lc);
            if (!ct.IsCancellationRequested && shell is not null) await shell.RefreshLocalWorkspaceAsync();
        });
    }

    private Task groupFlushTask = Task.CompletedTask;
    private CancellationTokenSource? groupFlushCancellation;
    private bool groupFlushRequested;

    private Task FlushGroupSendsAndRefreshAsync(AccountLifecycle activeLifecycle)
    {
        if (!AccountAvailability.CanSendMessages || pinLocked || platformContentHidden || signInNeeded || deviceRemoved ||
            !ReferenceEquals(lifecycle, activeLifecycle) || !HasServiceSession()) return Task.CompletedTask;
        groupFlushRequested = true;
        if (groupFlushTask.IsCompleted)
        {
            groupFlushCancellation = new CancellationTokenSource();
            groupFlushTask = RunGroupFlushAsync(activeLifecycle, groupFlushCancellation);
        }
        return groupFlushTask;
    }

    private async Task RunGroupFlushAsync(AccountLifecycle activeLifecycle, CancellationTokenSource cancellation)
    {
        await Task.Yield();
        try
        {
            bool changed = false;
            while (!cancellation.IsCancellationRequested && !pinLocked && ReferenceEquals(activeLifecycle, lifecycle))
            {
                groupFlushRequested = false;
                GroupSendFlushResult result;
                do
                {
                    result = await Task.Run(() => activeLifecycle.FlushPendingGroupSendsWithResultAsync(cancellation.Token),
                        cancellation.Token);
                    changed |= result.WorkspaceChanged;
                }
                while (result.Processed > 0 && !cancellation.IsCancellationRequested && !pinLocked &&
                    ReferenceEquals(activeLifecycle, lifecycle));
                if (changed && ReferenceEquals(activeLifecycle, lifecycle) && shell is { } workspace && !pinLocked)
                {
                    changed = false;
                    await workspace.RefreshLocalWorkspaceAsync();
                }
                if (!groupFlushRequested) break;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or Microsoft.Data.Sqlite.SqliteException)
        {
            System.Diagnostics.Trace.TraceWarning($"Group send retry stopped ({ex.GetType().Name}).");
        }
        finally
        {
            if (ReferenceEquals(groupFlushCancellation, cancellation)) groupFlushCancellation = null;
            cancellation.Dispose();
        }
    }

    private void RequestSendTyping(string chatId, bool isTyping)
    {
        if (!CanUseWorkspace() || vault is not { } activeVault) return;
        if (lifecycle is not { } activeLifecycle || signInNeeded || deviceRemoved || shell is null) return;
        var conv = shell.CurrentSnapshot.Conversations.FirstOrDefault(c => c.Id == chatId);
        if (conv is null || conv.IsSelfConversation) return;
        if (conv.IsGroup)
        {
            if (isTyping && groupTypingEnabled && groupTypingSend is null && GroupTypingWorkspaceVisible() &&
                shell.CurrentSnapshot.IsOnline && shell.ChatVisible && shell.SelectedConversationId == chatId)
                _ = SendGroupTypingAsync(activeLifecycle, chatId);
            return;
        }
        if (string.IsNullOrEmpty(conv.PeerAccountId)) return;
        try
        {
            if (!activeVault.ReadPrivacyPreferences().ShowTypingIndicators) return;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            return;
        }
        try
        {
            byte[] peerId = Convert.FromHexString(conv.PeerAccountId);
            _ = Task.Run(() => activeLifecycle.SendTypingIndicatorAsync(peerId, isTyping, CancellationToken.None));
        }
        catch (FormatException) { }
    }

    private async Task SendGroupTypingAsync(AccountLifecycle activeLifecycle, string chatId)
    {
        using var request = new CancellationTokenSource();
        groupTypingSend = request;
        try { await activeLifecycle.SendGroupTypingIndicatorAsync(chatId, request.Token); }
        finally { groupTypingSend = null; }
    }

    private void RequestOnlineStatusVisibility(OnlineStatusVisibility visibility)
    {
        if (!CanUseWorkspace() || vault is null || shell is null) return;
        try
        {
            vault.SetOnlineStatusVisibility(visibility);
            PresentPrivacy(vault.ReadPrivacyPreferences());
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            shell.ShowOperationError("Couldn't save the online status setting.");
            shell.RefreshPrivacy();
        }
    }

    private void RequestTypingIndicators(bool enabled)
    {
        if (!CanUseWorkspace() || vault is null || shell is null) return;
        try
        {
            vault.SetShowTypingIndicators(enabled);
            PresentPrivacy(vault.ReadPrivacyPreferences());
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            shell.ShowOperationError("Couldn't save the typing indicator setting.");
            shell.RefreshPrivacy();
        }
    }

    private void RequestGroupTypingIndicators(bool enabled)
    {
        if (!AccountLifecycle.GroupTypingAvailable || !CanUseWorkspace() || vault is null || shell is null) return;
        try
        {
            vault.SetShowGroupTypingIndicators(enabled);
            PresentPrivacy(vault.ReadPrivacyPreferences());
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            shell.ShowOperationError("Couldn't save the group typing setting.");
            shell.RefreshPrivacy();
        }
    }
}
