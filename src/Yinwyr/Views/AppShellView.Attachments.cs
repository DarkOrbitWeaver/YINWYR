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
        if (message.Album is not null && ShowAttachmentAlbum(chatId, message.Id)) return;
        ShowAttachmentActions(chatId, message.Id, info);
    }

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

    private bool ShowAttachmentAlbum(string chatId, string eventId)
    {
        if (!serviceAuthenticated || !AccountAvailability.CanSendAttachments || workspaceBusy ||
            localVault is not { } vault) return false;
        SharedAttachmentAlbum? album;
        try { album = vault.ReadSharedAttachmentAlbum(chatId, eventId); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            ShowOperationError("Couldn’t open this album.");
            return true;
        }
        if (album is null) return false;
        var close = new Button { Content = "Close" };
        close.Click += (_, _) => CloseSheet();
        var entries = new UniformGrid { Columns = 3 };
        var previews = new List<(SharedAttachmentEntry Item, Border Art)>();
        foreach (var item in album.Items)
        {
            var icon = Icons.Stroke(AttachmentPresentation.Icon(item.Info.Kind), 26, SecondaryBrush);
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            icon.VerticalAlignment = VerticalAlignment.Center;
            var art = new Border
            {
                Height = 78, CornerRadius = new CornerRadius(7), Background = Palette.Inset,
                ClipToBounds = true, Child = icon
            };
            if (AccountAvailability.CanPreviewImages && AttachmentPresentation.IsPreviewableImage(item.Info))
                previews.Add((item, art));
            var open = new Button
            {
                Content = new StackPanel
                {
                    Spacing = 4, Children = { art, new TextBlock { Text = item.Info.Name, FontSize = 12,
                        Foreground = PrimaryBrush, TextTrimming = TextTrimming.CharacterEllipsis } }
                },
                Margin = new Thickness(3), Padding = new Thickness(4),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            Avalonia.Automation.AutomationProperties.SetName(open, $"Open {item.Info.Name}");
            ToolTip.SetTip(open, item.Info.Name);
            open.Click += (_, _) => ShowAttachmentActions(chatId, item.EventId, item.Info,
                () => { if (!ShowAttachmentAlbum(chatId, eventId)) CloseSheet(); });
            entries.Children.Add(open);
        }
        var body = new StackPanel { Spacing = 6 };
        if (album.Items.Count != album.ExpectedCount)
            body.Children.Add(new TextBlock { Text = $"{album.Items.Count} of {album.ExpectedCount} items available", Foreground = SecondaryBrush });
        body.Children.Add(entries);
        ShowSheet("Media album", body, close);
        if (previews.Count > 0)
        {
            var loading = new CancellationTokenSource();
            var bitmaps = new List<WriteableBitmap>();
            body.DetachedFromVisualTree += (_, _) =>
            {
                loading.Cancel();
                loading.Dispose();
                foreach (var bitmap in bitmaps) AttachmentBitmap.ClearAndDispose(bitmap);
                bitmaps.Clear();
            };
            _ = LoadAlbumPreviewsAsync(vault, chatId, body, previews, bitmaps, loading.Token);
        }
        return true;
    }

    private async Task LoadAlbumPreviewsAsync(EncryptedVault vault, string chatId, StackPanel body,
        IReadOnlyList<(SharedAttachmentEntry Item, Border Art)> previews, List<WriteableBitmap> bitmaps, CancellationToken ct)
    {
        if (chatId.Length != 64) return;
        byte[] group;
        try { group = Convert.FromHexString(chatId); }
        catch (FormatException) { return; }

        // Decode one cached image at a time. Opening an album must not download its contents.
        foreach (var (item, art) in previews)
        {
            byte[]? bytes = null;
            try
            {
                bytes = await Task.Run(() => vault.OpenCachedImageAttachment(chatId, item.EventId, group, ct), ct);
                if (bytes is null) continue;
                byte[] image = bytes;
                using var decoded = await Task.Run(() => AttachmentImageDecoder.DecodeThumbnail(image, ct), ct);
                ct.ThrowIfCancellationRequested();
                if (closed || !ReferenceEquals(vault, localVault) || !sheetBody.Children.Contains(body)) return;
                var bitmap = AttachmentBitmap.Create(decoded);
                bitmaps.Add(bitmap);
                art.Child = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or
                Microsoft.Data.Sqlite.SqliteException or CryptographicException) { }
            finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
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
            Text = "Saving creates an unencrypted copy outside the vault. You’ll need to verify your unlock key.",
            TextWrapping = TextWrapping.Wrap, Foreground = SecondaryBrush
        });
        if (info.Kind == AttachmentKind.Text || info.Kind == AttachmentKind.Voice && AccountAvailability.CanUseVoiceNotes ||
            info.Kind == AttachmentKind.Sticker && AccountAvailability.CanUseStickers ||
            AccountAvailability.CanPreviewImages && AttachmentPresentation.IsPreviewableImage(info))
        {
            var preview = new Button { Content = info.Kind switch
            {
                AttachmentKind.Text => "Preview text",
                AttachmentKind.Voice => "Play voice note",
                AttachmentKind.Sticker => "View sticker",
                _ => "View image"
            } };
            preview.Click += (_, _) => { CloseSheet(); AttachmentPreviewRequested?.Invoke(chatId, eventId); };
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
