using Avalonia.Platform.Storage;
using System.Security.Cryptography;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private void RequestAttachmentFile(string chatId, IStorageFile file)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments) { file.Dispose(); return; }
        BeginWorkspace(async ct =>
        {
            await using var source = await file.OpenReadAsync();
            ct.ThrowIfCancellationRequested();
            await lifecycle!.StageDirectFileAsync(chatId, file.Name, source, ct);
            await shell!.RefreshLocalWorkspaceAsync();
        }, file.Dispose);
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

    private void RequestAttachmentPreview(string chatId, string eventId)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments) return;
        BeginWorkspace(async ct =>
        {
            var info = await lifecycle!.GetDirectAttachmentInfoAsync(chatId, eventId, ct);
            if (info.Kind != AttachmentKind.Text && !(info.Kind == AttachmentKind.Image && AccountAvailability.CanPreviewImages) &&
                !(info.Kind == AttachmentKind.Sticker && AccountAvailability.CanUseStickers) &&
                !(info.Kind == AttachmentKind.Voice && AccountAvailability.CanUseVoiceNotes && voiceAudio is not null))
                throw new InvalidOperationException("The attachment preview is unavailable.");
            byte[] bytes = await lifecycle!.OpenDirectAttachmentAsync(chatId, eventId, ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (info.Kind == AttachmentKind.Voice)
                {
                    await ReviewVoiceNoteAsync(bytes, ct);
                    return;
                }
                if (info.Kind is AttachmentKind.Image or AttachmentKind.Sticker)
                {
                    if (info.Kind == AttachmentKind.Sticker) LocalSticker.ValidatePng(bytes);
                    await ReviewAttachmentImageAsync(info.Name, bytes, ct);
                    return;
                }
                attachmentPreviewActive = true;
                await shell!.ReviewAttachmentTextAsync(info.Name, bytes, ct);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        });
    }

    private async Task ReviewAttachmentImageAsync(string name, byte[] bytes, CancellationToken ct)
    {
        attachmentPreviewActive = true;
        try
        {
            using var decoded = await Task.Run(() => AttachmentImageDecoder.Decode(bytes, ct), ct);
            ct.ThrowIfCancellationRequested();
            using var view = new AttachmentImageView(name, decoded);
            decoded.Dispose();
            Content = view;
            await view.WaitForCloseAsync(ct);
        }
        finally
        {
            attachmentPreviewActive = false;
            if (!stopping && locking is null && shell is not null) Content = shell;
        }
    }

    private void RequestAttachmentExport(string chatId, string eventId, IStorageFile destination)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments) { destination.Dispose(); return; }
        BeginWorkspace(async ct =>
        {
            await ExportAttachmentAsync(chatId, eventId, destination, ct);
        }, destination.Dispose);
    }

    private async Task ExportAttachmentAsync(string chatId, string eventId, IStorageFile destination, CancellationToken ct)
    {
        // Export requires the independently held vault secret again, even while unlocked.
        var protector = new ExternalSecretVaultKeyProtector(
            token => PromptAsync("Verify export", "Enter your saved unlock key to export an unencrypted copy.", null, ParseSecret, token),
            hardware("vault"));
        await new ProtectedVault(directory, protector).VerifyUnlockAsync(vault!, ct);
        byte[] bytes = await lifecycle!.OpenDirectAttachmentAsync(chatId, eventId, ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            await using (var output = await destination.OpenWriteAsync())
            {
                if (output.CanSeek) { output.SetLength(0); output.Position = 0; }
                await output.WriteAsync(bytes, ct);
                await output.FlushAsync(ct);
            }
            if (!stopping && locking is null && shell is not null)
            {
                Content = shell;
                shell.ShowAttachmentSaved();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (!stopping && locking is null && shell is not null)
            {
                Content = shell;
                shell.ShowOperationError("Couldn’t finish saving. The chosen location may contain a partial copy.");
            }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
