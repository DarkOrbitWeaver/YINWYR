using Avalonia.Platform.Storage;
using Avalonia.Media.Imaging;
using Avalonia.Controls;
using System.Security.Cryptography;
using Yinwyr.Core;
using Yinwyr.Core.Media;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private Task? attachmentOpenCleanup;

    private void ScheduleAttachmentOpenCleanup()
    {
        if (attachmentOpenDirectory is not { } directory || attachmentOpenCleanup is { IsCompleted: false }) return;
        attachmentOpenCleanup = Task.Run(() => AttachmentOpenFile.CleanupExpired(directory, revokeAttachmentOpen));
    }

    // Runs beside the operation slot, so an upload in progress doesn't stop it.
    private async Task<string> DeleteUploadAsync(string chatId, string eventId, CancellationToken ct)
    {
        if (!HasServiceSession()) return "Sign in to delete the uploaded file.";
        Touch();
        try
        {
            await lifecycle!.DeleteUploadedAttachmentAsync(chatId, eventId, ct);
            return "";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or
            CryptographicException or OperationCanceledException or TimeoutException or Microsoft.Data.Sqlite.SqliteException)
        {
            return DescribeWorkspaceFailure(ex);
        }
    }

    private void RequestAndroidClipboardFiles(string chatId)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || readAndroidClipboardUris is null) return;
        BeginWorkspace(async ct =>
        {
            IReadOnlyList<Uri> uris;
            try { uris = readAndroidClipboardUris(); }
            catch (InvalidDataException)
            {
                shell!.ShowOperationError("Copy up to six files or images, then try pasting again.");
                return;
            }
            if (uris.Count == 0 || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            {
                shell!.ShowOperationError("Copy a file or image from an app that shares it with Android, then try again.");
                return;
            }
            shell!.GetDocumentTargetName(chatId, uris.Count);
            var files = new List<IStorageFile>(uris.Count);
            try
            {
                foreach (var uri in uris)
                {
                    ct.ThrowIfCancellationRequested();
                    if (await storage.TryGetFileFromPathAsync(uri) is not { } file)
                    {
                        shell.ShowOperationError("Android couldn't open a copied file. Choose it from Files instead.");
                        return;
                    }
                    files.Add(file);
                }
                await StageSelectedFilesAsync(chatId, files, ct);
            }
            finally { DisposeDocumentFiles(files); }
        });
    }

    private void RequestMediaLibraryAction(string chatId, IReadOnlyList<MediaLibrarySelection> items, MediaLibraryAction action)
    {
        var results = new List<MediaLibraryStagedItem>(items.Count);
        var accepted = new HashSet<Guid>();
        bool completed = false;
        // The picker stays locked until this runs, so it also has to run when the action never starts.
        void Finish(bool accepted)
        {
            if (completed) return;
            completed = true;
            shell?.CompleteMediaLibraryAction(chatId, results, action, accepted);
        }
        if (!AccountAvailability.CanSendAttachments || items.Count is < 1 or > AttachmentDraft.MaxFiles)
        {
            Finish(false);
            return;
        }
        BeginWorkspace(async ct =>
        {
            try
            {
                var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
                if (shell!.ConversationFor(chatId) is null)
                {
                    shell.ShowOperationError("The conversation changed.");
                    return;
                }
                var staged = await StageMediaLibraryItemsAsync(chatId, items, storage, ct);
                results = staged.Results;
                if (staged.Failure is not null || results.Count != items.Count || results.Any(item => item.DraftId is null))
                {
                    shell.ShowOperationError(staged.Failure ?? "Couldn't add all selected items. Your selection is still here.");
                    return;
                }
                var draftIds = results.Select(item => item.DraftId!.Value).ToArray();
                if (draftIds.Length > 1)
                    await lifecycle!.BindDirectDraftAlbumAsync(chatId, draftIds, ct);
                await shell.RefreshLocalWorkspaceAsync();
                if (action == MediaLibraryAction.Preview)
                {
                    Finish(true);
                    return;
                }
                var chat = shell.ConversationFor(chatId);
                string peerId = chat?.PeerAccountId ?? "";
                bool saved = vault!.IsSavedConversation(chatId);
                byte[]? peer = null;
                if (!saved && !TryHex(peerId, 32, out peer))
                {
                    shell.ShowOperationError("This conversation is unavailable.");
                    return;
                }
                var drafts = new List<AttachmentDraft>(draftIds.Length);
                foreach (Guid id in draftIds)
                    if (shell.StagedDraftFor(chatId, id) is { } draft) drafts.Add(draft);
                if (drafts.Count != draftIds.Length)
                {
                    shell.ShowOperationError("The attachment selection changed.");
                    return;
                }
                await SendDraftAttachmentsAsync(peerId, peer, chatId, drafts, null, ct, accepted);
                await shell.RefreshLocalWorkspaceAsync();
                results = results.Select(item => item.DraftId is { } id
                    ? new MediaLibraryStagedItem(item.ItemId, id, accepted.Contains(id))
                    : item).ToList();
                Finish(accepted.Count > 0);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
                InvalidOperationException or UnauthorizedAccessException or CryptographicException or
                HttpRequestException or Microsoft.Data.Sqlite.SqliteException)
            {
                shell?.ShowOperationError(AttachmentFailureMessage(ex,
                    "Couldn't add the selected files. Check their size and available draft space."));
            }
            finally
            {
                if (accepted.Count > 0)
                    results = results.Select(item => item.DraftId is { } id
                        ? new MediaLibraryStagedItem(item.ItemId, id, accepted.Contains(id))
                        : item).ToList();
                Finish(accepted.Count > 0);
            }
        }, () => Finish(false));
    }

    private async Task<(List<MediaLibraryStagedItem> Results, string? Failure)> StageMediaLibraryItemsAsync(
        string chatId, IReadOnlyList<MediaLibrarySelection> items, IStorageProvider? storage, CancellationToken ct)
    {
        var results = new List<MediaLibraryStagedItem>(items.Count);
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            Guid? draftId = item.DraftId;
            if (draftId is { } existing)
            {
                try { await lifecycle!.SetDirectAttachmentCaptionAsync(chatId, existing, item.Caption, ct); }
                catch (InvalidOperationException) { draftId = null; }
            }
            if (draftId is null)
            {
                if (storage is null || !Uri.TryCreate(item.Item.ContentUri, UriKind.Absolute, out var uri) ||
                    await storage.TryGetFileFromPathAsync(uri) is not { } file)
                {
                    results.Add(new MediaLibraryStagedItem(item.Item.Id, null));
                    return (results, "Android couldn't open one of the selected items. Choose it from Files instead.");
                }
                try
                {
                    RequireScopedSource(file);
                    await using var source = await file.OpenReadAsync();
                    var draft = await lifecycle!.StageDirectFileAsync(chatId, file.Name, source, ct, item.Caption);
                    draftId = draft.Id;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
                    InvalidOperationException or UnauthorizedAccessException)
                {
                    ct.ThrowIfCancellationRequested();
                    results.Add(new MediaLibraryStagedItem(item.Item.Id, null));
                    return (results, AttachmentFailureMessage(ex, "Couldn't add one of the selected items."));
                }
                finally { file.Dispose(); }
            }
            results.Add(new MediaLibraryStagedItem(item.Item.Id, draftId));
        }
        return (results, null);
    }

    private static string AttachmentFailureMessage(Exception ex, string fallback) => ex switch
    {
        LocalProfileException => ex.Message,
        InvalidDataException => IsInternalStorageMessage(ex.Message)
            ? "Couldn't read the saved attachment data. Remove the draft and try again."
            : (string.IsNullOrWhiteSpace(ex.Message) ? fallback : ex.Message),
        InvalidOperationException => IsInternalStorageMessage(ex.Message)
            ? fallback
            : (string.IsNullOrWhiteSpace(ex.Message) ? fallback : ex.Message),
        CryptographicException => "Couldn't check this contact with the service. Your draft is kept; try again in a moment.",
        HttpRequestException or System.Net.WebSockets.WebSocketException => "Couldn't reach the service. Your draft is kept; try again when you're online.",
        HttpIOException => "The connection was lost. Your draft is kept; try again when you're online.",
        IOException => "Couldn't read that file. Close it in other apps, then try again.",
        UnauthorizedAccessException => OperatingSystem.IsAndroid()
            ? "Android couldn't open the selected item. Choose it from Files instead."
            : "Windows didn't let YINWYR open that file.",
        _ => fallback
    };

    private static bool IsInternalStorageMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return true;
        return message.Contains("staged attachment", StringComparison.OrdinalIgnoreCase)
            || message.Contains("pasted text draft", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Persisted ", StringComparison.Ordinal)
            || message.Contains("SQLite", StringComparison.OrdinalIgnoreCase)
            || message.Contains("SQLCipher", StringComparison.OrdinalIgnoreCase)
            || message.Contains("chunk", StringComparison.OrdinalIgnoreCase);
    }

    private void RequestAttachmentFiles(string chatId, IReadOnlyList<IStorageFile> files, IDisposable? clipboardData)
    {
        void Release()
        {
            DisposeDocumentFiles(files);
            clipboardData?.Dispose();
        }
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments)
        {
            Release();
            return;
        }
        BeginWorkspace(ct => StageSelectedFilesAsync(chatId, files, ct), Release);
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
                RequireScopedSource(file);
                await using var source = await file.OpenReadAsync();
                staged.Add(await lifecycle!.StageDirectFileAsync(chatId, file.Name, source, ct));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            ct.ThrowIfCancellationRequested();
            failure = staged.Count == 0 ? "Couldn't add the selected files. Check their size and available draft space."
                : $"Added {staged.Count} of {files.Count} files. The rest couldn't be added.";
        }
        await shell.RefreshLocalWorkspaceAsync();
        if (failure is not null) shell.ShowOperationError(failure);
        if (!AccountAvailability.CanPreviewImages)
        {
            if (staged.Count > 0 && failure is null) shell.ShowMobileAttachmentReview(chatId);
            return;
        }
        await LoadDraftThumbnailsAsync(chatId, staged, ct);
        if (staged.Count > 0 && failure is null) shell.ShowMobileAttachmentReview(chatId);
    }

    private void RequestDraftThumbnails(string chatId, IReadOnlyList<AttachmentDraft> drafts)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || !AccountAvailability.CanPreviewImages) return;
        BeginWorkspace(ct => LoadDraftThumbnailsAsync(chatId, drafts, ct));
    }

    private async Task LoadDraftThumbnailsAsync(string chatId, IReadOnlyList<AttachmentDraft> drafts, CancellationToken ct)
    {
        foreach (var draft in drafts)
        {
            if (draft.Info.Kind == AttachmentKind.Audio)
            {
                byte[] audio = await lifecycle!.OpenDirectAudioDraftAsync(chatId, draft.Id, ct);
                try
                {
                    byte[]? artwork = AudioArtwork.TryExtract(audio);
                    if (artwork is null) continue;
                    try
                    {
                        using var thumbnail = await Task.Run(
                            () => AttachmentImageDecoder.DecodeThumbnail(artwork, ct, 256), ct);
                        ct.ThrowIfCancellationRequested();
                        SetDraftThumbnail(chatId, draft.Id, thumbnail);
                    }
                    catch (InvalidDataException) { }
                    finally { CryptographicOperations.ZeroMemory(artwork); }
                }
                finally { CryptographicOperations.ZeroMemory(audio); }
                continue;
            }
            if (draft.Info.Kind == AttachmentKind.Video && videoPlaybackHost is { } host)
            {
                byte[] video = await lifecycle!.OpenDirectVideoDraftAsync(chatId, draft.Id, ct);
                try
                {
                    var poster = await Task.Run(() => host.ReadPoster(video), ct);
                    if (poster is null) continue;
                    using var frame = new DecodedAttachmentImage(poster.Width, poster.Height, poster.Pixels);
                    ct.ThrowIfCancellationRequested();
                    SetDraftThumbnail(chatId, draft.Id, frame);
                }
                finally { CryptographicOperations.ZeroMemory(video); }
                continue;
            }
            if (!AttachmentPresentation.IsPreviewableImage(draft.Info)) continue;
            ct.ThrowIfCancellationRequested();
            byte[] bytes = await lifecycle!.OpenDirectImageDraftAsync(chatId, draft.Id, ct);
            try { await ShowDraftThumbnailAsync(chatId, draft.Id, draft.Info.Name, bytes, ct); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    private static void RequireScopedSource(IStorageFile file)
    {
        Uri uri = file.Path;
        if (OperatingSystem.IsAndroid())
        {
            if (!uri.IsAbsoluteUri || uri.Scheme != "content")
                throw new InvalidDataException("Choose a file through Android's document provider.");
        }
        else
        {
            if (!uri.IsAbsoluteUri || !uri.IsFile || uri.IsUnc || uri.Host.Length != 0)
                throw new InvalidDataException("Choose a local file.");
            string path = uri.LocalPath;
            string root = Path.GetPathRoot(path) ?? "";
            if (root.Length != 3 || root[1] != ':' || path.AsSpan(3).Contains(':') ||
                new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable))
                throw new InvalidDataException("Choose a file on a local drive.");
            for (FileSystemInfo? item = new FileInfo(path); item is not null;)
            {
                var attributes = item.Attributes;
                if (item is FileInfo && attributes.HasFlag(FileAttributes.Directory) ||
                    attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Offline))
                    throw new InvalidDataException("Linked and offline files cannot be attached.");
                item = item is FileInfo info ? info.Directory : ((DirectoryInfo)item).Parent;
            }
        }
        if (Path.GetExtension(file.Name).ToLowerInvariant() is ".lnk" or ".url" or ".website")
            throw new InvalidDataException("Shortcuts cannot be attached.");
    }

    private void RequestClipboardImage(string chatId, Bitmap bitmap)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || !AccountAvailability.CanPreviewImages)
        {
            bitmap.Dispose();
            return;
        }
        BeginWorkspace(async ct =>
        {
            shell!.GetDocumentTargetName(chatId, 1);
            var size = bitmap.PixelSize;
            if (size.Width is < 1 or > 4096 || size.Height is < 1 or > 4096 || (long)size.Width * size.Height > 4_194_304)
            {
                shell.ShowOperationError("The copied image is too large. Save it as a file and choose it instead.");
                return;
            }
            using var encoded = new MemoryStream();
            try
            {
                await Task.Run(() => bitmap.Save(encoded, PngBitmapEncoderOptions.Default), ct);
                ct.ThrowIfCancellationRequested();
                if (encoded.Length > AttachmentDraft.MaxFileBytes)
                {
                    shell.ShowOperationError("The copied image is over 8 MB. The draft was kept.");
                    return;
                }
                encoded.Position = 0;
                var draft = await lifecycle!.StageDirectFileAsync(chatId, "Pasted image.png", encoded, ct);
                await shell.RefreshLocalWorkspaceAsync();
                if (encoded.TryGetBuffer(out var buffer) && buffer.Count > 0)
                {
                    byte[] bytes = buffer.AsSpan().ToArray();
                    try { await ShowDraftThumbnailAsync(chatId, draft.Id, "Pasted image.png", bytes, ct); }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }
                shell.ShowMobileAttachmentReview(chatId);
            }
            finally
            {
                if (encoded.TryGetBuffer(out var buffer)) CryptographicOperations.ZeroMemory(buffer.AsSpan());
            }
        }, bitmap.Dispose);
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

    private void RequestPastedText(string chatId, string text)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments) return;
        BeginWorkspace(async ct =>
        {
            await lifecycle!.StageDirectPastedTextAsync(chatId, text, ct);
            await shell!.RefreshLocalWorkspaceAsync();
        });
    }

    private void InsertPastedText(string chatId, Guid id)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments) return;
        BeginWorkspace(async ct =>
        {
            byte[] bytes = await lifecycle!.OpenDirectPastedTextAsync(chatId, id, ct);
            try
            {
                string text = new System.Text.UTF8Encoding(false, true).GetString(bytes);
                if (!shell!.InsertPastedText(chatId, id, text))
                {
                    shell.ShowOperationError("The pasted text no longer fits in this message. It remains attached.");
                    return;
                }
                // Keep the attachment until the updated message draft is durable.
                if (!await shell.FlushDraftsAsync()) throw new IOException("The message draft could not be saved.");
                await lifecycle.DiscardDirectAttachmentDraftAsync(chatId, id, ct);
                await shell.RefreshLocalWorkspaceAsync();
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        });
    }

    private void RequestTextDraftPreview(string chatId, Guid id)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments) return;
        BeginWorkspace(async ct =>
        {
            byte[] bytes = await lifecycle!.OpenDirectTextDraftAsync(chatId, id, ct);
            attachmentPreviewActive = true;
            try { await shell!.ReviewAttachmentTextAsync("Text preview", bytes, ct); }
            finally
            {
                attachmentPreviewActive = false;
                CryptographicOperations.ZeroMemory(bytes);
            }
        });
    }

    private void RequestAttachmentSend(string peerId, string chatId, IReadOnlyList<AttachmentDraft> drafts,
        string? originalText, long draftRevision)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments ||
            drafts.Count is < 1 or > AttachmentDraft.MaxFiles || drafts.Count > 1 && drafts.Any(d => !d.IsRegularFile)) return;
        bool saved = vault!.IsSavedConversation(chatId);
        byte[]? peer = null;
        if (!saved && (!AccountAvailability.CanSendMessages || !TryHex(peerId, 32, out peer))) return;
        if (!saved && signInNeeded)
        {
            shell?.ShowOperationError("Sign in to send this attachment. Your draft is kept.");
            return;
        }
        BeginWorkspace(ct => SendDraftAttachmentsAsync(peerId, peer, chatId, drafts, originalText, ct,
            draftRevision: draftRevision));
    }

    private async Task<bool> SendDraftAttachmentsAsync(string peerId, byte[]? peer, string chatId,
        IReadOnlyList<AttachmentDraft> drafts, string? originalText, CancellationToken ct,
        HashSet<Guid>? acceptedDraftIds = null, long draftRevision = 0)
    {
        if (drafts.Any(CaptionTooLong))
        {
            shell!.ShowOperationError("That caption is too long. Shorten it and try again.");
            return false;
        }
        bool saved = vault!.IsSavedConversation(chatId);
        bool hasTextDraft = drafts.Any(d => d.IsTextDraft);
        string? textDraftBody = hasTextDraft ? MessageText.Normalize(originalText) : null;
        if (hasTextDraft && string.IsNullOrEmpty(textDraftBody))
        {
            shell!.ShowOperationError("The text draft is empty.");
            return false;
        }
        string? separateText = !hasTextDraft && !string.IsNullOrWhiteSpace(originalText)
            ? MessageText.Normalize(originalText)
            : null;
        if (separateText is not null)
        {
            if (!saved && (signInNeeded || !AccountAvailability.CanSendMessages))
            {
                shell!.ShowOperationError("Sign in to send this message. Your draft is kept.");
                return false;
            }
            if (!saved && !HasServiceSession() && drafts.Any(d => !d.CanQueueOffline))
            {
                shell!.ShowOperationError(signInNeeded
                    ? "Sign in to send this message and file. Your draft is kept."
                    : "You're offline. Reconnect to send this message and file. Your draft is kept.");
                return false;
            }
            bool textSent = await SendTextAsync(shell!, lifecycle!, vault!, peerId, chatId, separateText, null, draftRevision);
            if (!textSent) return false;
            ct.ThrowIfCancellationRequested();
        }
        var accepted = acceptedDraftIds ?? [];
        if (drafts.Count > 1) await lifecycle!.BindDirectDraftAlbumAsync(chatId, drafts.Select(draft => draft.Id).ToArray(), ct);
        for (int i = 0; i < drafts.Count; i++)
        {
            int number = i + 1;
            var draft = drafts[i];
            ct.ThrowIfCancellationRequested();
            try
            {
                if (draft.IsRegularFile && draft.Info.Kind is AttachmentKind.File or AttachmentKind.Image or AttachmentKind.Video or AttachmentKind.Audio)
                {
                    try { await lifecycle!.SetDirectAttachmentCaptionAsync(chatId, draft.Id, draft.Info.Caption, ct); }
                    catch (InvalidDataException)
                    {
                        shell!.ShowOperationError("That caption is too long. Shorten it and try again.");
                        break;
                    }
                }
                if (saved)
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    await Task.Run(() => vault.AppendSavedAttachment(chatId, draft.Id,
                        draft.IsTextDraft ? textDraftBody : null, now, ct, draftRevision), ct);
                    ct.ThrowIfCancellationRequested();
                    accepted.Add(draft.Id);
                    KickOwnerSync();
                    if (draft.IsTextDraft && draftRevision > 0) sentDrafts[chatId] = draftRevision;
                    await shell!.RefreshLocalWorkspaceAsync();
                    continue;
                }
                var progress = new Progress<AttachmentProgress>(value =>
                {
                    if (!ct.IsCancellationRequested) shell?.ShowAttachmentProgress(chatId, value, draft.Info.Name, number, drafts.Count);
                });
                shell?.ShowAttachmentProgress(chatId, new AttachmentProgress(AttachmentPhase.Uploading, 0, draft.Info.Size),
                    draft.Info.Name, number, drafts.Count);
                var result = await lifecycle!.SendDirectAttachmentAsync(peer!, chatId, draft.Id,
                    draft.IsTextDraft ? textDraftBody : null, progress, ct, draftRevision);
                ct.ThrowIfCancellationRequested();
                await shell!.RefreshLocalWorkspaceAsync();
                if (result.EventId.Length == 0)
                {
                    if (draft.IsTextDraft) ForgetSentDraft(chatId, draftRevision);
                    shell.ShowOperationError(result.ErrorMessage ?? "Couldn't confirm the file. Unsent drafts remain local.");
                    break;
                }
                accepted.Add(draft.Id);
                if (draft.IsTextDraft && draftRevision > 0) sentDrafts[chatId] = draftRevision;
                if (result.State == MessageDeliveryState.Queued)
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => shell?.SetConnectionState(false));
                else if (result.State is MessageDeliveryState.Sent or MessageDeliveryState.Delivered)
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => shell?.SetConnectionState(true));
                if (result.State is MessageDeliveryState.Failed or MessageDeliveryState.Uncertain)
                {
                    if (draft.IsTextDraft) ForgetSentDraft(chatId, draftRevision);
                    shell.ShowOperationError(result.State == MessageDeliveryState.Uncertain
                        ? "Not confirmed yet. It will be sent again."
                        : result.ErrorMessage ?? "The service didn't accept this file. It was not delivered.");
                    break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
                InvalidOperationException or UnauthorizedAccessException or CryptographicException or
                HttpRequestException or Microsoft.Data.Sqlite.SqliteException)
            {
                ct.ThrowIfCancellationRequested();
                if (draft.IsTextDraft) ForgetSentDraft(chatId, draftRevision);
                shell!.ShowOperationError(AttachmentFailureMessage(ex,
                    "Couldn't confirm the file. Unsent drafts remain local."));
                break;
            }
        }
        return accepted.Count == drafts.Count;
    }

    private static bool CaptionTooLong(AttachmentDraft draft) =>
        draft.IsRegularFile && draft.Info.Kind is AttachmentKind.File or AttachmentKind.Image or AttachmentKind.Video or AttachmentKind.Audio &&
        draft.Info.Caption?.Trim() is { Length: > 0 } caption &&
        System.Text.Encoding.UTF8.GetByteCount(caption) > AttachmentDraft.MaxCaptionBytes;

    private void RequestAttachmentCaption(string chatId, AttachmentDraft draft, string? caption)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments) return;
        BeginWorkspace(async ct =>
        {
            try { await lifecycle!.SetDirectAttachmentCaptionAsync(chatId, draft.Id, caption, ct); }
            catch (InvalidDataException)
            {
                shell!.ShowOperationError("That caption is too long. Shorten it and try again.");
            }
            await shell!.RefreshLocalWorkspaceAsync();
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

    private void RequestAttachmentDraftsDiscard(string chatId, IReadOnlyList<Guid> ids)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || ids.Count == 0) return;
        Guid[] draftIds = ids.Distinct().ToArray();
        BeginWorkspace(async ct =>
        {
            foreach (Guid id in draftIds)
            {
                ct.ThrowIfCancellationRequested();
                await lifecycle!.DiscardDirectAttachmentDraftAsync(chatId, id, ct);
            }
            await shell!.RefreshLocalWorkspaceAsync();
        });
    }

    private void CancelAttachmentTransfer() => operationCancellation?.Cancel();

    private void RequestMediaDraftReview(string chatId, AttachmentDraft draft)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments) return;
        if (draft.Info.Kind == AttachmentKind.Audio)
        {
            if (mediaPlaybackHost is null) return;
            string key = ChatPane.DraftAudioEventId(draft.Id);
            if (mediaQueue.Count == 1 && mediaQueue[0].EventId == key)
            {
                RequestMediaToggle();
                return;
            }
            string title = Path.GetFileNameWithoutExtension(draft.Info.Name) is { Length: > 0 } stem
                ? stem
                : draft.Info.Name;
            _ = StartAudioQueueAsync(chatId,
                [new AudioPlaybackItem(key, draft.Info.Name, title, draft.Info.Size)], 0);
            return;
        }
        if (draft.Info.Kind == AttachmentKind.Video && videoPlaybackHost is { } host)
        {
            BeginWorkspace(async ct =>
            {
                attachmentPreviewActive = true;
                try
                {
                    // Draft videos open in the shared media viewer, like received videos.
                    using var view = new AttachmentImageView(
                        [new AttachmentGalleryItem("", draft.Info.Name, draft.Info.Caption, AttachmentKind.Video)], 0,
                        (_, _, _) => Task.FromResult<DecodedAttachmentImage?>(null),
                        reduceMotion: shell?.MotionReduced == true,
                        videoLoader: async (_, _, token) =>
                        {
                            byte[] video = await lifecycle!.OpenDirectVideoDraftAsync(chatId, draft.Id, token);
                            try
                            {
                                token.ThrowIfCancellationRequested();
                                bool playOnOpen = isForeground?.Invoke() ?? true;
                                return await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                                    new VideoPlayerView(draft.Info.Name, host, video, token, playOnOpen: playOnOpen,
                                        canAutoplay: () => isForeground?.Invoke() ?? true));
                            }
                            finally { CryptographicOperations.ZeroMemory(video); }
                        });
                    await shell!.ShowViewerAsync(view, view.WaitForCloseAsync, ct);
                }
                finally
                {
                    attachmentPreviewActive = false;
                    ShowShellContent();
                }
            });
            return;
        }
        if (!AccountAvailability.CanPreviewImages || draft.Info.Kind != AttachmentKind.Image) return;
        BeginWorkspace(async ct =>
        {
            byte[] bytes = await lifecycle!.OpenDirectImageDraftAsync(chatId, draft.Id, ct);
            try
            {
                await ReviewAttachmentImageAsync(draft.Info.Name, bytes, ct);
                await ShowDraftThumbnailAsync(chatId, draft.Id, draft.Info.Name, bytes, ct);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        });
    }

    private async Task ShowDraftThumbnailAsync(string chatId, Guid id, string fileName, byte[] bytes, CancellationToken ct)
    {
        try
        {
            using var thumbnail = await Task.Run(
                () => AttachmentImageDecoder.DecodeThumbnail(bytes, ct, OperatingSystem.IsAndroid() ? 640 : 160, fileName), ct);
            ct.ThrowIfCancellationRequested();
            SetDraftThumbnail(chatId, id, thumbnail);
        }
        catch (InvalidDataException)
        {
            // A file can still be sent when its local image preview is unsupported.
        }
    }

    private void SetDraftThumbnail(string chatId, Guid id, DecodedAttachmentImage thumbnail)
    {
        var bitmap = AttachmentBitmap.Create(thumbnail);
        if (!shell!.SetFileThumbnail(chatId, id, bitmap)) AttachmentBitmap.ClearAndDispose(bitmap);
    }

    private void RequestAttachmentPreview(string chatId, string eventId)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments) return;
        BeginWorkspace(async ct =>
        {
            var info = await lifecycle!.GetDirectAttachmentInfoAsync(chatId, eventId, ct);
            if (info.Kind != AttachmentKind.Text && !(info.Kind == AttachmentKind.Image && AccountAvailability.CanPreviewImages) &&
                !(info.Kind == AttachmentKind.Audio && mediaPlaybackHost is not null) &&
                !(info.Kind == AttachmentKind.Sticker && AccountAvailability.CanUseStickers) &&
                !(info.Kind == AttachmentKind.Voice && AccountAvailability.CanUseVoiceNotes && voiceAudio is not null))
                throw new InvalidOperationException("The attachment preview is unavailable.");
            if (info.Kind == AttachmentKind.Audio && mediaPlaybackHost is not null)
            {
                string title = Path.GetFileNameWithoutExtension(info.Name) is { Length: > 0 } stem ? stem : info.Name;
                RequestAudioQueue(chatId, [new AudioPlaybackItem(eventId, info.Name, title, info.Size)], 0);
                return;
            }
            byte[] bytes = await lifecycle!.OpenDirectAttachmentAsync(chatId, eventId, ct);
            bool saveCopy;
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
                bool canSaveCopy = (!OperatingSystem.IsAndroid() || androidGallerySave is not null) &&
                    vault!.IsAttachmentExportable(chatId, eventId);
                saveCopy = await shell!.ReviewAttachmentTextAsync(info.Name, bytes, ct, canSaveCopy);
            }
            finally
            {
                attachmentPreviewActive = false;
                CryptographicOperations.ZeroMemory(bytes);
            }
            if (saveCopy) await DownloadAttachmentsAsync(chatId, [eventId], ct);
        });
    }

    private void RequestAttachmentGallery(string chatId, IReadOnlyList<SharedAttachmentEntry> entries, int start)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || !AccountAvailability.CanPreviewImages) return;
        var gallery = new List<AttachmentGalleryItem>();
        int selected = -1;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            bool image = entry.Info.Kind == AttachmentKind.Image && AttachmentPresentation.IsPreviewableImage(entry.Info);
            bool video = entry.Info.Kind == AttachmentKind.Video && videoPlaybackHost is not null;
            if (!image && !video) continue;
            if (i == start) selected = gallery.Count;
            gallery.Add(new AttachmentGalleryItem(entry.EventId, entry.Info.Name, entry.Info.Caption, entry.Info.Kind));
        }
        if (gallery.Count == 0) return;
        if (selected < 0) selected = Math.Clamp(start, 0, gallery.Count - 1);
        BeginWorkspace(async ct =>
        {
            attachmentPreviewActive = true;
            try
            {
                var galleryVault = vault!;
                var groupId = chatId.Length == 64 ? Convert.FromHexString(chatId) : null;
                Task<DecodedAttachmentImage?> ReadCachedFrame(int itemIndex, CancellationToken token, int? thumbnailSize = null)
                {
                    if (groupId is null) return Task.FromResult<DecodedAttachmentImage?>(null);
                    return Task.Run<DecodedAttachmentImage?>(() =>
                    {
                        byte[]? bytes = galleryVault.OpenCachedImageAttachment(chatId, gallery[itemIndex].EventId, groupId, token);
                        if (bytes is null) return null;
                        try
                        {
                            string fileName = gallery[itemIndex].Name;
                            return thumbnailSize is { } edge
                                ? AttachmentImageDecoder.DecodeThumbnail(bytes, token, edge, fileName)
                                : AttachmentImageDecoder.Decode(bytes, token, fileName);
                        }
                        finally { CryptographicOperations.ZeroMemory(bytes); }
                    }, token);
                }

                Task<DecodedAttachmentImage?> ReadCachedPoster(int itemIndex, CancellationToken token)
                {
                    if (groupId is null || videoPlaybackHost is not { } posterHost) return Task.FromResult<DecodedAttachmentImage?>(null);
                    return Task.Run<DecodedAttachmentImage?>(() =>
                    {
                        byte[]? bytes = galleryVault.OpenCachedVideoAttachment(chatId, gallery[itemIndex].EventId, groupId, token);
                        if (bytes is null) return null;
                        try
                        {
                            var poster = posterHost.ReadPoster(bytes);
                            return poster is null ? null : new DecodedAttachmentImage(poster.Width, poster.Height, poster.Pixels);
                        }
                        finally { CryptographicOperations.ZeroMemory(bytes); }
                    }, token);
                }

                async Task<VideoPlayerView?> LoadVideoPageAsync(int itemIndex, IProgress<AttachmentProgress> progress, CancellationToken token)
                {
                    if (videoPlaybackHost is not { } host) return null;
                    var item = gallery[itemIndex];
                    if (item.Kind != AttachmentKind.Video) return null;
                    byte[]? videoBytes = null;
                    if (groupId is not null)
                        videoBytes = await Task.Run(
                            () => galleryVault.OpenCachedVideoAttachment(chatId, item.EventId, groupId, token), token);
                    videoBytes ??= await lifecycle!.OpenDirectAttachmentAsync(chatId, item.EventId, token);
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        bool playOnOpen = isForeground?.Invoke() ?? true;
                        return await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                            () => new VideoPlayerView(item.Name, host, videoBytes, token, playOnOpen: playOnOpen,
                                canAutoplay: () => isForeground?.Invoke() ?? true));
                    }
                    finally { CryptographicOperations.ZeroMemory(videoBytes); }
                }

                using var view = new AttachmentImageView(gallery, selected, async (itemIndex, progress, token) =>
                {
                    // Cached images are local reads; bypass the network-operation gate so
                    // opening a photo never waits behind inbox or upload work.
                    var cachedFrame = await ReadCachedFrame(itemIndex, token);
                    if (cachedFrame is not null) return cachedFrame;
                    var item = gallery[itemIndex];
                    byte[] bytes = await lifecycle!.OpenDirectAttachmentAsync(chatId, item.EventId, token, progress);
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        return await Task.Run(() => AttachmentImageDecoder.Decode(bytes, token, item.Name), token);
                    }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }, async (itemIndex, token) =>
                {
                    try
                    {
                        using var decoded = gallery[itemIndex].Kind == AttachmentKind.Video
                            ? await ReadCachedPoster(itemIndex, token)
                            : await ReadCachedFrame(itemIndex, token, thumbnailSize: 96);
                        return decoded is null ? null : AttachmentBitmap.Create(decoded);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException or
                        System.Security.Cryptography.CryptographicException or Microsoft.Data.Sqlite.SqliteException)
                    {
                        System.Diagnostics.Trace.TraceWarning("Could not load a cached gallery thumbnail.");
                        return null;
                    }
                }, shell?.MotionReduced == true,
                    (itemIndex, token) => gallery[itemIndex].Kind == AttachmentKind.Video
                        ? ReadCachedPoster(itemIndex, token)
                        : ReadCachedFrame(itemIndex, token),
                    LoadVideoPageAsync, shell?.ConversationDisplayName(chatId));
                bool viewerDownloading = false;
                async Task DownloadFromViewerAsync(IReadOnlyList<string> eventIds)
                {
                    if (viewerDownloading) return;
                    viewerDownloading = true;
                    try
                    {
                        view.ShowDownloadStatus(eventIds.Count == 1 ? "Preparing download…" : $"Preparing {eventIds.Count} downloads…");
                        await DownloadAttachmentsAsync(chatId, eventIds, ct,
                            (message, failed) => view.ShowDownloadStatus(message, failed), showShellResult: false);
                    }
                    finally { viewerDownloading = false; }
                }
                view.EnableDownloads();
                view.DownloadRequested += itemIndex => { _ = DownloadFromViewerAsync([gallery[itemIndex].EventId]); };
                view.DownloadAllRequested += () => { _ = DownloadFromViewerAsync(gallery.Select(item => item.EventId).ToArray()); };
                await shell!.ShowViewerAsync(view, view.WaitForCloseAsync, ct);
            }
            finally
            {
                attachmentPreviewActive = false;
                ShowShellContent();
            }
        });
    }



    private async Task ReviewAttachmentImageAsync(string name, byte[] bytes, CancellationToken ct)
    {
        attachmentPreviewActive = true;
        try
        {
            using var decoded = await Task.Run(() => AttachmentImageDecoder.Decode(bytes, ct, name), ct);
            ct.ThrowIfCancellationRequested();
            using var view = new AttachmentImageView(name, decoded, shell?.MotionReduced == true);
            decoded.Dispose();
            await shell!.ShowViewerAsync(view, view.WaitForCloseAsync, ct);
        }
        finally
        {
            attachmentPreviewActive = false;
            ShowShellContent();
        }
    }
    private void RequestAttachmentDownload(string chatId, IReadOnlyList<string> eventIds)
    {
        if (pinLocked || IsContentPrivate || stopped || stopping || locking is not null) return;
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || eventIds.Count == 0)
        {
            shell?.ShowOperationError(operation is null ? "Saving is unavailable." : "Busy. Try saving again in a moment.");
            return;
        }
        string[] ids = eventIds.ToArray();
        shell?.ShowOperationError("Preparing download…");
        BeginWorkspace(ct => DownloadAttachmentsAsync(chatId, ids, ct));
    }

    private void RequestExternalAttachmentOpen(string chatId, string eventId)
    {
        if (!CanUseWorkspace() || IsContentPrivate || !AccountAvailability.CanSendAttachments ||
            attachmentOpenDirectory is not { } folder || openAttachmentFile is not { } launch ||
            vault is not { } activeVault || lifecycle is not { } account || shell is not { } workspace) return;

        BeginWorkspace(async ct =>
        {
            const string progress = "Opening file…";
            long generation = fence.CurrentGeneration;
            var gate = new AttachmentExportGate();
            using var cancellation = ct.Register(gate.Cancel);
            string? staged = null;
            byte[]? bytes = null;
            bool opened = false;
            bool Current() => !ct.IsCancellationRequested && !IsContentPrivate && fence.IsStillValid(generation) &&
                ReferenceEquals(vault, activeVault) && ReferenceEquals(lifecycle, account) && ReferenceEquals(shell, workspace);
            bool CanRelease() => Current() && activeVault.IsAttachmentExportable(chatId, eventId);
            void ShowError(string message)
            {
                if (Current()) workspace.ShowOperationError(message);
            }

            exportingAttachments = true;
            try
            {
                if (!CanRelease())
                {
                    ShowError("This file is no longer available to open in another app.");
                    return;
                }
                AttachmentInfo info = await account.GetDirectAttachmentInfoAsync(chatId, eventId, ct);
                if (AttachmentOpenFile.MimeType(info) is not { } mime)
                {
                    ShowError("This file type can't be opened here.");
                    return;
                }
                bool verified;
                try { verified = await VerifyExportUnlockAsync("another app", ct, opening: true); }
                catch (OperationCanceledException) { return; }
                if (!verified || !Current()) return;
                workspace.ShowOperationStatus(progress);
                bytes = await account.OpenDirectAttachmentAsync(chatId, eventId, ct);
                if (!Current()) return;
                staged = await Task.Run(() => AttachmentOpenFile.StageAsync(folder, mime, bytes, ct, revokeAttachmentOpen), ct);
                if (!gate.TryCommit(() => CanRelease() && (isForeground?.Invoke() ?? true),
                    () => opened = launch(staged, mime, AttachmentExportFile.SafeFileName(info.Name))))
                {
                    ShowError("This file is no longer available to open in another app.");
                    return;
                }
                if (!opened) ShowError("No app could open this file.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (DeviceVerificationUnavailableException ex) { ShowError(ex.Message); }
            catch (Exception ex) when (IsDownloadFailure(ex, ct))
            {
                ShowError(ex switch
                {
                    CryptographicException or InvalidDataException => "This file couldn't be verified.",
                    HttpRequestException or TimeoutException or OperationCanceledException => "Couldn't download this file. Check your connection.",
                    _ => "Couldn't open this file. Try again."
                });
            }
            finally
            {
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
                if (staged is not null)
                {
                    if (opened) _ = AttachmentOpenFile.ExpireAsync(staged, revokeAttachmentOpen);
                    else AttachmentOpenFile.Remove(staged);
                }
                workspace.ClearOperationStatus(progress);
                exportingAttachments = false;
            }
        });
    }

    private async Task DownloadAttachmentsAsync(string chatId, IReadOnlyList<string> eventIds, CancellationToken ct,
        Action<string, bool>? report = null, bool showShellResult = true)
    {
        if (eventIds.Count == 0 || pinLocked) return;
        exportingAttachments = true;
        try
        {
            await ExportAttachmentsAsync(chatId, eventIds, ct, report, showShellResult);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            report?.Invoke("Download canceled.", false);
        }
        finally
        {
            exportingAttachments = false;
        }
    }

    private async Task ExportAttachmentsAsync(string chatId, IReadOnlyList<string> eventIds, CancellationToken ct,
        Action<string, bool>? report = null, bool showShellResult = true)
    {
        if (lifecycle is not { } account || vault is not { } activeVault) return;
        long generation = fence.CurrentGeneration;
        var exportGate = new AttachmentExportGate();
        using var exportCancellation = ct.Register(exportGate.Cancel);
        var infos = new List<AttachmentInfo>(eventIds.Count);
        try
        {
            foreach (string eventId in eventIds)
                infos.Add(await account.GetDirectAttachmentInfoAsync(chatId, eventId, ct));
        }
        catch (Exception ex) when (IsDownloadFailure(ex, ct))
        {
            Fail(DownloadFailureMessage(ex));
            return;
        }

        // The viewer covers the shell, so a download started there reports there.
        void Fail(string message)
        {
            if (report is not null) report(message, true);
            else ShowDownloadError(message);
        }

        bool ExportStillAllowed() =>
            !ct.IsCancellationRequested && fence.IsStillValid(generation) && !pinLocked && !stopped && !stopping &&
            locking is null && ReferenceEquals(activeVault, vault) && ReferenceEquals(account, lifecycle);

        bool ExportItemStillAllowed(int index)
        {
            if (!ExportStillAllowed()) return false;
            try { return activeVault.IsAttachmentExportable(chatId, eventIds[index]); }
            catch (ObjectDisposedException) { return false; }
        }

        bool verified;
        try
        {
            verified = await VerifyExportUnlockAsync(ExportDestination(infos), ct);
        }
        catch (DeviceVerificationUnavailableException ex)
        {
            Fail(ex.Message);
            return;
        }
        catch (IOException)
        {
            Fail("Couldn't read this vault's unlock file. Nothing was saved.");
            return;
        }
        catch (CryptographicException)
        {
            Fail("That unlock key doesn't match this vault. Nothing was saved.");
            return;
        }
        catch (OperationCanceledException)
        {
            // Dismissed, or a lock or background event cancelled the check. Nothing was written.
            if (ExportStillAllowed() && !IsContentPrivate) Fail("Save canceled.");
            return;
        }

        if (!ExportStillAllowed()) return;
        if (!verified)
        {
            if (!IsContentPrivate) Fail("Not verified. Nothing saved.");
            return;
        }

        if (!OperatingSystem.IsAndroid())
        {
            try { AttachmentExportFile.CleanupStalePartials(WindowsDownloadFolder()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning($"Stale export cleanup skipped ({ex.GetType().Name}).");
            }
        }

        report?.Invoke(eventIds.Count == 1 ? "Saving download…" : $"Saving {eventIds.Count} downloads…", false);
        var saved = new List<string>();
        string? failure = null;
        for (int i = 0; i < eventIds.Count; i++)
        {
            if (!ExportItemStillAllowed(i))
            {
                if (ct.IsCancellationRequested) return;
                failure = "This attachment is no longer available.";
                break;
            }
            try
            {
                byte[] bytes = await account.OpenDirectAttachmentAsync(chatId, eventIds[i], ct);
                try
                {
                    if (!ExportItemStillAllowed(i))
                    {
                        if (ct.IsCancellationRequested) return;
                        failure = "This attachment is no longer available.";
                        break;
                    }
                    saved.Add(await SaveDownloadedAttachmentAsync(infos[i], bytes, ct,
                        () => ExportItemStillAllowed(i), exportGate));
                    if (!ExportStillAllowed()) return;
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            catch (Exception ex) when (IsDownloadFailure(ex, ct))
            {
                failure = ExportItemStillAllowed(i) ? DownloadFailureMessage(ex) : "This attachment is no longer available.";
                break;
            }
        }
        if (!ExportStillAllowed() || shell is null) return;
        ShowShellContent();
        string result;
        bool failed;
        if (saved.Count == 0)
        {
            result = failure ?? "Couldn't save this attachment.";
            failed = true;
        }
        else if (failure is null && saved.Count == eventIds.Count)
        {
            result = AttachmentExportFile.FormatSavedSummary(saved);
            failed = false;
        }
        else
        {
            result = $"Saved {saved.Count} of {eventIds.Count} files. {failure}";
            failed = true;
        }
        if (report is not null) report(result, failed);
        else if (showShellResult) shell.ShowOperationError(result);
    }

    private static bool IsDownloadFailure(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or TimeoutException or
            CryptographicException or IOException or UnauthorizedAccessException or NotSupportedException or
            InvalidDataException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException;

    private static string DownloadFailureMessage(Exception ex) => ex switch
    {
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } or
            HttpRequestException { StatusCode: not null } => DescribeWorkspaceFailure(ex),
        // The wire client's own timeout arrives as a cancellation.
        HttpRequestException or HttpIOException or OperationCanceledException or TimeoutException =>
            "Couldn't reach the service. Check your connection and try again.",
        CryptographicException or InvalidDataException => "This file didn't pass its integrity check, so it wasn't saved.",
        Microsoft.Data.Sqlite.SqliteException => "Couldn't read this file from your vault. Try again.",
        // Offline starts have no session yet, and the wire client refuses the download with this.
        InvalidOperationException => "Couldn't download this file. Check that you're online and signed in, then try again.",
        _ => "Couldn't save this file. Check that there is enough space, then try again."
    };

    private void ShowDownloadError(string message)
    {
        if (pinLocked || stopped || stopping || shell is null) return;
        ShowShellContent();
        shell.ShowOperationError(message);
    }

    // An external-key vault always proves the unlock key again. Otherwise the device check runs only when
    // the owner turned on Verify downloads; the prompt names where the unencrypted copy will land.
    private async Task<bool> VerifyExportUnlockAsync(string destination, CancellationToken ct, bool opening = false)
    {
        if (lockMode == AppLockMode.RequireUnlockKey || !Store().CanUseDeviceUnlock)
        {
            var protector = new PassphraseVaultKeyProtector(
                token => opening
                    ? PromptForPassphraseAsync("Verify to open", "Enter your password to open the file in another app.", token)
                    : PromptForPassphraseAsync("Verify download", $"Enter your password to save an unencrypted copy to {destination}.", token),
                hardwareProtector: AntiClusterProtector());
            await new ProtectedVault(directory, protector).VerifyUnlockAsync(vault!, ct);
            return true;
        }
        if (!vault!.ReadPrivacyPreferences().VerifyDownloads) return true;
        string reason = opening
            ? "Open this file in another app. The app can read and keep a copy."
            : $"Save an unencrypted copy to {destination}. It will be outside YINWYR, and other apps may read or sync it.";
        return await ConfirmDevicePresenceAsync(reason, ct);
    }

    private async Task<bool> ConfirmDevicePresenceAsync(string reason, CancellationToken ct)
    {
        if (verifyDevice is null)
            throw new DeviceVerificationUnavailableException("Device verification isn't available on this device.");
        verifyingDevicePresence = true;
        try { return await verifyDevice(reason, ct) == DeviceVerificationResult.Verified; }
        finally { verifyingDevicePresence = false; }
    }

    // Names where this download will be saved, so the device prompt matches the copy.
    private static string ExportDestination(IReadOnlyList<AttachmentInfo> infos)
    {
        if (!OperatingSystem.IsAndroid()) return WindowsDownloadFolder();
        var folders = new List<string>();
        foreach (AttachmentInfo info in infos)
        {
            string folder = AttachmentExportFile.AndroidFolderName(info.Kind) + "/YINWYR";
            if (!folders.Contains(folder)) folders.Add(folder);
        }
        return string.Join(", ", folders);
    }

    private async Task<string> SaveDownloadedAttachmentAsync(AttachmentInfo info, byte[] bytes, CancellationToken ct,
        Func<bool>? stillAuthorized, AttachmentExportGate? commitGate = null)
    {
        if (OperatingSystem.IsAndroid())
        {
            if (androidGallerySave is null) throw new NotSupportedException("Saving to the gallery isn't available on this device.");
            string? saved = await Task.Run(() => androidGallerySave(info.Name, info.Kind, bytes, ct, stillAuthorized, commitGate), ct);
            if (string.IsNullOrWhiteSpace(saved)) throw new IOException("Couldn't save the file to the gallery.");
            return saved;
        }
        string folder = WindowsDownloadFolder();
        string file = await AttachmentExportFile.WriteAsync(folder, info.Name, bytes, ct, stillAuthorized, commitGate);
        return Path.Combine(folder, file);
    }

    private static string WindowsDownloadFolder() =>
        AttachmentExportFile.WindowsDownloadDirectory(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
}
