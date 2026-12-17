using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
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
