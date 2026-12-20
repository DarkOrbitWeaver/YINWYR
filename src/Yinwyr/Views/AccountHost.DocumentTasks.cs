using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private sealed record DocumentSelection(Guid Id, DocumentTaskKind Kind, IReadOnlyList<IStorageFile> Files, long Deadline);
    private DocumentSelection? pendingDocumentSelection;
    private DispatcherTimer? documentSelectionTimer;
    private bool documentPickerOpen;
    private string? documentPickerNotice;

    private void RequestAndroidAttachmentPicker(string chatId, bool mediaOnly) =>
        RequestAndroidDocumentPicker(DocumentTaskKind.Attachment, chatId, mediaOnly: mediaOnly);


    private void RequestAndroidDocumentPicker(DocumentTaskKind kind, string? chatId = null, string? eventId = null, bool mediaOnly = false)
    {
        if (!OperatingSystem.IsAndroid() || pinLocked || !CanUseWorkspace() || documentPickerOpen ||
            !AccountAvailability.CanSendAttachments || kind == DocumentTaskKind.Sticker && !AccountAvailability.CanUseStickers) return;
        long generation = fence.CurrentGeneration;
        BeginWorkspace(async ct =>
        {
            if (chatId is not null) shell!.GetDocumentTargetName(chatId, kind == DocumentTaskKind.Attachment ? 1 : 0);

            var task = await Task.Run(() => vault!.BeginDocumentTask(kind, chatId, eventId), ct);
            // The picker owns no conversation data. Only the random task ID crosses the lock.
            ScheduleDocumentPicker(task.Id, kind, task.ExpiresAt, generation, mediaOnly);
        });
    }

    private void ScheduleDocumentPicker(Guid id, DocumentTaskKind kind, long expiresAt, long generation, bool mediaOnly) =>
        Dispatcher.UIThread.Post(() => _ = OpenDocumentPickerAsync(id, kind, expiresAt, generation, mediaOnly));

    private async Task OpenDocumentPickerAsync(Guid id, DocumentTaskKind kind, long expiresAt, long generation, bool mediaOnly)
    {
        if (!fence.IsStillValid(generation))
        {
            vault?.EndDocumentTask(id);
            return;
        }
        if (pinLocked || !CanUseWorkspace() || documentPickerOpen)
        {
            vault?.EndDocumentTask(id);
            return;
        }
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null || !storage.CanOpen)
        {
            vault!.EndDocumentTask(id);
            shell!.ShowOperationError("The system file picker is unavailable.");
            return;
        }

        long deadline = Environment.TickCount64 + Math.Clamp(expiresAt - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 0, 180) * 1000;
        IReadOnlyList<IStorageFile> files = [];
        documentPickerOpen = true;
        try
        {
            files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = kind == DocumentTaskKind.Sticker ? "Choose a sticker image" :
                    mediaOnly ? "Photos and videos" : "Attach files",
                AllowMultiple = kind == DocumentTaskKind.Attachment,
                FileTypeFilter = kind == DocumentTaskKind.Sticker
                    ? [new FilePickerFileType("Images") { MimeTypes = ["image/png", "image/jpeg", "image/webp"] }]
                    : mediaOnly ? [new FilePickerFileType("Photos and videos") { MimeTypes = ["image/*", "video/*"] }] : null
            });

            if (files.Count == 0) return;
            if (files.Count > (kind == DocumentTaskKind.Attachment ? AttachmentDraft.MaxFiles : 1))
            {
                ShowDocumentPickerNotice($"Choose up to {AttachmentDraft.MaxFiles} files and try again.");
                return;
            }
            // Normal mode stays unlocked through the system picker; never force a full
            // sign-in just because a file picker was open. If the app did lock while the
            // picker was visible, keep the selection pending until the normal unlock or
            // sign-in flow finishes and resumes it.
            if (locking is not null) await locking;
            if (stopped || stopping || Environment.TickCount64 >= deadline) return;
            ClearPendingDocumentSelection();
            pendingDocumentSelection = new(id, kind, files, deadline);
            files = [];
            documentSelectionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            documentSelectionTimer.Tick += (_, _) =>
            {
                if (pendingDocumentSelection is { } selection && Environment.TickCount64 >= selection.Deadline)
                    ClearPendingDocumentSelection();
            };
            documentSelectionTimer.Start();
            if (vault is not null && fence.IsStillValid(generation) && !pinLocked)
                Dispatcher.UIThread.Post(ResumePendingDocument);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            ShowDocumentPickerNotice("Couldn’t open the system file picker.");
        }
        finally
        {
            DisposeDocumentFiles(files);
            documentPickerOpen = false;
            if (pendingDocumentSelection is null && vault is not null && fence.IsStillValid(generation))
                vault.EndDocumentTask(id);
        }
    }

    private void ClearPendingDocumentSelection()
    {
        documentSelectionTimer?.Stop();
        documentSelectionTimer = null;
        if (pendingDocumentSelection is { } selection) DisposeDocumentFiles(selection.Files);
        pendingDocumentSelection = null;
    }

    private void ShowDocumentPickerNotice(string message)
    {
        if (stopped || stopping) return;
        if (!pinLocked && CanUseWorkspace()) shell!.ShowOperationError(message);
        else documentPickerNotice = message;
    }

    private void ResumePendingDocument()
    {
        if (pinLocked || !CanUseWorkspace()) return;
        if (documentPickerNotice is { } notice)
        {
            documentPickerNotice = null;
            shell!.ShowOperationError(notice);
        }
        if (pendingDocumentSelection is not { } selection) return;
        if (Environment.TickCount64 >= selection.Deadline) { ClearPendingDocumentSelection(); return; }
        documentSelectionTimer?.Stop();
        documentSelectionTimer = null;
        pendingDocumentSelection = null;
        attachmentPreviewActive = true;
        BeginWorkspace(async ct =>
        {
            bool stickerSaved = false;
            try
            {
                var task = await Task.Run(() => vault!.ReadDocumentTask(selection.Id, selection.Kind), ct)
                    ?? throw new InvalidOperationException("The file selection expired.");
                if (!AccountAvailability.CanSendAttachments || task.Kind == DocumentTaskKind.Sticker && !AccountAvailability.CanUseStickers)
                    throw new InvalidOperationException("The feature is unavailable.");
                // The task already names the chat that opened the picker. Re-check it is
                // still available, then stage directly; the system picker was the choice.
                if (task.Kind == DocumentTaskKind.Sticker)
                    stickerSaved = await CreateLocalStickerFromFileAsync(selection.Files[0], ct);
                else
                {
                    shell!.GetDocumentTargetName(task.ChatId!, selection.Files.Count);
                    await StageSelectedFilesAsync(task.ChatId!, selection.Files, ct);
                }
            }
            finally
            {
                vault?.EndDocumentTask(selection.Id);
                ShowShellContent();
            }
            if (stickerSaved) shell?.ShowOperationError("Sticker saved.");
        }, () => DisposeDocumentFiles(selection.Files));
    }

}
