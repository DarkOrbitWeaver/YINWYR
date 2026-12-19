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

    private void RequestAndroidAttachmentPicker(string chatId) =>
        RequestAndroidDocumentPicker(DocumentTaskKind.Attachment, chatId);

    private void RequestAndroidExportPicker(string chatId, string eventId) =>
        RequestAndroidDocumentPicker(DocumentTaskKind.Export, chatId, eventId);

    private void RequestAndroidDocumentPicker(DocumentTaskKind kind, string? chatId = null, string? eventId = null)
    {
        if (!OperatingSystem.IsAndroid() || !CanUseWorkspace() || documentPickerOpen ||
            !AccountAvailability.CanSendAttachments || kind == DocumentTaskKind.Sticker && !AccountAvailability.CanUseStickers) return;
        long generation = fence.CurrentGeneration;
        BeginWorkspace(async ct =>
        {
            if (chatId is not null) shell!.GetDocumentTargetName(chatId, kind == DocumentTaskKind.Attachment ? 1 : 0);
            if (kind == DocumentTaskKind.Export)
                _ = await lifecycle!.GetDirectAttachmentInfoAsync(chatId!, eventId!, ct);
            var task = await Task.Run(() => vault!.BeginDocumentTask(kind, chatId, eventId), ct);
            // The picker owns no conversation data. Only the random task ID crosses the lock.
            ScheduleDocumentPicker(task.Id, kind, task.ExpiresAt, generation);
        });
    }

    private void ScheduleDocumentPicker(Guid id, DocumentTaskKind kind, long expiresAt, long generation) =>
        Dispatcher.UIThread.Post(() => _ = OpenDocumentPickerAsync(id, kind, expiresAt, generation));

    private async Task OpenDocumentPickerAsync(Guid id, DocumentTaskKind kind, long expiresAt, long generation)
    {
        if (!CanUseWorkspace() || !fence.IsStillValid(generation) || documentPickerOpen) return;
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null || (kind == DocumentTaskKind.Export ? !storage.CanSave : !storage.CanOpen))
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
            if (kind == DocumentTaskKind.Export)
            {
                var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Choose where to save an unencrypted copy", SuggestedFileName = "YINWYR-export"
                });
                if (file is not null) files = [file];
            }
            else
            {
                files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = kind == DocumentTaskKind.Sticker ? "Choose a sticker image" : "Attach files",
                    AllowMultiple = kind == DocumentTaskKind.Attachment,
                    FileTypeFilter = kind == DocumentTaskKind.Sticker
                        ? [new FilePickerFileType("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp"] }] : null
                });
            }

            if (files.Count == 0) return;
            if (files.Count > (kind == DocumentTaskKind.Attachment ? AttachmentDraft.MaxFiles : 1))
            {
                ShowDocumentPickerNotice($"Choose up to {AttachmentDraft.MaxFiles} files and try again.");
                return;
            }
            // Android may already have stopped the activity. Require a fresh unlock even
            // when a particular picker did not stop it.
            if (locking is not null) await locking;
            else if (vault is not null) await LockAsync();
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
        if (CanUseWorkspace()) shell!.ShowOperationError(message);
        else documentPickerNotice = message;
    }

    private void ResumePendingDocument()
    {
        if (!CanUseWorkspace()) return;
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
                string description;
                if (task.Kind == DocumentTaskKind.Sticker)
                    description = $"Create a local sticker from {DisplayDocumentName(selection.Files[0])}?";
                else
                {
                    string chat = shell!.GetDocumentTargetName(task.ChatId!, task.Kind == DocumentTaskKind.Attachment ? selection.Files.Count : 0);
                    if (task.Kind == DocumentTaskKind.Export)
                    {
                        var info = await lifecycle!.GetDirectAttachmentInfoAsync(task.ChatId!, task.EventId!, ct);
                        description = $"Save an unencrypted copy of {info.Name} from {chat}?";
                    }
                    else description = selection.Files.Count == 1 ? $"Review {DisplayDocumentName(selection.Files[0])} in {chat}?"
                        : $"Review {selection.Files.Count} selected files in {chat}?";
                }
                if (!await ConfirmDocumentSelectionAsync(description, ct)) return;
                ct.ThrowIfCancellationRequested();
                // The target may have changed while the confirmation was open.
                _ = vault!.ReadDocumentTask(selection.Id, selection.Kind)
                    ?? throw new InvalidOperationException("The file selection expired.");
                if (task.Kind == DocumentTaskKind.Sticker)
                    stickerSaved = await CreateLocalStickerFromFileAsync(selection.Files[0], ct);
                else
                {
                    if (task.Kind == DocumentTaskKind.Export)
                    {
                        shell!.GetDocumentTargetName(task.ChatId!, 0);
                        await ExportAttachmentAsync(task.ChatId!, task.EventId!, selection.Files[0], ct);
                    }
                    else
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

    private static string DisplayDocumentName(IStorageFile file)
    {
        string name = new(file.Name.Where(c => !char.IsControl(c) &&
            char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).Take(128).ToArray());
        return string.IsNullOrWhiteSpace(name) ? "the selected file" : name;
    }

    private async Task<bool> ConfirmDocumentSelectionAsync(string description, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirm = Primary("Continue");
        var cancel = Link("Cancel");
        var page = Page("Confirm file selection", description, confirm, cancel);
        void Cancel() => result.TrySetResult(false);
        clearPrompt = Cancel;
        confirm.Click += (_, _) => result.TrySetResult(true);
        cancel.Click += (_, _) => Cancel();
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(Cancel));
        Content = page;
        try { return await result.Task; }
        finally
        {
            page.IsVisible = false;
            clearPrompt = null;
        }
    }
}
