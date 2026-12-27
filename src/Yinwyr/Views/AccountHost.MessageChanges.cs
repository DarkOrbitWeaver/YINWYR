using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private void RequestForwardAttachment(string peerId, string chatId, string sourceChatId, string eventId, AttachmentInfo info)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || !TryHex(peerId, 32, out var peer)) return;
        BeginWorkspace(async ct =>
        {
            var progress = new Progress<AttachmentProgress>(value => shell?.ShowAttachmentProgress(chatId, value));
            var result = await lifecycle!.ForwardDirectAttachmentAsync(peer, chatId, sourceChatId, eventId, info, progress, ct);
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
            if (result.EventId.Length == 0 || result.State is MessageDeliveryState.Failed or MessageDeliveryState.Uncertain)
                shell.ShowOperationError(result.ErrorMessage ?? "Couldn't confirm the forwarded attachment. Check the destination chat.");
        });
    }

    private void RequestForwardText(string peerId, string chatId, string sourceChatId, string eventId, string body)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendMessages || !TryHex(peerId, 32, out var peer)) return;
        BeginWorkspace(async ct =>
        {
            var result = await lifecycle!.ForwardDirectTextAsync(peer, chatId, sourceChatId, eventId, body, ct);
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
            if (result.EventId.Length == 0 || result.State is MessageDeliveryState.Failed or MessageDeliveryState.Uncertain)
                shell.ShowOperationError(result.ErrorMessage ?? "Couldn't confirm the forwarded message. Check the destination chat.");
        });
    }

    private void RequestMessageEdit(string peerId, string chatId, string eventId, string body, MessageRevision revision)
    {
        if (!CanUseWorkspace()) return;
        body = MessageText.Normalize(body);
        if (body.Length == 0) return;
        if (vault!.IsSavedConversation(chatId))
        {
            BeginWorkspace(async ct =>
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                bool saved = await Task.Run(() => vault.EditSavedMessage(chatId, eventId, body, revision, now), ct);
                ct.ThrowIfCancellationRequested();
                await shell!.RefreshLocalWorkspaceAsync();
                if (saved)
                {
                    shell.CompleteMessageEdit(chatId, eventId);
                    KickSavedDeviceSync();
                }
                else shell.ShowOperationError("The saved message changed before this edit was saved.");
            });
            return;
        }
        if (vault.IsGroupConversation(chatId))
        {
            bool canSend = AccountAvailability.CanSendMessages;
            if (!canSend) return;
            BeginWorkspace(async ct =>
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var (applied, order) = await Task.Run(() => vault.EditLocalGroupMessage(chatId, eventId, body, revision, now), ct);
                ct.ThrowIfCancellationRequested();
                await shell!.RefreshLocalWorkspaceAsync();
                if (!applied)
                {
                    shell.ShowOperationError("The message changed before this edit was saved.");
                    return;
                }
                shell.CompleteMessageEdit(chatId, eventId);
                if (lifecycle is { } lc && !signInNeeded && !deviceRemoved)
                    _ = Task.Run(() => lc.BroadcastGroupControlAsync(chatId, eventId, GroupMessageAction.Edit, body, order, now, CancellationToken.None));
            });
            return;
        }
        if (!AccountAvailability.CanSendMessages || !TryHex(peerId, 32, out var peer)) return;
        BeginWorkspace(async ct =>
        {
            var result = await lifecycle!.EditDirectMessageAsync(peer, chatId, eventId, body, revision, ct);
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
            if (result.EventId.Length == 0 || result.State is MessageDeliveryState.Failed or MessageDeliveryState.Uncertain)
                shell.ShowOperationError(result.ErrorMessage ?? "Couldn't confirm the edit. Check the message before trying again.");
            else
                shell.CompleteMessageEdit(chatId, eventId);
        });
    }

    private void KickSavedDeviceSync()
    {
        if (!HasServiceSession() || shell is null || shell.CurrentSnapshot.Devices.Count <= 1) return;
        _ = Task.Run(async () =>
        {
            if (await SynchronizeOwnDevicesAsync(CancellationToken.None) && CanUseWorkspace())
                Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = shell?.RefreshLocalWorkspaceAsync());
        });
    }

    private void RequestMessageWithdrawal(string peerId, string chatId, string eventId)
    {
        if (!CanUseWorkspace()) return;
        if (vault!.IsSavedConversation(chatId))
        {
            BeginWorkspace(async ct =>
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                bool saved = await Task.Run(() => vault.WithdrawSavedMessage(chatId, eventId, now), ct);
                ct.ThrowIfCancellationRequested();
                await shell!.RefreshLocalWorkspaceAsync();
                if (!saved) shell.ShowOperationError("The saved message is no longer available.");
                else KickSavedDeviceSync();
            });
            return;
        }
        if (vault.IsGroupConversation(chatId))
        {
            bool canSend = AccountAvailability.CanSendMessages;
            if (!canSend) return;
            BeginWorkspace(async ct =>
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                bool deleted = await Task.Run(() => vault.DeleteLocalGroupMessage(chatId, eventId, now), ct);
                ct.ThrowIfCancellationRequested();
                await shell!.RefreshLocalWorkspaceAsync();
                if (!deleted)
                {
                    shell.ShowOperationError("The message is no longer available.");
                    return;
                }
                if (lifecycle is { } lc && !signInNeeded && !deviceRemoved)
                    _ = Task.Run(() => lc.BroadcastGroupControlAsync(chatId, eventId, GroupMessageAction.Delete, "", now, now, CancellationToken.None));
            });
            return;
        }
        if (!AccountAvailability.CanSendMessages || !TryHex(peerId, 32, out var peer)) return;
        BeginWorkspace(async ct =>
        {
            var result = await lifecycle!.WithdrawDirectMessageAsync(peer, chatId, eventId, ct);
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
            if (result.EventId.Length == 0 || result.State is MessageDeliveryState.Failed or MessageDeliveryState.Uncertain)
                shell.ShowOperationError(result.ErrorMessage ?? "Couldn't confirm that the message was deleted. Check it before trying again.");
        });
    }
}
