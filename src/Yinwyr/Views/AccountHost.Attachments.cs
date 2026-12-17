using Avalonia.Platform.Storage;
using System.Security.Cryptography;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private void RequestAttachmentFiles(string chatId, IReadOnlyList<IStorageFile> files)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments)
        {
            DisposeDocumentFiles(files);
            return;
        }
        BeginWorkspace(ct => StageSelectedFilesAsync(chatId, files, ct), () => DisposeDocumentFiles(files));
    }

    private async Task StageSelectedFilesAsync(string chatId, IReadOnlyList<IStorageFile> files, CancellationToken ct)
    {
        shell!.GetDocumentTargetName(chatId, files.Count);
        var staged = new List<AttachmentDraft>(files.Count);
        string? failure = null;
        try
        {
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                await using var source = await file.OpenReadAsync();
                staged.Add(await lifecycle!.StageDirectFileAsync(chatId, file.Name, source, ct));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            ct.ThrowIfCancellationRequested();
            failure = staged.Count == 0 ? "Couldn’t add the selected files. Check their size and available draft space."
                : $"Added {staged.Count} of {files.Count} files. The rest couldn’t be added.";
        }
        await shell.RefreshLocalWorkspaceAsync();
        if (failure is not null) shell.ShowOperationError(failure);
        if (!AccountAvailability.CanPreviewImages) return;
        foreach (var draft in staged.Where(d => AttachmentPresentation.IsPreviewableImage(d.Info)))
        {
            ct.ThrowIfCancellationRequested();
            byte[] bytes = await lifecycle!.OpenDirectImageDraftAsync(chatId, draft.Id, ct);
            try { await ShowDraftThumbnailAsync(chatId, draft.Id, bytes, ct); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    private static void DisposeDocumentFiles(IReadOnlyList<IStorageFile> files)
    {
        foreach (var file in files) file.Dispose();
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

    private void RequestAttachmentSend(string peerId, string chatId, IReadOnlyList<AttachmentDraft> drafts, string? originalText)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || !TryHex(peerId, 32, out var peer) ||
            drafts.Count is < 1 or > AttachmentDraft.MaxFiles || drafts.Count > 1 && drafts.Any(d => !d.IsRegularFile)) return;
        BeginWorkspace(async ct =>
        {
            var progress = new Progress<AttachmentProgress>(value => shell?.ShowAttachmentProgress(value));
            foreach (var draft in drafts)
            {
                ct.ThrowIfCancellationRequested();
                var result = await lifecycle!.SendDirectAttachmentAsync(peer, chatId, draft.Id,
                    draft.IsTextDraft ? originalText : null, progress, ct);
                ct.ThrowIfCancellationRequested();
                await shell!.RefreshLocalWorkspaceAsync();
                if (result.EventId.Length == 0 || result.State is MessageDeliveryState.Failed or MessageDeliveryState.Uncertain)
                {
                    shell.ShowOperationError(result.ErrorMessage ?? "Couldn’t confirm the file. Unsent drafts remain local.");
                    break;
                }
            }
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

    private void RequestImageDraftReview(string chatId, AttachmentDraft draft)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || !AccountAvailability.CanPreviewImages ||
            draft.Info.Kind != AttachmentKind.Image) return;
        BeginWorkspace(async ct =>
        {
            byte[] bytes = await lifecycle!.OpenDirectImageDraftAsync(chatId, draft.Id, ct);
            try
            {
                await ReviewAttachmentImageAsync(draft.Info.Name, bytes, ct);
                await ShowDraftThumbnailAsync(chatId, draft.Id, bytes, ct);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        });
    }

    private async Task ShowDraftThumbnailAsync(string chatId, Guid id, byte[] bytes, CancellationToken ct)
    {
        try
        {
            using var thumbnail = await Task.Run(() => AttachmentImageDecoder.DecodeThumbnail(bytes, ct), ct);
            ct.ThrowIfCancellationRequested();
            var bitmap = AttachmentBitmap.Create(thumbnail);
            if (!shell!.SetFileThumbnail(chatId, id, bitmap)) AttachmentBitmap.ClearAndDispose(bitmap);
        }
        catch (InvalidDataException)
        {
            // A file can still be sent when its local image preview is unsupported.
        }
    }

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
