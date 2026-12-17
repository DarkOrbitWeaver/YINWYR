using Avalonia.Platform.Storage;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private void RequestAttachmentFile(string chatId, IStorageFile file)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments) return;
        BeginWorkspace(async ct =>
        {
            await using var source = await file.OpenReadAsync();
            ct.ThrowIfCancellationRequested();
            await lifecycle!.StageDirectFileAsync(chatId, file.Name, source, ct);
            await shell!.RefreshLocalWorkspaceAsync();
        });
    }

    private void RequestTextAttachmentReview(string chatId, string text)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments) return;
        BeginWorkspace(async ct =>
        {
            await lifecycle!.StageDirectTextDraftAsync(chatId, text, ct);
            await shell!.RefreshLocalWorkspaceAsync();
        });
    }

    private void RequestAttachmentSend(string peerId, string chatId, AttachmentDraft draft, string? originalText)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || !TryHex(peerId, 32, out var peer)) return;
        BeginWorkspace(async ct =>
        {
            var progress = new Progress<AttachmentProgress>(value => shell?.ShowAttachmentProgress(value));
            var result = await lifecycle!.SendDirectAttachmentAsync(peer, chatId, draft.Id, originalText, progress, ct);
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
            if (result.EventId.Length == 0 || result.State is MessageDeliveryState.Failed or MessageDeliveryState.Uncertain)
                shell.ShowOperationError(result.ErrorMessage ?? "Couldn’t confirm the file. Your draft remains local.");
        });
    }

    private void RequestAttachmentRemove(string chatId, AttachmentDraft draft)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments) return;
        BeginWorkspace(async ct =>
        {
            await lifecycle!.DiscardDirectAttachmentDraftAsync(chatId, draft.Id, ct);
            await shell!.RefreshLocalWorkspaceAsync();
        });
    }

    private void CancelAttachmentTransfer() => operationCancellation?.Cancel();
}
