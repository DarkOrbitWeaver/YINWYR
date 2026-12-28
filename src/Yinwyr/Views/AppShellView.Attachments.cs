using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using System.Security.Cryptography;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Media;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    internal void EnableExternalAttachmentOpening() => chatPane.ExternalAttachmentOpeningAvailable = true;

    internal void ShowMobileAttachmentReview(string chatId)
    {
        if (!closed && route == AppRoute.Messages && selectedConversationId == chatId && (!Compact || compactDetailOpen))
            chatPane.ShowMobileAttachmentReview(chatId);
    }

    internal void CompleteMediaLibraryAction(string chatId, IReadOnlyList<MediaLibraryStagedItem> staged,
        MediaLibraryAction action, bool accepted) =>
        chatPane.CompleteMediaLibraryAction(chatId, staged, action, accepted);

    internal ConversationEntry? ConversationFor(string chatId) =>
        conversations.FirstOrDefault(conversation => conversation.Id == chatId);

    internal AttachmentDraft? StagedDraftFor(string chatId, Guid id) =>
        ConversationFor(chatId)?.StagedFiles.FirstOrDefault(draft => draft.Id == id);

    internal bool InsertPastedText(string chatId, Guid id, string text) =>
        selectedConversationId == chatId && route == AppRoute.Messages && chatPane.InsertPastedText(chatId, id, text);

    private void ReviewAttachmentSend(ConversationEntry chat, IReadOnlyList<AttachmentDraft> files, string? originalText,
        bool separateTextDraft)
    {
        if (chat.PeerAccountId is not { } peer || workspaceBusy || sheetScrim.IsVisible || selectedConversationId != chat.Id) return;
        bool textFile = files.Any(file => file.IsTextDraft);
        string? rawText = separateTextDraft ? chatPane.CurrentDraft : originalText;
        string? text = rawText is null ? null : MessageText.Normalize(rawText);
        if (!textFile && string.IsNullOrEmpty(text)) text = null;
        long draftRevision = text is null ? 0 : CaptureDraftRevision(chat.Id, text);
        AttachmentSendRequested?.Invoke(peer, chat.Id, files, text, draftRevision);
    }

    internal string GetDocumentTargetName(string chatId, int filesToAdd)
    {
        var chat = conversations.SingleOrDefault(c => c.Id == chatId);
        if (chat is null || !(chat.IsSelfConversation
                ? localVault is not null
                : CanMessage && (chat.Trust is FriendTrustState.Verified or FriendTrustState.Pinned) && chat.PeerAccountId is not null))
            throw new InvalidOperationException("The conversation changed.");
        if (filesToAdd > 0 && (chat.StagedFiles.Count + filesToAdd > AttachmentDraft.MaxFiles ||
                chat.StagedFiles.Any(d => !d.IsRegularFile)))
            throw new InvalidOperationException("The conversation changed.");
        return chat.DisplayName;
    }

    private void OpenChatAttachment(string chatId, MessageEntry message)
    {
        if (message.IsWithdrawn || message.Attachment is not { } info) return;
        if (info.Kind == AttachmentKind.Voice && AccountAvailability.CanUseVoiceNotes)
        {
            PlayVoiceMessage(chatId, message.Id, info);
            return;
        }
        if (info.Kind == AttachmentKind.Audio && mediaPlaybackAvailable)
        {
            if (CurrentMediaEventId == message.Id && mediaBar.IsVisible)
            {
                RequestMediaPlayOrRetry();
                return;
            }
            RequestAudioQueue(chatId, message.Id, info);
            return;
        }
        bool previewableImage = AttachmentPresentation.IsPreviewableImage(info) && AccountAvailability.CanPreviewImages;
        bool playableVideo = info.Kind == AttachmentKind.Video && chatPane.VideoPlaybackAvailable;
        if ((previewableImage || playableVideo) && localVault is { } vault)
        {
            IReadOnlyList<SharedAttachmentEntry> entries = [new(message.Id, info, 0)];
            int start = 0;
            if (message.Album is not null)
            {
                SharedAttachmentAlbum? album;
                try { album = vault.ReadSharedAttachmentAlbum(chatId, message.Id); }
                catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
                {
                    ShowOperationError("Couldn't open this media.");
                    return;
                }
                if (album is { Items.Count: > 0 })
                {
                    entries = album.Items;
                    for (int i = 0; i < entries.Count; i++)
                        if (entries[i].EventId == message.Id) { start = i; break; }
                }
            }
            AttachmentGalleryRequested?.Invoke(chatId, entries, start);
            return;
        }
        OpenAttachmentItem(chatId, message.Id, info);
    }

    private void OpenAttachmentItem(string chatId, string eventId, AttachmentInfo info)
    {
        bool saved = conversations.FirstOrDefault(c => c.Id == chatId)?.IsSelfConversation == true;
        bool local = saved || localVault is not null;
        if ((!local && !serviceAuthenticated) || !AccountAvailability.CanSendAttachments || workspaceBusy) return;
        switch (info.Kind)
        {
            case AttachmentKind.Image when AttachmentPresentation.IsPreviewableImage(info) && AccountAvailability.CanPreviewImages:
                AttachmentGalleryRequested?.Invoke(chatId, [new SharedAttachmentEntry(eventId, info, 0)], 0);
                return;
            case AttachmentKind.Audio when mediaPlaybackAvailable:
                RequestAudioQueue(chatId, eventId, info);
                return;
            case AttachmentKind.Text:
            case AttachmentKind.Sticker when AccountAvailability.CanUseStickers:
                AttachmentPreviewRequested?.Invoke(chatId, eventId);
                return;
            case AttachmentKind.Voice when AccountAvailability.CanUseVoiceNotes:
                PlayVoiceMessage(chatId, eventId, info);
                return;
            case AttachmentKind.Video when chatPane.VideoPlaybackAvailable:
                AttachmentGalleryRequested?.Invoke(chatId, [new SharedAttachmentEntry(eventId, info, 0)], 0);
                return;
            case AttachmentKind.File when ExternalAttachmentOpenRequested is not null && AttachmentOpenFile.MimeType(info) is not null:
                ReviewExternalAttachmentOpen(chatId, eventId, info);
                return;
            default:
                AttachmentDownloadRequested?.Invoke(chatId, [eventId]);
                return;
        }
    }

    private void ReviewExternalAttachmentOpen(string chatId, string eventId, AttachmentInfo info)
    {
        if (closed || workspaceBusy || ExternalAttachmentOpenRequested is null || AttachmentOpenFile.MimeType(info) is null) return;
        if (localVault is null) return;

        var cancel = new Button { Content = "Cancel", Classes = { "secondary" } };
        cancel.Click += (_, _) => CloseSheet();
        var open = new Button { Content = "Open", Classes = { "primary" } };
        var body = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = info.Name, Foreground = PrimaryBrush, TextWrapping = TextWrapping.Wrap },
                new TextBlock
                {
                    Text = "The app you open it with can read and keep a copy.",
                    Foreground = SecondaryBrush,
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };
        open.Click += (_, _) =>
        {
            if (closed || !sheetBody.Children.Contains(body)) return;
            CloseSheet();
            ExternalAttachmentOpenRequested?.Invoke(chatId, eventId);
        };
        ShowSheet("Open in another app?", body, cancel, open);
        cancel.Focus();
    }
    private void PlayVoiceMessage(string chatId, string eventId, AttachmentInfo info)
    {
        if (!mediaPlaybackAvailable) return;
        if (CurrentMediaEventId == eventId && mediaBar.IsVisible)
        {
            RequestMediaPlayOrRetry();
            return;
        }
        // A voice note is its own one-item queue so it never joins or reshuffles music.
        AudioQueueRequested?.Invoke(chatId,
            [new AudioPlaybackItem(eventId, "Voice note", "Voice note", info.Size, IsVoice: true)], 0);
    }

    private int audioQueueRequestVersion;

    private void RequestAudioQueue(string chatId, string eventId, AttachmentInfo fallback) =>
        _ = RequestAudioQueueAsync(chatId, eventId, fallback);

    private async Task RequestAudioQueueAsync(string chatId, string eventId, AttachmentInfo fallback)
    {
        int version = ++audioQueueRequestVersion;
        var items = new List<AudioPlaybackItem>();
        int start = -1;
        if (localVault is { } vault && chatId.Length == 64)
        {
            try
            {
                // Load metadata in bounded pages so older songs are not cut off at the first 51 records.
                var shared = await Task.Run(() =>
                {
                    var all = new List<SharedAttachmentEntry>();
                    const int pageSize = 51;
                    for (int offset = 0; ; offset += pageSize)
                    {
                        var page = vault.ReadSharedAttachments(chatId, SharedAttachmentFilter.Audio, offset, pageSize);
                        all.AddRange(page);
                        if (page.Count < pageSize) break;
                    }
                    return all;
                });
                if (version != audioQueueRequestVersion) return;
                for (int i = shared.Count - 1; i >= 0; i--)
                {
                    var entry = shared[i];
                    if (entry.Info.Kind != AttachmentKind.Audio) continue;
                    if (entry.EventId == eventId) start = items.Count;
                    items.Add(new AudioPlaybackItem(entry.EventId, entry.Info.Name, AudioTitle(entry.Info.Name), entry.Info.Size));
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
            {
                items.Clear();
                start = -1;
            }
        }
        if (start < 0)
        {
            items.Clear();
            start = -1;
            var chat = conversations.FirstOrDefault(c => c.Id == chatId);
            if (chat is not null)
            {
                foreach (var message in chat.Messages)
                {
                    if (message.IsWithdrawn || message.Attachment is not { Kind: AttachmentKind.Audio } attachment) continue;
                    if (message.Id == eventId) start = items.Count;
                    items.Add(new AudioPlaybackItem(message.Id, attachment.Name, AudioTitle(attachment.Name), attachment.Size));
                }
            }
        }
        if (start < 0)
        {
            items.Add(new AudioPlaybackItem(eventId, fallback.Name, AudioTitle(fallback.Name), fallback.Size));
            start = 0;
        }
        if (version != audioQueueRequestVersion) return;
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            AudioQueueRequested?.Invoke(chatId, items, start);
        else
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => AudioQueueRequested?.Invoke(chatId, items, start));
    }

    private static string AudioTitle(string name) =>
        Path.GetFileNameWithoutExtension(name) is { Length: > 0 } title ? title : name;

    // Chat bubbles only decode bytes already verified and cached in the vault. No transport call.
    private static async Task<byte[]?> ReadCachedAttachmentImageAsync(EncryptedVault vault, string chatId, string eventId,
        CancellationToken ct)
    {
        if (!AccountAvailability.CanPreviewImages || chatId.Length != 64) return null;
        byte[] group;
        try { group = Convert.FromHexString(chatId); }
        catch (FormatException) { return null; }
        return await Task.Run(() =>
            vault.OpenCachedImageOrStickerAttachment(chatId, eventId, group, AccountAvailability.CanUseStickers, ct), ct)
            .ConfigureAwait(false);
    }

    // Cached voice bytes never trigger a download; the caller clears the returned buffer.
    private static async Task<byte[]?> ReadCachedVoiceAttachmentAsync(EncryptedVault vault, string chatId,
        string eventId, CancellationToken ct)
    {
        if (!AccountAvailability.CanUseVoiceNotes || chatId.Length != 64) return null;
        byte[] group;
        try { group = Convert.FromHexString(chatId); }
        catch (FormatException) { return null; }
        return await Task.Run(() => vault.OpenCachedVoiceAttachment(chatId, eventId, group, ct), ct)
            .ConfigureAwait(false);
    }

    private static async Task<CachedAudioPreview?> ReadCachedAudioPreviewAsync(EncryptedVault vault, string chatId,
        string eventId, CancellationToken ct)
    {
        if (!AccountAvailability.CanSendAttachments || chatId.Length != 64) return null;
        byte[] group;
        try { group = Convert.FromHexString(chatId); }
        catch (FormatException) { return null; }
        byte[]? bytes = await Task.Run(() => vault.OpenCachedAudioAttachment(chatId, eventId, group, ct), ct)
            .ConfigureAwait(false);
        if (bytes is null) return null;
        byte[]? artwork = null;
        WriteableBitmap? bitmap = null;
        try
        {
            TimeSpan? duration = AudioArtwork.TryGetDuration(bytes);
            artwork = AudioArtwork.TryExtract(bytes);
            if (artwork is not null)
            {
                try
                {
                    using var decoded = await Task.Run(() =>
                        AttachmentImageDecoder.DecodeThumbnail(artwork, ct, 128), ct).ConfigureAwait(false);
                    bitmap = AttachmentBitmap.Create(decoded);
                }
                catch (InvalidDataException) { }
            }
            return new CachedAudioPreview(duration, bitmap);
        }
        catch
        {
            if (bitmap is not null) AttachmentBitmap.ClearAndDispose(bitmap);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (artwork is not null) CryptographicOperations.ZeroMemory(artwork);
        }
    }

    internal async Task<bool> ReviewAttachmentTextAsync(string name, byte[] verifiedBytes, CancellationToken ct,
        bool canSaveCopy = false)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var text = new TextBlock { Foreground = PrimaryBrush, TextWrapping = TextWrapping.Wrap };
        var content = new ScrollViewer
        {
            MaxHeight = 360, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = text
        };
        var offsets = new Stack<int>();
        int offset = 0, nextOffset = 0;
        var previous = new Button { Content = "Previous", Classes = { "secondary" }, MinHeight = 44 };
        var next = new Button
        {
            Content = "Next", Classes = { "secondary" }, MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Right
        };
        var close = new Button { Content = "Close", Classes = { "secondary" } };
        var save = new Button { Content = "Save a copy", Classes = { "primary" } };
        Grid.SetColumn(next, 1);
        var navigation = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Children = { previous, next } };
        var preview = new StackPanel { Spacing = 8, Children = { content, navigation } };
        bool saveRequested = false;
        void LoadPage(int start)
        {
            text.Text = AttachmentTextPreview.DecodePage(verifiedBytes, start, out nextOffset);
            offset = start;
            content.Offset = default;
            previous.IsVisible = offsets.Count > 0;
            next.IsVisible = nextOffset < verifiedBytes.Length;
            navigation.IsVisible = previous.IsVisible || next.IsVisible;
        }
        void ShowPage(int start)
        {
            try { LoadPage(start); }
            catch (InvalidDataException)
            {
                text.Text = "This part of the file could not be read as UTF-8.";
                previous.IsVisible = offsets.Count > 0;
                next.IsVisible = false;
                navigation.IsVisible = previous.IsVisible;
            }
        }
        previous.Click += (_, _) =>
        {
            if (ct.IsCancellationRequested || !offsets.TryPop(out int start)) return;
            ShowPage(start);
            if (!previous.IsVisible && next.IsVisible) next.Focus();
        };
        next.Click += (_, _) =>
        {
            if (ct.IsCancellationRequested || nextOffset >= verifiedBytes.Length) return;
            offsets.Push(offset);
            ShowPage(nextOffset);
            if (!next.IsVisible) previous.Focus();
        };
        close.Click += (_, _) => CloseSheet();
        save.Click += (_, _) =>
        {
            saveRequested = !ct.IsCancellationRequested;
            CloseSheet();
        };
        preview.DetachedFromVisualTree += (_, _) => finished.TrySetResult();
        try
        {
            ShowPage(0);
            ShowSheet(name, preview, canSaveCopy ? [close, save] : [close]);
            await finished.Task.WaitAsync(ct);
            return saveRequested;
        }
        finally
        {
            text.Text = "";
            if (sheetBody.Children.Contains(preview)) CloseSheet();
        }
    }
}
