using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using System.Security.Cryptography;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Media;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    internal void ShowMobileAttachmentReview(string chatId)
    {
        if (!closed && route == AppRoute.Messages && selectedConversationId == chatId && (!Compact || compactDetailOpen))
            chatPane.ShowMobileAttachmentReview(chatId);
    }

    internal bool InsertPastedText(string chatId, Guid id, string text) =>
        selectedConversationId == chatId && route == AppRoute.Messages && chatPane.InsertPastedText(chatId, id, text);

    private void ReviewAttachmentSend(ConversationEntry chat, IReadOnlyList<AttachmentDraft> files, string? originalText,
        bool separateTextDraft)
    {
        if (chat.PeerAccountId is not { } peer || workspaceBusy || sheetScrim.IsVisible || selectedConversationId != chat.Id) return;
        if (!separateTextDraft)
        {
            AttachmentSendRequested?.Invoke(peer, chat.Id, files, originalText);
            return;
        }
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => CloseSheet();
        var send = new Button { Content = "Send attachments" };
        send.Classes.Add("primary");
        send.Click += (_, _) =>
        {
            if (workspaceBusy || selectedConversationId != chat.Id ||
                conversations.SingleOrDefault(c => c.Id == chat.Id) is not { Trust: FriendTrustState.Verified } live ||
                !live.StagedFiles.Select(d => d.Id).SequenceEqual(files.Select(d => d.Id))) { CloseSheet(); return; }
            CloseSheet();
            AttachmentSendRequested?.Invoke(peer, chat.Id, files, null);
        };
        string title = files.Count == 1 ? "Send the file without this message?" : $"Send {files.Count} files without this message?";
        ShowSheet(title, new TextBlock
        {
            Text = ChatPane.TextExcerpt(chatPane.CurrentDraft), MaxLines = 3,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.Wrap, Foreground = PrimaryBrush
        }, cancel, send);
    }

    internal string GetDocumentTargetName(string chatId, int filesToAdd)
    {
        var chat = conversations.SingleOrDefault(c => c.Id == chatId);
        if (!serviceAuthenticated || chat is not { Trust: FriendTrustState.Verified, PeerAccountId: not null } ||
            filesToAdd > 0 && (chat.StagedFiles.Count + filesToAdd > AttachmentDraft.MaxFiles ||
                chat.StagedFiles.Any(d => !d.IsRegularFile)))
            throw new InvalidOperationException("The conversation changed.");
        return chat.DisplayName;
    }

    private void ShowAttachmentActions(string chatId, MessageEntry message)
    {
        if (message.IsWithdrawn || message.Attachment is not { } info) return;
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
        if (AttachmentPresentation.IsPreviewableImage(info) && AccountAvailability.CanPreviewImages && localVault is { } vault)
        {
            IReadOnlyList<SharedAttachmentEntry> entries = [new(message.Id, info, 0)];
            int start = 0;
            if (message.Album is not null)
            {
                SharedAttachmentAlbum? album;
                try { album = vault.ReadSharedAttachmentAlbum(chatId, message.Id); }
                catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
                {
                    ShowOperationError("Couldn’t open this photo.");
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
        ShowAttachmentActions(chatId, message.Id, info);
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
        return await Task.Run(() => vault.OpenCachedImageAttachment(chatId, eventId, group, ct), ct).ConfigureAwait(false);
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

    private void ShowAttachmentActions(string chatId, string eventId, AttachmentInfo info, Action? back = null)
    {
        if (!serviceAuthenticated || !AccountAvailability.CanSendAttachments || workspaceBusy ||
            localVault is not { } vault) return;
        try { if (vault.ReadSharedAttachmentInfo(chatId, eventId) != info) return; }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        { ShowOperationError("Couldn’t verify the attachment."); return; }

        var close = new Button { Content = back is null ? "Close" : "Back to album" };
        close.Click += (_, _) => { if (back is null) CloseSheet(); else back(); };
        var export = new Button { Content = "Save a copy" };
        export.Click += async (_, _) =>
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null || !storage.CanSave) return;
            if (OperatingSystem.IsAndroid())
            {
                CloseSheet();
                AttachmentExportPickerRequested?.Invoke(chatId, eventId);
                return;
            }
            export.IsEnabled = false;
            try
            {
                var destination = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Save an unencrypted copy", SuggestedFileName = info.Name
                });
                if (destination is null || !serviceAuthenticated || workspaceBusy) return;
                CloseSheet();
                AttachmentExportRequested?.Invoke(chatId, eventId, destination);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
            {
                CloseSheet();
                ShowOperationError("Couldn’t open the save dialog.");
            }
            finally { export.IsEnabled = true; }
        };
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(AttachmentPresentation.Row(info, PrimaryBrush, SecondaryBrush));
        body.Children.Add(new TextBlock
        {
            Text = "Saving creates an unencrypted copy outside the vault.",
            TextWrapping = TextWrapping.Wrap, Foreground = SecondaryBrush
        });
        if (info.Kind == AttachmentKind.Text || info.Kind == AttachmentKind.Voice && AccountAvailability.CanUseVoiceNotes ||
            info.Kind == AttachmentKind.Audio && mediaPlaybackAvailable ||
            info.Kind == AttachmentKind.Sticker && AccountAvailability.CanUseStickers ||
            AccountAvailability.CanPreviewImages && AttachmentPresentation.IsPreviewableImage(info))
        {
            var preview = new Button { Content = info.Kind switch
            {
                AttachmentKind.Text => "Preview text",
                AttachmentKind.Voice => "Play voice note",
                AttachmentKind.Audio => "Play audio",
                AttachmentKind.Sticker => "View sticker",
                _ => "View image"
            } };
            preview.Click += (_, _) =>
            {
                CloseSheet();
                if (info.Kind == AttachmentKind.Image && AccountAvailability.CanPreviewImages)
                    AttachmentGalleryRequested?.Invoke(chatId, [new SharedAttachmentEntry(eventId, info, 0)], 0);
                else if (info.Kind == AttachmentKind.Audio && mediaPlaybackAvailable)
                    RequestAudioQueue(chatId, eventId, info);
                else AttachmentPreviewRequested?.Invoke(chatId, eventId);
            };
            ShowSheet("Attachment", body, close, preview, export);
        }
        else ShowSheet("Attachment", body, close, export);
    }

    internal async Task ReviewAttachmentTextAsync(string name, byte[] verifiedBytes, CancellationToken ct)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var text = new TextBlock { Foreground = PrimaryBrush, TextWrapping = TextWrapping.Wrap };
        var content = new ScrollViewer
        {
            MaxHeight = 360, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = text
        };
        var offsets = new Stack<int>();
        int offset = 0, nextOffset = 0;
        var previous = new Button { Content = "Previous" };
        var more = new Button { Content = "More" };
        var close = new Button { Content = "Close" };
        void LoadPage(int start)
        {
            text.Text = AttachmentTextPreview.DecodePage(verifiedBytes, start, out nextOffset);
            offset = start;
            content.Offset = default;
            previous.IsEnabled = offsets.Count > 0;
            more.IsVisible = nextOffset < verifiedBytes.Length;
        }
        void ShowPage(int start)
        {
            try { LoadPage(start); }
            catch (InvalidDataException)
            {
                text.Text = "This part of the file could not be read as UTF-8.";
                previous.IsEnabled = offsets.Count > 0;
                more.IsVisible = false;
            }
        }
        previous.Click += (_, _) => { if (!ct.IsCancellationRequested && offsets.TryPop(out int start)) ShowPage(start); };
        more.Click += (_, _) =>
        {
            if (ct.IsCancellationRequested || nextOffset >= verifiedBytes.Length) return;
            offsets.Push(offset);
            ShowPage(nextOffset);
        };
        close.Click += (_, _) => CloseSheet();
        content.DetachedFromVisualTree += (_, _) => finished.TrySetResult();
        try
        {
            ShowPage(0);
            ShowSheet(name, content, close, previous, more);
            await finished.Task.WaitAsync(ct);
        }
        finally
        {
            text.Text = "";
            if (sheetBody.Children.Contains(content)) CloseSheet();
        }
    }

    internal void ShowAttachmentSaved()
    {
        var close = new Button { Content = "Close" };
        close.Click += (_, _) => CloseSheet();
        ShowSheet("Copy saved", new TextBlock
        {
            Text = "The unencrypted copy is in the location you selected.",
            TextWrapping = TextWrapping.Wrap, Foreground = SecondaryBrush
        }, close);
    }
}
