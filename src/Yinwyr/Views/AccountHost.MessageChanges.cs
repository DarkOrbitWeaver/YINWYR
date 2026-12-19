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
                shell.ShowOperationError(result.ErrorMessage ?? "Couldn’t confirm the forwarded attachment. Check the destination chat.");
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
                shell.ShowOperationError(result.ErrorMessage ?? "Couldn’t confirm the forwarded message. Check the destination chat.");
        });
    }

    private void RequestMessageEdit(string peerId, string chatId, string eventId, string body, MessageRevision revision)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendMessages || !TryHex(peerId, 32, out var peer)) return;
        BeginWorkspace(async ct =>
        {
            var result = await lifecycle!.EditDirectMessageAsync(peer, chatId, eventId, body, revision, ct);
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
            if (result.EventId.Length == 0 || result.State is MessageDeliveryState.Failed or MessageDeliveryState.Uncertain)
                shell.ShowOperationError(result.ErrorMessage ?? "Couldn’t confirm the edit. Check the saved message before retrying.");
            else
                shell.CompleteMessageEdit(chatId, eventId);
        });
    }

    private void RequestMessageWithdrawal(string peerId, string chatId, string eventId)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendMessages || !TryHex(peerId, 32, out var peer)) return;
        BeginWorkspace(async ct =>
        {
            var result = await lifecycle!.WithdrawDirectMessageAsync(peer, chatId, eventId, ct);
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
            if (result.EventId.Length == 0 || result.State is MessageDeliveryState.Failed or MessageDeliveryState.Uncertain)
                shell.ShowOperationError(result.ErrorMessage ?? "Couldn’t confirm the withdrawal. Check the message before retrying.");
        });
    }
}
