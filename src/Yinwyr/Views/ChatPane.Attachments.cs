using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal sealed record CachedAudioPreview(TimeSpan? Duration, WriteableBitmap? Artwork) : IDisposable
{
    public void Dispose()
    {
        if (Artwork is not null) AttachmentBitmap.ClearAndDispose(Artwork);
    }
}

internal sealed partial class ChatPane
{
    private readonly Border attachmentBar;
    private readonly Button voiceButton;
    private readonly TextBlock attachmentTitle = new();
    private readonly TextBlock attachmentStatus = new();
    private readonly TextBlock attachmentExcerpt = new();
    private readonly ContentControl attachmentIcon = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button attachmentRemove = new();
    private readonly Button attachmentReview = new();
    private readonly Grid specialAttachmentTile = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
    private readonly StackPanel desktopFileTiles = new() { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Border desktopStageHost = new() { IsVisible = false };
    private readonly Border desktopCaptionHost = new() { IsVisible = false };
    private Guid? selectedTrayFileId;
    private readonly Dictionary<Guid, Button> pasteInsertButtons = [];
    private readonly Dictionary<Guid, string> pendingCaptions = [];
    private TextBox? focusedCaptionBox;
    private readonly ScrollViewer fileTray = new()
    {
        IsVisible = false,
        HorizontalAlignment = HorizontalAlignment.Center,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
    };
    private readonly TextBlock fileTransferStatus = new() { Foreground = SecondaryBrush, FontSize = 12 };
    private readonly ProgressBar fileTransferProgress = new() { Height = 3, Minimum = 0, Maximum = 100, IsVisible = false };
    private readonly TextBlock fileDraftNotice = new() { Foreground = SecondaryBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly Border pendingUploadCard = new() { IsVisible = false };
    private readonly Border pendingUploadThumb = new();
    private readonly TextBlock pendingUploadTitle = new(), pendingUploadStatus = new();
    private readonly ProgressBar pendingUploadProgress = new();
    private IReadOnlyList<AttachmentDraft> renderedFiles = [];
    private readonly Dictionary<Guid, WriteableBitmap> fileThumbnails = [];
    internal Func<string, string, CancellationToken, Task<byte[]?>>? CachedImageReader;
    internal Func<string, string, CancellationToken, Task<DecodedAttachmentImage?>>? CachedVideoPosterReader;
    internal Func<string, string, CancellationToken, Task<CachedAudioPreview?>>? CachedAudioReader;
    internal Func<string, string, CancellationToken, Task<byte[]?>>? CachedVoiceReader;
    private readonly Dictionary<string, AudioCardVisuals> audioCards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, VoiceCardVisuals> voiceCards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (byte[] Peaks, TimeSpan Duration)> voiceMetadata = new(StringComparer.Ordinal);
    private readonly HashSet<string> voiceMetadataLoading = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim voiceMetadataGate = new(2, 2);
    private string? voicePlaybackEventId;
    private TimeSpan voicePlaybackPosition;
    private TimeSpan voicePlaybackDuration;
    private bool voicePlaybackPlaying;
    private string? audioPlaybackEventId;
    private TimeSpan audioPlaybackPosition;
    private TimeSpan audioPlaybackDuration;
    private bool audioPlaybackPlaying;
    private string? renderedTrayChat;
    private (Guid Removed, Guid? Next)? fileFocusAfterRemoval;
    private Border? dropOverlay;
    private bool attachmentAccess;
    private Guid? reviewedId;
    private string? reviewedText;
    private (string ChatId, string Text)? pendingTextReview;
    private AttachmentProgress? attachmentProgress;
    private string? transferFileName;
    private int transferNumber, transferCount;

    internal event Action<ConversationEntry, IReadOnlyList<IStorageFile>, IDisposable?>? FilesSelected;
    internal event Action<ConversationEntry, Bitmap>? ClipboardImageSelected;
    internal event Action<ConversationEntry, bool>? FilePickerRequested;
    internal event Action<ConversationEntry, VoiceRecordingGesture?>? VoiceNoteRequested;
    internal event Action<ConversationEntry, string>? TextAttachmentReviewRequested;
    internal event Action<ConversationEntry, Guid>? PastedTextInsertRequested;
    internal event Action<ConversationEntry, AttachmentDraft>? TextDraftPreviewRequested;
    internal event Action<ConversationEntry, IReadOnlyList<AttachmentDraft>, string?, bool>? AttachmentSendRequested;
    internal event Action<ConversationEntry, AttachmentDraft>? AttachmentRemoveRequested;
    internal event Action<ConversationEntry, AttachmentDraft, string?>? AttachmentCaptionRequested;
    internal event Action<ConversationEntry, AttachmentDraft>? VoiceDraftReviewRequested;
    internal Func<CancellationToken, Task<IReadOnlyList<StickerEntry>>>? StickerEntryLoader { get; set; }
    internal Func<string, StickerAction, Guid, Task>? StickerActionHandler { get; set; }
    internal event Action<ConversationEntry, AttachmentDraft>? StickerDraftReviewRequested;
    internal bool VideoPlaybackAvailable { get; set; }
    internal event Action<ConversationEntry, AttachmentDraft>? MediaDraftReviewRequested;
    internal event Action? AttachmentTransferCancelRequested;
    internal event Action<string, MessageEntry>? AttachmentOpenRequested;
    internal event Action<string, MessageEntry>? ExternalAttachmentOpenRequested;
    internal bool ExternalAttachmentOpeningAvailable { get; set; }
    internal event Action<string, MessageEntry>? AttachmentDownloadRequested;
    internal event Action<string>? AttachmentError;

    private bool CanViewAttachments => current?.IsSelfConversation == true
        ? AccountAvailability.CanSendAttachments
        : attachmentAccess;

    private bool CanShowAttachments => CanViewAttachments;

    private bool CanUseAttachmentsForDisplay => CanViewAttachments && current is { } chat && !chat.IsGroup &&
        (chat.IsSelfConversation || (messagingAccess || canQueueMessages) && chat is { Trust: FriendTrustState.Verified or FriendTrustState.Pinned, PeerAccountId: not null });

    private bool CanUseAttachments() => !workspaceBusy && CanUseAttachmentsForDisplay;

    private bool CanAddFilesForDisplay(int count = 1) => CanUseAttachmentsForDisplay && current is { } chat && count > 0 &&
        count <= AttachmentDraft.MaxFiles - chat.StagedFiles.Count && chat.StagedFiles.All(d => d.IsRegularFile);

    private bool CanAddFiles(int count = 1) => !workspaceBusy && CanAddFilesForDisplay(count);

    private AttachmentDraft? SpecialAttachment =>
        current?.StagedFiles is [var draft] && !draft.IsRegularFile ? draft : null;

    private Control GatedAttachmentRow(AttachmentInfo info)
    {
        var icon = new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(10),
            Background = Palette.DarkSurface, BorderBrush = Palette.IncomingBorder, BorderThickness = new Thickness(1),
            Child = Icons.Stroke(AttachmentPresentation.Icon(info.Kind), 18, SecondaryBrush)
        };
        var text = new StackPanel
        {
            Spacing = 1, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = info.Name, Foreground = PrimaryBrush, FontSize = 13.5,
                    FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1
                },
                new TextBlock
                {
                    Text = $"{AttachmentKindLabel(info.Kind)} · Unavailable",
                    Foreground = SecondaryBrush, FontSize = 11.5
                }
            }
        };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10,
            Children = { icon, text }
        };
        Grid.SetColumn(text, 1);
        return new Border
        {
            Background = Palette.Inset, BorderBrush = Palette.IncomingBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 8), MaxWidth = 292,
            HorizontalAlignment = HorizontalAlignment.Left, Child = grid
        };
    }
    private static string AttachmentKindLabel(AttachmentKind kind) => kind switch
    {
        AttachmentKind.Image => "Photo",
        AttachmentKind.Video => "Video",
        AttachmentKind.Audio => "Audio",
        AttachmentKind.Voice => "Voice note",
        AttachmentKind.Sticker => "Sticker",
        AttachmentKind.Text => "Text file",
        _ => "File"
    };

    private static string AudioAttachmentTitle(string name) =>
        System.IO.Path.GetFileNameWithoutExtension(name) is { Length: > 0 } title ? title : name;

    private TextBlock AttachmentCaption(string caption)
    {
        var block = new TextBlock
        {
            Foreground = PrimaryBrush,
            FontSize = MessageFontSize,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 4,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        block.Classes.Add("message-caption-text");
        block.Tag = caption;
        SetMessageText(block, caption);
        return block;
    }

    private Control AttachmentMessageBody(MessageEntry message, AttachmentInfo info,
        IReadOnlyList<MessageEntry>? album, Control? inlineFooter)
    {
        string caption = string.IsNullOrWhiteSpace(info.Caption) ? "" : info.Caption!.Trim();
        if (caption.Length == 0 && album is not null)
        {
            foreach (var item in album)
            {
                if (string.IsNullOrWhiteSpace(item.Attachment?.Caption)) continue;
                caption = item.Attachment!.Caption!.Trim();
                break;
            }
        }
        Action open = () =>
        {
            if (CanViewAttachments && !workspaceBusy && current is not null && IsCurrentMessage(message))
                AttachmentOpenRequested?.Invoke(current.Id, message);
        };

        if (album is { Count: > 1 } && info.Kind is AttachmentKind.Image or AttachmentKind.Video)
            return BuildAlbumAttachment(message, info, album, caption);

        if (info.Kind == AttachmentKind.Image) return BuildImageAttachment(message, info, caption, open);
        if (info.Kind == AttachmentKind.Sticker) return BuildStickerAttachment(message, info, open);
        if (info.Kind == AttachmentKind.Video) return BuildVideoAttachment(message, caption);
        if (info.Kind == AttachmentKind.Audio) return BuildAudioAttachment(message, info, caption, open, inlineFooter);
        if (info.Kind == AttachmentKind.Voice) return BuildVoiceAttachment(message, info, caption, open, inlineFooter);
        return BuildFileAttachment(message, info, caption, open, inlineFooter);
    }

    private void ActivateAttachment(MessageEntry message, Action open)
    {
        if (workspaceBusy || current is null || !IsCurrentMessage(message)) return;
        if (selectedMessages.Count > 0)
        {
            ToggleMessageSelection(message);
            return;
        }
        open();
    }

    private Control BuildAlbumAttachment(MessageEntry anchor, AttachmentInfo info,
        IReadOnlyList<MessageEntry> albumMessages, string caption)
    {
        var items = new List<MessageEntry>();
        foreach (var item in albumMessages)
        {
            if (item.IsWithdrawn || item.Attachment is not { Kind: AttachmentKind.Image or AttachmentKind.Video }) continue;
            items.Add(item);
            if (items.Count == 4) break;
        }
        if (items.Count <= 1)
        {
            return info.Kind == AttachmentKind.Image
                ? BuildImageAttachment(anchor, info, caption, () =>
                {
                    if (CanViewAttachments && !workspaceBusy && current is { } chat && IsCurrentMessage(anchor))
                        AttachmentOpenRequested?.Invoke(chat.Id, anchor);
                })
                : BuildVideoAttachment(anchor, caption);
        }

        double albumWidth = Math.Clamp(maxBubbleWidth - 24, 216, 336);
        const double gap = 3;
        double cellWidth = (albumWidth - gap) / 2;
        double cellHeight = Math.Clamp(cellWidth * 0.72, 88, 116);
        int expectedCount = Math.Max(anchor.Album?.Count ?? 0, albumMessages.Count);
        int hiddenCount = Math.Max(0, expectedCount - items.Count);
        var grid = new Grid
        {
            Width = albumWidth,
            ColumnSpacing = gap,
            RowSpacing = gap,
            ColumnDefinitions = new ColumnDefinitions("*,*")
        };

        if (items.Count == 2)
        {
            double rowHeight = Math.Clamp(cellHeight * 1.3, 124, 148);
            grid.RowDefinitions.Add(new RowDefinition(new GridLength(rowHeight)));
            AddTile(0, 0, 0, 1);
            AddTile(1, 1, 0, 1);
        }
        else
        {
            grid.RowDefinitions.Add(new RowDefinition(new GridLength(cellHeight)));
            grid.RowDefinitions.Add(new RowDefinition(new GridLength(cellHeight)));
            if (items.Count == 3)
            {
                AddTile(0, 0, 0, 2);
                AddTile(1, 1, 0, 1);
                AddTile(2, 1, 1, 1);
            }
            else
            {
                AddTile(0, 0, 0, 1);
                AddTile(1, 1, 0, 1);
                AddTile(2, 0, 1, 1);
                AddTile(3, 1, 1, 1);
            }
        }

        void AddTile(int itemIndex, int column, int row, int rowSpan)
        {
            bool more = hiddenCount > 0 && itemIndex == items.Count - 1;
            var tile = CreateAlbumTile(items[itemIndex], cellHeight, more, hiddenCount);
            if (items.Count == 2) tile.Height = Math.Clamp(cellHeight * 1.3, 124, 148);
            Grid.SetColumn(tile, column);
            Grid.SetRow(tile, row);
            Grid.SetRowSpan(tile, rowSpan);
            grid.Children.Add(tile);
        }

        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = Palette.DeepSurface,
            ClipToBounds = true,
            Child = grid
        });
        if (caption.Length > 0) stack.Children.Add(AttachmentCaption(caption));
        return stack;
    }

    private Button CreateAlbumTile(MessageEntry message, double height, bool showMore, int hiddenCount, bool single = false)
    {
        var info = message.Attachment!;
        var button = new Button
        {
            Height = height,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            Background = Palette.DarkSurface,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            MinWidth = 0
        };
        button.Classes.Add("link");
        button.Classes.Add("attachment-body");
        bool video = info.Kind == AttachmentKind.Video;
        bool download = video && !VideoPlaybackAvailable;
        string label = $"Open {info.Name}";
        if (download) label = $"Download {info.Name}";
        else if (video) label = $"Open video {info.Name}";
        AutomationProperties.SetName(button, label);

        var placeholder = new ContentControl
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = !video,
            Content = Icons.Stroke(Icons.Image, 22, SecondaryBrush)
        };
        var frame = new Border
        {
            Background = Palette.DeepSurface,
            ClipToBounds = true,
            Child = placeholder
        };
        var content = new Grid { ClipToBounds = true };
        content.Children.Add(frame);
        var downloadBadge = new Border
        {
            IsVisible = false,
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Background = Palette.Overlay,
            BorderBrush = Palette.Stroke,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(6),
            Child = Icons.Stroke(Icons.Download, 12, PrimaryBrush)
        };
        content.Children.Add(downloadBadge);
        if (video)
        {
            content.Children.Add(new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(18),
                Background = Palette.Overlay,
                BorderBrush = Palette.Stroke,
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = Icons.Stroke(download ? Icons.Download : Icons.Play, 16, PrimaryBrush)
            });
        }
        if (showMore)
        {
            // A light scrim keeps the last photo visible behind the +N count.
            content.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)),
                Child = new TextBlock
                {
                    Text = $"+{hiddenCount}",
                    FontSize = 24,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            });
        }
        button.Content = content;
        button.Click += (_, _) => ActivateAttachment(message, () =>
        {
            if (!CanViewAttachments || workspaceBusy || current is not { } chat || !IsCurrentMessage(message)) return;
            if (download) AttachmentDownloadRequested?.Invoke(chat.Id, message);
            else AttachmentOpenRequested?.Invoke(chat.Id, message);
        });

        if (current is { } target)
        {
            if (video)
                AttachCachedThumbnail(button, target.Id, message.Id, frame, placeholder, video: true, single: single);
            else if (AttachmentPresentation.IsPreviewableImage(info))
                AttachCachedThumbnail(button, target.Id, message.Id, frame, placeholder,
                    cached => downloadBadge.IsVisible = !cached);
        }
        if (video && single)
        {
            content.Children.Add(new Border
            {
                Background = Palette.VoicePlayScrim,
                CornerRadius = new CornerRadius(5), Padding = new Thickness(6, 3),
                Margin = new Thickness(8), VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Right, IsHitTestVisible = false,
                Child = new TextBlock { Text = AttachmentPresentation.Size(info.Size), Foreground = Brushes.White, FontSize = 11 }
            });
        }
        return button;
    }

    private Control BuildStickerAttachment(MessageEntry message, AttachmentInfo info, Action open)
    {
        double size = Math.Clamp(maxBubbleWidth - 24, 112, 168);
        var placeholder = new ContentControl
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Content = Icons.Stroke(Icons.Sticker, 32, SecondaryBrush)
        };
        var frame = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(10),
            Background = Brushes.Transparent,
            ClipToBounds = true,
            Child = placeholder
        };
        var button = new Button
        {
            Content = frame,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(10),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = message.IsOwn ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            MinWidth = 0
        };
        button.Classes.Add("link");
        button.Classes.Add("attachment-body");
        AutomationProperties.SetName(button, $"Sticker: {info.Name}");
        button.Click += (_, _) => ActivateAttachment(message, open);
        if (current is { } chat)
            AttachCachedThumbnail(button, chat.Id, message.Id, frame, placeholder, single: true);
        return button;
    }

    private Control BuildImageAttachment(MessageEntry message, AttachmentInfo info, string caption, Action open)
    {
        var placeholderLabel = new TextBlock { Text = "Photo", FontSize = 11.5, Foreground = SecondaryBrush };
        var placeholderIcon = new ContentControl { Content = Icons.Stroke(Icons.Image, 24, SecondaryBrush) };
        var placeholder = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 6,
            Children =
            {
                placeholderIcon,
                placeholderLabel
            }
        };
        double previewWidth = Math.Clamp(maxBubbleWidth - 12, 120, 248);
        var frame = new Border
        {
            Width = previewWidth,
            Height = Math.Round(previewWidth * 170 / 248),
            CornerRadius = new CornerRadius(12),
            Background = Palette.DeepSurface,
            ClipToBounds = true,
            Child = placeholder
        };
        var button = new Button
        {
            Content = frame,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(12),
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            MinWidth = 0
        };
        button.Classes.Add("link");
        button.Classes.Add("attachment-body");
        AutomationProperties.SetName(button, $"Open {info.Name}");
        button.Click += (_, _) => ActivateAttachment(message, open);
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(button);
        if (caption.Length > 0) stack.Children.Add(AttachmentCaption(caption));
        if (current is { } chat && AttachmentPresentation.IsPreviewableImage(info))
            AttachCachedThumbnail(button, chat.Id, message.Id, frame, placeholder,
                cached =>
                {
                    placeholderLabel.Text = cached ? "Photo" : "Tap to load";
                    placeholderIcon.Content = Icons.Stroke(cached ? Icons.Image : Icons.Download, 24, SecondaryBrush);
                });
        return stack;
    }

    private sealed class BubbleThumbnail
    {
        public required WriteableBitmap Bitmap { get; init; }
        public int Users { get; set; }
        public long LastUsed { get; set; }
    }

    private readonly Dictionary<(string ChatId, string EventId, bool Video), BubbleThumbnail> bubbleThumbnails = [];
    private const int MaxBubbleThumbnails = 32;
    private long bubbleThumbnailClock;

    private void AttachCachedThumbnail(Control owner, string chatId, string eventId, Border frame, Control placeholder,
        Action<bool>? cachedAvailability = null, bool video = false, bool single = false)
    {
        if (video ? CachedVideoPosterReader is null : CachedImageReader is null) return;
        var key = (chatId, eventId, video);
        Stretch stretch = single ? Stretch.Uniform : Stretch.UniformToFill;
        CancellationTokenSource? cancellation = null;
        WriteableBitmap? loaded = null;
        BubbleThumbnail? cachedEntry = null;

        void TrimBubbleThumbnails()
        {
            if (bubbleThumbnails.Count <= MaxBubbleThumbnails) return;
            var removable = bubbleThumbnails.Where(pair => pair.Value.Users == 0)
                .OrderBy(pair => pair.Value.LastUsed)
                .Take(bubbleThumbnails.Count - MaxBubbleThumbnails)
                .Select(pair => pair.Key)
                .ToArray();
            foreach (var remove in removable)
            {
                if (!bubbleThumbnails.Remove(remove, out var entry)) continue;
                AttachmentBitmap.ClearAndDispose(entry.Bitmap);
            }
        }

        void Show(BubbleThumbnail entry)
        {
            entry.Users++;
            entry.LastUsed = ++bubbleThumbnailClock;
            cachedEntry = entry;
            loaded = entry.Bitmap;
            frame.Child = new Image { Source = entry.Bitmap, Stretch = stretch };
            cachedAvailability?.Invoke(true);
        }

        void Stop()
        {
            var active = cancellation;
            cancellation = null;
            if (active is not null)
            {
                active.Cancel();
                active.Dispose();
            }
            if (loaded is null) return;
            frame.Child = placeholder;
            if (cachedEntry is not null)
            {
                cachedEntry.Users--;
                cachedEntry.LastUsed = ++bubbleThumbnailClock;
                cachedEntry = null;
                TrimBubbleThumbnails();
            }
            else
            {
                AttachmentBitmap.ClearAndDispose(loaded);
            }
            loaded = null;
        }

        void Start()
        {
            if (cancellation is not null || loaded is not null) return;
            if (bubbleThumbnails.TryGetValue(key, out var existing))
            {
                Show(existing);
                return;
            }
            var active = new CancellationTokenSource();
            cancellation = active;
            _ = LoadBubbleThumbnailAsync(chatId, eventId, frame, active.Token, bitmap =>
            {
                if (!ReferenceEquals(cancellation, active))
                {
                    AttachmentBitmap.ClearAndDispose(bitmap);
                    return;
                }
                if (bubbleThumbnails.TryGetValue(key, out var raced))
                {
                    // Another row decoded the same thumbnail first.
                    AttachmentBitmap.ClearAndDispose(bitmap);
                    Show(raced);
                    return;
                }
                var entry = new BubbleThumbnail { Bitmap = bitmap, Users = 1, LastUsed = ++bubbleThumbnailClock };
                bubbleThumbnails[key] = entry;
                cachedEntry = entry;
                loaded = bitmap;
                TrimBubbleThumbnails();
                cachedAvailability?.Invoke(true);
            }, () =>
            {
                if (ReferenceEquals(cancellation, active)) cachedAvailability?.Invoke(false);
            }, video, stretch);
        }

        owner.DetachedFromVisualTree += (_, _) => Stop();
        owner.AttachedToVisualTree += (_, _) => Start();
        if (owner.IsAttachedToVisualTree()) Start();
    }

    // Rows share decoded thumbnails while scrolling, so scrolling a photo or song row back
    // into view does not hit the vault and decode it again. Cleared when the workspace locks.
    internal void ClearBubbleThumbnails()
    {
        foreach (var pair in bubbleThumbnails.ToArray())
        {
            if (pair.Value.Users > 0) continue;
            bubbleThumbnails.Remove(pair.Key);
            AttachmentBitmap.ClearAndDispose(pair.Value.Bitmap);
        }
    }
    private Control BuildVideoAttachment(MessageEntry message, string caption)
    {
        double width = Math.Clamp(maxBubbleWidth - 12, 160, 292);
        var tile = CreateAlbumTile(message, width * 3 / 4, showMore: false, hiddenCount: 0, single: true);
        tile.CornerRadius = new CornerRadius(12);
        var frame = new Border
        {
            Width = width, CornerRadius = new CornerRadius(12), ClipToBounds = true, Child = tile,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var stack = new StackPanel { Spacing = 4, Children = { frame } };
        if (caption.Length > 0)
        {
            stack.Children.Add(new Border
            {
                Background = message.IsOwn ? OutgoingBrush : IncomingBrush,
                BorderBrush = message.IsOwn ? OutgoingBorder : IncomingBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(10, 6),
                MaxWidth = maxBubbleWidth,
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = AttachmentCaption(caption)
            });
        }
        return stack;
    }

    private Control BuildAudioAttachment(MessageEntry message, AttachmentInfo info, string caption, Action open,
        Control? footer)
    {
        double width = Math.Clamp(maxBubbleWidth - 24, 224, 292);
        var artworkImage = new Image { Stretch = Stretch.UniformToFill, IsVisible = false };
        RenderOptions.SetBitmapInterpolationMode(artworkImage, BitmapInterpolationMode.HighQuality);
        var playIcon = new ContentControl
        {
            Content = Icons.Stroke(Icons.Play, 18, Palette.VoicePlayInk, 2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        // The outer disc is the single media control. Without artwork it carries the
        // play glyph directly; over bright cover art a fixed dark scrim keeps it readable.
        var playBadge = new Border
        {
            Width = 26, Height = 26, CornerRadius = new CornerRadius(13),
            Background = null,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = playIcon
        };
        var artworkFrame = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(22),
            Background = Palette.VoicePlaySurface,
            BorderBrush = Palette.VoicePlayBorder,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = new Grid { Children = { artworkImage, playBadge } }
        };

        var titleText = new TextBlock
        {
            Text = AudioAttachmentTitle(info.Name),
            Foreground = PrimaryBrush,
            FontWeight = FontWeight.SemiBold,
            FontSize = 13.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        string sizeText = AttachmentPresentation.Size(info.Size);
        string fallbackMeta = $"Audio · {sizeText}";
        var metadataText = new TextBlock
        {
            Text = fallbackMeta,
            Foreground = SecondaryBrush,
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        var details = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { titleText }
        };
        var secondary = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        secondary.Children.Add(metadataText);
        if (footer is not null)
        {
            footer.HorizontalAlignment = HorizontalAlignment.Right;
            footer.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(footer, 1);
            secondary.Children.Add(footer);
        }
        details.Children.Add(secondary);
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 9,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { artworkFrame, details }
        };
        Grid.SetColumn(details, 1);
        var card = new Button
        {
            Content = row,
            Width = width,
            MinHeight = 40,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = PrimaryBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        card.Classes.Add("link");
        card.Classes.Add("attachment-body");
        AutomationProperties.SetName(card, $"Play {info.Name}");
        card.Click += (_, _) => ActivateAttachment(message, open);
        var visuals = new AudioCardVisuals(card, info.Name, playIcon, playBadge, artworkFrame, metadataText, sizeText, fallbackMeta);
        RegisterAudioCard(card, message.Id, visuals);
        var stack = new StackPanel { Spacing = 5 };
        stack.Children.Add(card);
        if (caption.Length > 0) stack.Children.Add(AttachmentCaption(caption));
        if (current is { } chat)
            AttachCachedAudio(card, chat.Id, message.Id, artworkImage, visuals);
        return stack;
    }

    private void RegisterAudioCard(Control owner, string eventId, AudioCardVisuals visuals)
    {
        owner.AttachedToVisualTree += (_, _) =>
        {
            audioCards[eventId] = visuals;
            ApplyAudioCard(eventId, visuals);
        };
        owner.DetachedFromVisualTree += (_, _) =>
        {
            if (audioCards.TryGetValue(eventId, out var current) && ReferenceEquals(current, visuals))
                audioCards.Remove(eventId);
        };
        if (owner.IsAttachedToVisualTree())
        {
            audioCards[eventId] = visuals;
            ApplyAudioCard(eventId, visuals);
        }
    }

    internal void UpdateAudioPlayback(string? eventId, TimeSpan position, TimeSpan duration, bool playing)
    {
        audioPlaybackEventId = eventId;
        audioPlaybackPosition = position;
        audioPlaybackDuration = duration;
        audioPlaybackPlaying = playing;
        foreach (var pair in audioCards) ApplyAudioCard(pair.Key, pair.Value);
        // Voice notes use the same media controller as songs but keep their own
        // inline bubble state and stay out of the music queue.
        UpdateVoicePlayback(eventId, position, duration, playing);
        UpdateMobileReviewAudioState(eventId, position, duration, playing);
    }

    private void ApplyAudioCard(string eventId, AudioCardVisuals visuals)
    {
        bool active = audioPlaybackEventId == eventId;
        bool showingPause = active && audioPlaybackPlaying;
        bool pauseChanged = visuals.ShowingPause != showingPause;
        if (pauseChanged || visuals.ShowingArtwork != visuals.HasArtwork)
        {
            IBrush ink = visuals.HasArtwork ? Brushes.White : Palette.VoicePlayInk;
            visuals.PlayIcon.Content = Icons.Stroke(showingPause ? Icons.Pause : Icons.Play, 18, ink, 2);
            visuals.PlayBadge.Background = visuals.HasArtwork ? Palette.VoicePlayScrim : null;
            visuals.ArtworkFrame.Background = visuals.HasArtwork ? Palette.DarkSurface : Palette.VoicePlaySurface;
            visuals.ArtworkFrame.BorderBrush = visuals.HasArtwork ? Brushes.Transparent : Palette.VoicePlayBorder;
            visuals.ArtworkFrame.BorderThickness = new Thickness(visuals.HasArtwork ? 0 : 1);
            visuals.ShowingPause = showingPause;
            visuals.ShowingArtwork = visuals.HasArtwork;
        }
        if (pauseChanged)
            AutomationProperties.SetName(visuals.Owner, $"{(showingPause ? "Pause" : "Play")} {visuals.Name}");
        string staticText = visuals.Duration is { } cached
            ? $"{FormatAudioTime(cached)} · {visuals.SizeText}"
            : visuals.FallbackMeta;
        string metadata = active && audioPlaybackDuration > TimeSpan.Zero
            ? $"{FormatAudioTime(audioPlaybackPosition)} / {FormatAudioTime(audioPlaybackDuration)}"
            : staticText;
        if (!string.Equals(visuals.Metadata.Text, metadata, StringComparison.Ordinal))
            visuals.Metadata.Text = metadata;
    }

    private void AttachCachedAudio(Control owner, string chatId, string eventId, Image artworkImage,
        AudioCardVisuals visuals)
    {
        if (CachedAudioReader is null) return;
        CancellationTokenSource? cancellation = null;
        CachedAudioPreview? preview = null;
        void Apply(CachedAudioPreview? value)
        {
            if (value?.Artwork is not null)
            {
                artworkImage.Source = value.Artwork;
                artworkImage.IsVisible = true;
            }
            else
            {
                artworkImage.Source = null;
                artworkImage.IsVisible = false;
            }
            visuals.Duration = value?.Duration;
            visuals.HasArtwork = value?.Artwork is not null;
            ApplyAudioCard(eventId, visuals);
        }
        void Stop()
        {
            var active = cancellation;
            cancellation = null;
            if (active is not null)
            {
                active.Cancel();
                active.Dispose();
            }
            preview?.Dispose();
            preview = null;
            Apply(null);
        }
        void Start()
        {
            if (cancellation is not null || preview is not null) return;
            var active = new CancellationTokenSource();
            cancellation = active;
            _ = LoadCachedAudioAsync(active);
        }
        async Task LoadCachedAudioAsync(CancellationTokenSource active)
        {
            try
            {
                CachedAudioPreview? loaded = await CachedAudioReader(chatId, eventId, active.Token);
                if (active.IsCancellationRequested || !ReferenceEquals(cancellation, active))
                {
                    loaded?.Dispose();
                    return;
                }
                preview?.Dispose();
                preview = loaded;
                Apply(preview);
            }
            catch (OperationCanceledException) when (active.IsCancellationRequested) { }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or
                Microsoft.Data.Sqlite.SqliteException or System.Security.Cryptography.CryptographicException)
            {
                System.Diagnostics.Trace.TraceWarning($"Cached audio preview failed ({ex.GetType().Name}).");
            }
        }
        owner.DetachedFromVisualTree += (_, _) => Stop();
        owner.AttachedToVisualTree += (_, _) => Start();
        Start();
    }

    private static string FormatAudioTime(TimeSpan value) => value.TotalHours >= 1
        ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
        : $"{value.Minutes}:{value.Seconds:00}";

    private sealed class VoiceCardVisuals(Button owner, TextBlock durationText, ContentControl playIcon,
        VoiceMessageWaveform waveform, TimeSpan duration)
    {
        public Button Owner { get; } = owner;
        public TextBlock DurationText { get; } = durationText;
        public ContentControl PlayIcon { get; } = playIcon;
        public VoiceMessageWaveform Waveform { get; } = waveform;
        public bool Seeking { get; set; }
        public TimeSpan Duration { get; set; } = duration;
        public bool? ShowingPause { get; set; }
    }

    private sealed class AudioCardVisuals(Button owner, string name, ContentControl playIcon, Border playBadge,
        Border artworkFrame, TextBlock metadata, string sizeText, string fallbackMeta)
    {
        public Button Owner { get; } = owner;
        public string Name { get; } = name;
        public ContentControl PlayIcon { get; } = playIcon;
        public Border PlayBadge { get; } = playBadge;
        public Border ArtworkFrame { get; } = artworkFrame;
        public TextBlock Metadata { get; } = metadata;
        public string SizeText { get; } = sizeText;
        public string FallbackMeta { get; } = fallbackMeta;
        public TimeSpan? Duration { get; set; }
        public bool HasArtwork { get; set; }
        public bool? ShowingPause { get; set; }
        public bool? ShowingArtwork { get; set; }
    }

    internal event Action<string, TimeSpan>? VoiceSeekRequested;

    private void BindVoiceSeek(MessageEntry message, VoiceCardVisuals card)
    {
        var wave = card.Waveform;
        IPointer? pointer = null;
        Point start = default;
        bool CanSeek() => voicePlaybackEventId == message.Id && voicePlaybackDuration > TimeSpan.Zero &&
            selectedMessages.Count == 0 && !workspaceBusy && IsCurrentMessage(message);

        double Fraction(Point point) => Math.Clamp(point.X / Math.Max(1, wave.Bounds.Width), 0, 1);
        void Cancel()
        {
            pointer = null;
            card.Seeking = false;
            ApplyVoiceCard(message.Id, card);
        }

        card.Owner.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (pointer is not null || !CanSeek() || !e.GetCurrentPoint(card.Owner).Properties.IsLeftButtonPressed) return;
            start = e.GetPosition(wave);
            if (start.X >= 0 && start.X <= wave.Bounds.Width) pointer = e.Pointer;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        card.Owner.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            var point = e.GetPosition(wave);
            if (!card.Seeking)
            {
                var delta = point - start;
                if (Math.Abs(delta.Y) > 8 && Math.Abs(delta.Y) >= Math.Abs(delta.X)) { pointer = null; return; }
                if (Math.Abs(delta.X) < 8 || Math.Abs(delta.X) < Math.Abs(delta.Y) * 1.5 || !CanSeek()) return;
                // Transfer capture from the play button only after horizontal intent is clear.
                card.Seeking = true;
                e.Pointer.Capture(wave);
                if (e.Pointer.Captured != wave) { Cancel(); return; }
            }
            double fraction = Fraction(point);
            wave.SetProgress(fraction);
            card.DurationText.Text = FormatAudioTime(voicePlaybackDuration * fraction);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        card.Owner.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            pointer = null;
            if (!card.Seeking) return;
            e.Handled = true;
            double fraction = Fraction(e.GetPosition(wave));
            e.Pointer.Capture(null);
            if (CanSeek()) VoiceSeekRequested?.Invoke(message.Id, voicePlaybackDuration * fraction);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        wave.PointerCaptureLost += (_, _) => Cancel();
        card.Owner.PointerCaptureLost += (_, e) =>
        {
            if (pointer == e.Pointer && !card.Seeking) pointer = null;
        };
    }

    private Control BuildVoiceAttachment(MessageEntry message, AttachmentInfo info, string caption, Action open, Control? footer)
    {
        double width = Math.Clamp(maxBubbleWidth - 24, 228, 292);
        var playIcon = new ContentControl
        {
            Content = Icons.Stroke(Icons.Play, 21, Palette.VoicePlayInk, 2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var playFrame = new Border
        {
            Width = 44, Height = 44, CornerRadius = new CornerRadius(22),
            Background = Palette.VoicePlaySurface, BorderBrush = Palette.VoicePlayBorder,
            BorderThickness = new Thickness(1), Child = playIcon
        };
        var waveform = new VoiceMessageWaveform { Height = 36, VerticalAlignment = VerticalAlignment.Center };
        TimeSpan duration = TimeSpan.FromSeconds(Math.Max(1,
            (info.Size - VoiceNotePcm.HeaderBytes) / 2.0 / VoiceNotePcm.SampleRate));
        if (voiceMetadata.TryGetValue(message.Id, out var known))
        {
            duration = known.Duration;
            waveform.SetPeaks(known.Peaks.ToArray());
        }
        var durationText = new TextBlock
        {
            Text = FormatAudioTime(duration), FontSize = 11.5, Foreground = SecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left
        };
        var times = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(54, 0, 2, 0),
            Children = { durationText }
        };
        if (footer is not null)
        {
            Grid.SetColumn(footer, 1);
            times.Children.Add(footer);
        }
        var playWaveRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10,
            VerticalAlignment = VerticalAlignment.Center, Children = { playFrame, waveform }
        };
        Grid.SetColumn(waveform, 1);
        var content = new StackPanel { Spacing = 3, Children = { playWaveRow, times } };
        var card = new Button
        {
            Content = content, Width = width, MinHeight = 60, Padding = new Thickness(2, 2, 4, 2),
            CornerRadius = new CornerRadius(10), Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Foreground = PrimaryBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        card.Classes.Add("link");
        card.Classes.Add("attachment-body");
        card.Classes.Add("media-card");
        var visuals = new VoiceCardVisuals(card, durationText, playIcon, waveform, duration);
        card.Click += (_, _) => ActivateAttachment(message, open);
        BindVoiceSeek(message, visuals);
        RegisterVoiceCard(card, message.Id, visuals);
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(card);
        if (caption.Length > 0) stack.Children.Add(AttachmentCaption(caption));
        return stack;
    }

    private void StartCachedVoiceMetadataLoad(Control owner, string chatId, string eventId)
    {
        if (CachedVoiceReader is not { } read || voiceMetadata.ContainsKey(eventId) ||
            !AccountAvailability.CanUseVoiceNotes || !voiceMetadataLoading.Add(eventId)) return;
        var cancellation = new CancellationTokenSource();
        owner.DetachedFromVisualTree += (_, _) =>
        {
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        };
        _ = LoadAsync();

        async Task LoadAsync()
        {
            byte[]? bytes = null;
            bool entered = false;
            try
            {
                await voiceMetadataGate.WaitAsync(cancellation.Token);
                entered = true;
                if (cancellation.IsCancellationRequested || voiceMetadata.ContainsKey(eventId)) return;
                bytes = await read(chatId, eventId, cancellation.Token);
                if (bytes is null || cancellation.IsCancellationRequested) return;
                byte[] copy = bytes;
                using var note = await Task.Run(() => VoiceNotePcm.DecodeWave(copy), cancellation.Token);
                if (cancellation.IsCancellationRequested) return;
                UpdateVoiceMetadata(eventId, note.Waveform(32), note.Duration);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException or
                CryptographicException or Microsoft.Data.Sqlite.SqliteException) { }
            finally
            {
                if (entered) voiceMetadataGate.Release();
                voiceMetadataLoading.Remove(eventId);
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
                cancellation.Dispose();
            }
        }
    }

    private void ClearVoiceMetadata()
    {
        foreach (var entry in voiceMetadata.Values) CryptographicOperations.ZeroMemory(entry.Peaks);
        voiceMetadata.Clear();
    }
    private void RegisterVoiceCard(Control owner, string eventId, VoiceCardVisuals visuals)
    {
        void OnAttached()
        {
            voiceCards[eventId] = visuals;
            if (voiceMetadata.TryGetValue(eventId, out var known))
            {
                visuals.Duration = known.Duration;
                visuals.Waveform.SetPeaks(known.Peaks.ToArray());
            }
            ApplyVoiceCard(eventId, visuals);
            if (!voiceMetadata.ContainsKey(eventId) && current is { } chat)
                StartCachedVoiceMetadataLoad(owner, chat.Id, eventId);
        }
        owner.AttachedToVisualTree += (_, _) => OnAttached();
        owner.DetachedFromVisualTree += (_, _) =>
        {
            if (voiceCards.TryGetValue(eventId, out var active) && ReferenceEquals(active, visuals))
                voiceCards.Remove(eventId);
        };
        if (owner.IsAttachedToVisualTree()) OnAttached();
    }

    internal void UpdateVoiceMetadata(string eventId, byte[] peaks, TimeSpan duration)
    {
        if (voiceMetadata.Remove(eventId, out var previous)) CryptographicOperations.ZeroMemory(previous.Peaks);
        voiceMetadata[eventId] = (peaks, duration);
        if (!voiceCards.TryGetValue(eventId, out var visuals)) return;
        visuals.Duration = duration;
        visuals.Waveform.SetPeaks(peaks.ToArray());
        ApplyVoiceCard(eventId, visuals);
    }

    internal void UpdateVoicePlayback(string? eventId, TimeSpan position, TimeSpan duration, bool playing)
    {
        if (voicePlaybackEventId == eventId && duration == voicePlaybackDuration && playing == voicePlaybackPlaying)
        {
            voicePlaybackPosition = position;
            if (eventId is not null && duration > TimeSpan.Zero && voiceCards.TryGetValue(eventId, out var active) && !active.Seeking)
                active.Waveform.SetProgress(position / duration);
            return;
        }
        voicePlaybackEventId = eventId;
        voicePlaybackPosition = position;
        voicePlaybackDuration = duration;
        voicePlaybackPlaying = playing;
        foreach (var pair in voiceCards) ApplyVoiceCard(pair.Key, pair.Value);
    }

    private void ApplyVoiceCard(string eventId, VoiceCardVisuals visuals)
    {
        if (visuals.Seeking) return;
        bool active = voicePlaybackEventId == eventId;
        bool showingPause = active && voicePlaybackPlaying;
        string durationLabel = FormatAudioTime(visuals.Duration);
        if (visuals.ShowingPause != showingPause)
        {
            visuals.ShowingPause = showingPause;
            visuals.PlayIcon.Content = Icons.Stroke(showingPause ? Icons.Pause : Icons.Play, 21, Palette.VoicePlayInk, 2);
            AutomationProperties.SetName(visuals.Owner, $"{(showingPause ? "Pause" : "Play")} voice message, {durationLabel}");
        }
        if (!string.Equals(visuals.DurationText.Text, durationLabel, StringComparison.Ordinal))
            visuals.DurationText.Text = durationLabel;
        double progress = active && voicePlaybackDuration > TimeSpan.Zero
            ? Math.Clamp(voicePlaybackPosition.TotalSeconds / voicePlaybackDuration.TotalSeconds, 0, 1) : 0;
        visuals.Waveform.SetProgress(progress);
    }

    private Control BuildFileAttachment(MessageEntry message, AttachmentInfo info, string caption, Action open,
        Control? footer)
    {
        bool canOpen = info.Kind == AttachmentKind.Text ||
            ExternalAttachmentOpeningAvailable && AttachmentOpenFile.MimeType(info) is not null;
        string action = canOpen ? "Open" : "Save a copy";
        double width = Math.Clamp(maxBubbleWidth - 24, 218, 292);
        var icon = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(11),
            Background = Palette.DarkSurface,
            BorderBrush = Palette.IncomingBorder,
            BorderThickness = new Thickness(1),
            Child = Icons.Stroke(AttachmentPresentation.Icon(info.Kind), 19, SecondaryBrush)
        };
        var details = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        details.Children.Add(new TextBlock
        {
            Text = info.Name,
            Foreground = PrimaryBrush,
            FontWeight = FontWeight.SemiBold,
            FontSize = 13.5 * textScale,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        });
        var metadata = new TextBlock
        {
            Text = $"{AttachmentKindLabel(info.Kind)} · {AttachmentPresentation.Size(info.Size)}",
            Foreground = SecondaryBrush,
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center
        };
        var secondary = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Children = { metadata }
        };
        if (footer is not null)
        {
            Grid.SetColumn(footer, 1);
            secondary.Children.Add(footer);
        }
        details.Children.Add(secondary);
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(canOpen ? "Auto,*" : "Auto,*,Auto"),
            ColumnSpacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { icon, details }
        };
        Grid.SetColumn(details, 1);
        if (!canOpen)
        {
            var download = Icons.Stroke(Icons.Download, 18, PrimaryBrush);
            download.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(download, 2);
            row.Children.Add(download);
        }
        var card = new Button
        {
            Content = row,
            Width = width,
            Padding = new Thickness(2),
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            MinWidth = 0
        };
        card.Classes.Add("link");
        card.Classes.Add("attachment-body");
        AutomationProperties.SetName(card, $"{action} {info.Name}");
        if (!canOpen) ToolTip.SetTip(card, action);
        card.Click += (_, _) => ActivateAttachment(message, open);
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(card);
        if (caption.Length > 0) stack.Children.Add(AttachmentCaption(caption));
        return stack;
    }

    private async Task LoadBubbleThumbnailAsync(string chatId, string eventId, Border frame, CancellationToken ct,
        Action<WriteableBitmap> loaded, Action? cacheMissed, bool video, Stretch stretch)
    {
        try
        {
            using var decoded = video
                ? await CachedVideoPosterReader!(chatId, eventId, ct)
                : await ReadBubbleImageAsync(chatId, eventId, ct);
            ct.ThrowIfCancellationRequested();
            if (decoded is null)
            {
                cacheMissed?.Invoke();
                return;
            }
            var bitmap = AttachmentBitmap.Create(decoded);
            if (ct.IsCancellationRequested)
            {
                AttachmentBitmap.ClearAndDispose(bitmap);
                return;
            }
            // Keep the reserved frame when the bitmap arrives so the timeline doesn't jump.
            frame.Child = new Image
            {
                Source = bitmap,
                Stretch = stretch
            };
            loaded(bitmap);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or CryptographicException or
            Microsoft.Data.Sqlite.SqliteException or IOException) { }
    }

    private async Task<DecodedAttachmentImage?> ReadBubbleImageAsync(string chatId, string eventId, CancellationToken ct)
    {
        byte[]? bytes = await CachedImageReader!(chatId, eventId, ct);
        if (bytes is null) return null;
        try { return await Task.Run(() => AttachmentImageDecoder.DecodeThumbnail(bytes, ct, 320), ct); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private Border BuildAttachmentBar()
    {
        attachmentTitle.FontWeight = Avalonia.Media.FontWeight.SemiBold;
        attachmentTitle.Foreground = PrimaryBrush;
        attachmentTitle.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
        attachmentStatus.Foreground = SecondaryBrush;
        attachmentStatus.FontSize = 12;
        attachmentStatus.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        attachmentExcerpt.Foreground = SecondaryBrush;
        attachmentExcerpt.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
        attachmentExcerpt.IsVisible = false;
        attachmentRemove.Content = "Remove";
        attachmentRemove.Classes.Add("secondary");
        attachmentReview.Content = "Review recording";
        attachmentReview.Classes.Add("secondary");
        attachmentReview.HorizontalAlignment = HorizontalAlignment.Left;
        attachmentReview.Click += (_, _) =>
        {
            if (!CanUseAttachments() || current is not { } chat || SpecialAttachment is not { } draft) return;
            if (draft.Info.Kind == AttachmentKind.Voice) VoiceDraftReviewRequested?.Invoke(chat, draft);
            else if (draft.Info.Kind == AttachmentKind.Sticker) StickerDraftReviewRequested?.Invoke(chat, draft);
        };
        attachmentRemove.Click += (_, _) =>
        {
            if (attachmentProgress is not null && workspaceBusy)
            {
                AttachmentTransferCancelRequested?.Invoke();
                return;
            }
            if (CanUseAttachments() && current is { } chat && SpecialAttachment is { } draft)
                AttachmentRemoveRequested?.Invoke(chat, draft);
        };
        var details = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children = { attachmentTitle, attachmentExcerpt, attachmentStatus } };
        specialAttachmentTile.Children.Add(attachmentIcon);
        Grid.SetColumn(details, 1);
        specialAttachmentTile.Children.Add(details);
        fileTray.Content = desktopFileTiles;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(attachmentReview);
        actions.Children.Add(attachmentRemove);
        var grid = new StackPanel { Spacing = 8 };
        grid.Children.Add(specialAttachmentTile);
        grid.Children.Add(desktopStageHost);
        grid.Children.Add(desktopCaptionHost);
        grid.Children.Add(fileTray);
        grid.Children.Add(fileTransferStatus);
        grid.Children.Add(fileTransferProgress);
        grid.Children.Add(fileDraftNotice);
        grid.Children.Add(actions);
        return new Border
        {
            IsVisible = false, Background = InsetBrush, CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8), Margin = new Thickness(0, 0, 0, 6), Child = grid
        };
    }

    private void RequestTextReview(ConversationEntry chat, string text)
    {
        pendingTextReview = (chat.Id, text);
        TextAttachmentReviewRequested?.Invoke(chat, text);
    }

    private void UpdateAttachmentBar()
    {
        if (editingMessage is not null)
        {
            attachButton.IsVisible = false;
            voiceButton.IsVisible = false;
            sendButton.IsVisible = true;
            attachmentBar.IsVisible = false;
            mobileDraftReviewButton.IsVisible = false;
            if (dropOverlay is not null) dropOverlay.IsVisible = false;
            return;
        }
        attachButton.IsVisible = CanShowAttachments && current is not null;
        attachButton.IsEnabled = CanAddFilesForDisplay();
        if (mobilePickerHost.IsVisible) UpdatePickerSwitch();
        var draft = SpecialAttachment;
        var files = current?.StagedFiles ?? [];
        UpdateVoiceButtonVisibility();
        if (draft?.Id != reviewedId)
        {
            reviewedId = draft?.Id;
            // A restored draft may have changed since it was staged. Require a new review
            // unless this view just requested the exact text for this conversation.
            reviewedText = draft?.IsTextDraft == true && pendingTextReview?.ChatId == current?.Id
                ? pendingTextReview?.Text : null;
            attachmentIcon.Content = draft is null ? null : Icons.Stroke(AttachmentPresentation.Icon(draft.Info.Kind), 23, SecondaryBrush);
            if (draft is not null && pendingTextReview?.ChatId == current?.Id) pendingTextReview = null;
        }
        bool uploadActive = workspaceBusy && files.Count > 0 &&
            (attachmentProgress is not null || transferFileName is not null);
        bool showMobileDraftReview = HasMobileFiles && current is not null && !uploadActive &&
            !replies.ContainsKey(current.Id);
        mobileDraftReviewButton.IsVisible = showMobileDraftReview;
        if (showMobileDraftReview)
        {
            string count = files.Count == 1 ? "1 attachment" : $"{files.Count} attachments";
            string label = $"Review {count}";
            if (!string.Equals(mobileDraftReviewText.Text, label, StringComparison.Ordinal))
                mobileDraftReviewText.Text = label;
            AutomationProperties.SetName(mobileDraftReviewButton, label);
            ToolTip.SetTip(mobileDraftReviewButton, "Review attachments");
        }
        UpdatePendingUploadCard(current, uploadActive);
        bool hasFiles = CanShowAttachments && files.Count > 0;
        attachmentBar.IsVisible = hasFiles && (!HasMobileFiles || uploadActive || replies.ContainsKey(current!.Id));
        if (dropOverlay is not null && !CanAddFiles()) dropOverlay.IsVisible = false;
        specialAttachmentTile.IsVisible = draft is not null;
        bool showDesktopStage = !OperatingSystem.IsAndroid() && draft is null && attachmentBar.IsVisible;
        fileTray.IsVisible = showDesktopStage;
        if (!showDesktopStage)
        {
            desktopStageHost.IsVisible = false;
            desktopStageHost.Child = null;
            desktopCaptionHost.IsVisible = false;
            desktopCaptionHost.Child = null;
        }
        RefreshFileTray();
        foreach (var file in files.Where(d => d.IsPastedText))
            if (pasteInsertButtons.TryGetValue(file.Id, out var insert)) insert.IsVisible = CanInsertPastedText(file);
        foreach (Guid id in pendingCaptions.Keys.Where(id => files.All(d => d.Id != id)).ToArray())
            pendingCaptions.Remove(id);
        foreach (Guid id in fileThumbnails.Keys.Where(id => !hasFiles || files.All(d => d.Id != id)).ToArray())
        {
            AttachmentBitmap.ClearAndDispose(fileThumbnails[id]);
            fileThumbnails.Remove(id);
        }
        RefreshMobileAttachmentReview();
        string? progressText = null;
        if (attachmentProgress is { } progress)
        {
            string phase = progress.Phase == AttachmentPhase.Uploading ? "Uploading" : "Verifying";
            string position = transferCount > 1 ? $" {transferNumber} of {transferCount}" : "";
            string file = transferFileName is { } name ? $" · {name}" : "";
            progressText = $"{phase}{position}{file} · {AttachmentPresentation.Size(progress.CompletedBytes)} of {AttachmentPresentation.Size(progress.TotalBytes)}";
        }
        fileTransferStatus.IsVisible = draft is null && progressText is not null;
        fileTransferStatus.Text = fileTransferStatus.IsVisible ? progressText : "";
        fileTransferProgress.IsVisible = fileTransferStatus.IsVisible && attachmentProgress is { TotalBytes: > 0 };
        if (fileTransferProgress.IsVisible && attachmentProgress is { } transfer)
        {
            fileTransferProgress.Value = Math.Clamp(100d * transfer.CompletedBytes / transfer.TotalBytes, 0, 100);
            AutomationProperties.SetName(fileTransferProgress, $"{transfer.Phase} progress");
        }
        attachmentRemove.Content = progressText is not null && workspaceBusy ? "Cancel upload" : "Remove";
        attachmentRemove.IsEnabled = CanUseAttachmentsForDisplay || progressText is not null && workspaceBusy;
        attachmentRemove.IsVisible = draft is not null || progressText is not null && workspaceBusy;
        fileDraftNotice.Text = files.Count > 0 && current is { } chat && replies.ContainsKey(chat.Id)
            ? "Clear the reply to send these attachments." : "";
        fileDraftNotice.IsVisible = !string.IsNullOrEmpty(fileDraftNotice.Text);
        if (draft is null)
        {
            attachmentTitle.Text = attachmentStatus.Text = attachmentExcerpt.Text = "";
            attachmentReview.IsVisible = false;
            if (mediaLibraryLayer.IsVisible) UpdateMediaLibraryFooter();
            UpdateMobileReviewBusy();
            UpdateComposerSurface();
            if (uploadActive) attachmentBar.IsVisible = false;
            return;
        }
        bool changed = draft.IsTextDraft && (reviewedText is null || !string.Equals(reviewedText, MessageText.Normalize(composerBox.Text), StringComparison.Ordinal));
        attachmentTitle.Text = draft.IsTextDraft ? "Long message" : draft.Info.Name;
        attachmentExcerpt.IsVisible = draft.IsTextDraft && !changed;
        attachmentExcerpt.Text = attachmentExcerpt.IsVisible ? TextExcerpt(reviewedText!) : "";
        attachmentStatus.Text = progressText ?? (changed ? "Text changed · Review again"
            : draft.IsTextDraft ? $"Text file · {AttachmentPresentation.Size(draft.Info.Size)}"
            : AttachmentPresentation.Size(draft.Info.Size));
        attachmentReview.IsVisible = draft.Info.Kind == AttachmentKind.Voice && AccountAvailability.CanUseVoiceNotes ||
            draft.Info.Kind == AttachmentKind.Sticker && AccountAvailability.CanUseStickers;
        attachmentReview.Content = draft.Info.Kind == AttachmentKind.Sticker ? "Review sticker" : "Review recording";
        attachmentReview.IsEnabled = CanUseAttachmentsForDisplay;
        if (mediaLibraryLayer.IsVisible) UpdateMediaLibraryFooter();
        UpdateMobileReviewBusy();
        UpdateComposerSurface();
        if (uploadActive) attachmentBar.IsVisible = false;
    }

    private void UpdateComposerSurface()
    {
        composerFrame.IsVisible = voiceComposer.Child is null;
    }

    private void UpdateVoiceButtonVisibility()
    {
        voiceButton.IsVisible = CanShowAttachments && AccountAvailability.CanUseVoiceNotes &&
            current is { StagedFiles.Count: 0 } && string.IsNullOrWhiteSpace(composerBox.Text);
        voiceButton.IsEnabled = CanUseAttachmentsForDisplay;
        sendButton.IsVisible = !voiceButton.IsVisible;
    }

    private void UpdateComposerTextAttachments()
    {
        if (editingMessage is not null || current is { StagedFiles.Count: > 0 } || workspaceBusy ||
            mediaLibraryLayer.IsVisible || mobileAttachmentReview.IsVisible)
        {
            UpdateAttachmentBar();
            return;
        }
        UpdateVoiceButtonVisibility();
    }

    internal static string TextExcerpt(string text)
    {
        int end = Math.Min(text.Length, 120);
        if (end < text.Length && char.IsHighSurrogate(text[end - 1])) end--;
        ReadOnlySpan<char> excerpt = text.AsSpan(0, end);
        int lineEnd = excerpt.IndexOfAny('\r', '\n');
        if (lineEnd >= 0) end = lineEnd;
        return end < text.Length ? string.Concat(text.AsSpan(0, end), "…") : text;
    }

    internal void ShowAttachmentProgress(AttachmentProgress progress, string? file = null, int number = 0, int count = 0)
    {
        attachmentProgress = progress;
        transferFileName = file;
        transferNumber = number;
        transferCount = count;
        UpdateAttachmentBar();
    }

    private Control BuildPendingUploadCard()
    {
        pendingUploadCard.Background = OutgoingBrush;
        pendingUploadCard.BorderBrush = OutgoingBorder;
        pendingUploadCard.BorderThickness = new Thickness(1);
        pendingUploadCard.CornerRadius = new CornerRadius(14);
        pendingUploadCard.Padding = new Thickness(10);
        pendingUploadCard.HorizontalAlignment = HorizontalAlignment.Right;
        pendingUploadCard.VerticalAlignment = VerticalAlignment.Bottom;
        pendingUploadCard.Margin = new Thickness(12, 0, 12, 10);
        pendingUploadCard.IsHitTestVisible = true;
        pendingUploadThumb.Width = 54;
        pendingUploadThumb.Height = 54;
        pendingUploadThumb.CornerRadius = new CornerRadius(11);
        pendingUploadThumb.Background = InsetBrush;
        pendingUploadThumb.ClipToBounds = true;
        pendingUploadThumb.Child = Icons.Stroke(AttachmentPresentation.Icon(AttachmentKind.File), 23, SecondaryBrush);
        pendingUploadTitle.FontSize = 13.5;
        pendingUploadTitle.FontWeight = FontWeight.SemiBold;
        pendingUploadTitle.Foreground = PrimaryBrush;
        pendingUploadTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        pendingUploadTitle.MaxLines = 1;
        pendingUploadStatus.FontSize = 12;
        pendingUploadStatus.Foreground = SecondaryBrush;
        pendingUploadStatus.TextTrimming = TextTrimming.CharacterEllipsis;
        pendingUploadStatus.MaxLines = 1;
        pendingUploadProgress.Height = 3;
        pendingUploadProgress.Minimum = 0;
        pendingUploadProgress.Maximum = 100;
        pendingUploadProgress.Foreground = PrimaryBrush;
        pendingUploadProgress.Background = DividerBrush;
        pendingUploadProgress.IsVisible = false;
        var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { pendingUploadTitle, pendingUploadStatus, pendingUploadProgress } };
        var cancel = IconActionButton(Icons.Close, "Cancel upload", 17);
        cancel.Click += (_, _) => AttachmentTransferCancelRequested?.Invoke();
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10,
            Children = { pendingUploadThumb, text, cancel }
        };
        Grid.SetColumn(text, 1);
        Grid.SetColumn(cancel, 2);
        pendingUploadCard.Child = row;
        return pendingUploadCard;
    }

    private void UpdatePendingUploadCard(ConversationEntry? chat, bool active)
    {
        bool wasVisible = pendingUploadCard.IsVisible;
        if (!active || chat is null || chat.StagedFiles.Count == 0)
        {
            pendingUploadCard.IsVisible = false;
            pendingUploadThumb.Child = Icons.Stroke(AttachmentPresentation.Icon(AttachmentKind.File), 23, SecondaryBrush);
            return;
        }
        int index = Math.Clamp(Math.Max(0, transferNumber - 1), 0, chat.StagedFiles.Count - 1);
        var draft = chat.StagedFiles[index];
        string position = transferCount > 1 ? $" {transferNumber}/{transferCount}" : "";
        pendingUploadTitle.Text = draft.Info.Name;
        string status;
        if (attachmentProgress is { } progress)
        {
            string phase = progress.Phase == AttachmentPhase.Uploading ? "Uploading" : "Verifying";
            status = progress.TotalBytes > 0
                ? $"{phase}{position} · {AttachmentPresentation.Size(progress.CompletedBytes)} of {AttachmentPresentation.Size(progress.TotalBytes)}"
                : $"{phase}{position}";
            pendingUploadProgress.IsVisible = progress.TotalBytes > 0;
            pendingUploadProgress.Value = progress.TotalBytes > 0
                ? Math.Clamp(100d * progress.CompletedBytes / progress.TotalBytes, 0, 100) : 0;
        }
        else
        {
            status = "Preparing upload" + (transferCount > 1 ? $" {transferNumber}/{transferCount}" : "");
            pendingUploadProgress.IsVisible = false;
        }
        pendingUploadStatus.Text = status;
        pendingUploadCard.MaxWidth = Math.Max(220, maxBubbleWidth - 24);
        if (fileThumbnails.TryGetValue(draft.Id, out var bitmap))
        {
            pendingUploadThumb.Child = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
        }
        else
        {
            pendingUploadThumb.Child = Icons.Stroke(AttachmentPresentation.Icon(draft.Info.Kind), 23, SecondaryBrush);
        }
        pendingUploadCard.IsVisible = true;
        AutomationProperties.SetName(pendingUploadCard, $"{pendingUploadTitle.Text}, {status}");
        if (!wasVisible && !reducedMotion && pendingUploadCard.IsAttachedToVisualTree())
            _ = ViewMotion.EnterAsync(pendingUploadCard, MotionPrefs.Panel(false), y: 10, initialOpacity: 0.6);
    }

    private void RefreshFileTray(bool thumbnailChanged = false)
    {
        var chat = current;
        IReadOnlyList<AttachmentDraft> files = attachmentBar.IsVisible && SpecialAttachment is null && chat is not null
            ? chat.StagedFiles : [];
        if (OperatingSystem.IsAndroid()) return;
        desktopFileTiles.IsEnabled = CanUseAttachmentsForDisplay;
        if (chat?.Id != renderedTrayChat)
        {
            fileFocusAfterRemoval = null;
            selectedTrayFileId = null;
        }
        RestoreAttachmentFocus(files);
        if (files.Count == 0)
        {
            renderedFiles = files;
            renderedTrayChat = chat?.Id;
            desktopFileTiles.Children.Clear();
            pasteInsertButtons.Clear();
            desktopStageHost.IsVisible = false;
            desktopStageHost.Child = null;
            desktopCaptionHost.IsVisible = false;
            desktopCaptionHost.Child = null;
            desktopAudioPreviewButton = null;
            desktopAudioPreviewEvent = null;
            return;
        }
        if (selectedTrayFileId is null || files.All(d => d.Id != selectedTrayFileId))
            selectedTrayFileId = files[0].Id;

        if (!thumbnailChanged && chat?.Id == renderedTrayChat && files.SequenceEqual(renderedFiles)) return;

        var selected = files.First(d => d.Id == selectedTrayFileId);
        pasteInsertButtons.Clear();
        RefreshDesktopStage(chat!, files, selected);
        RefreshDesktopCaptionField(chat, files);

        double offset = fileTray.Offset.X;
        if (chat?.Id != renderedTrayChat) offset = 0;
        renderedFiles = files;
        renderedTrayChat = chat?.Id;
        desktopFileTiles.Children.Clear();
        foreach (var draft in files)
            desktopFileTiles.Children.Add(CreateDesktopFileTile(chat!, draft, selected.Id == draft.Id));
        if (CanAddFiles())
        {
            var addTile = new Button
            {
                Width = 52, Height = 52, Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Background = InsetBrush, BorderBrush = StrokeBrush, BorderThickness = new Thickness(1),
                Content = Icons.Stroke(Icons.Plus, 18, SecondaryBrush),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            addTile.Classes.Add("secondary");
            AutomationProperties.SetName(addTile, "Add more files");
            ToolTip.SetTip(addTile, "Add files");
            addTile.Click += async (_, _) => await PickAttachmentAsync();
            desktopFileTiles.Children.Add(addTile);
        }
        if (offset == 0) fileTray.Offset = default;
        else Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(renderedFiles, files)) fileTray.Offset = new Vector(offset, 0);
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void RestoreAttachmentFocus(IReadOnlyList<AttachmentDraft> files)
    {
        if (!CanUseAttachments() || fileFocusAfterRemoval is not { } focus || files.Any(row => row.Id == focus.Removed)) return;
        fileFocusAfterRemoval = null;
        string? targetChat = current?.Id;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (current?.Id != targetChat || !CanUseAttachments()) return;
            var button = desktopFileTiles.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => Equals(b.Tag, focus.Next));
            if (button is null || !button.Focus()) composerBox.Focus();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void WirePasteInsert(Button insert, ConversationEntry chat, AttachmentDraft draft)
    {
        pasteInsertButtons[draft.Id] = insert;
        insert.Click += (_, _) =>
        {
            if (CanUseAttachments() && current?.Id == chat.Id && CanInsertPastedText(draft))
                PastedTextInsertRequested?.Invoke(current, draft.Id);
        };
    }

    internal static bool CanCaption(AttachmentDraft draft) => draft.IsRegularFile && !draft.IsPastedText &&
        draft.Info.Kind is AttachmentKind.File or AttachmentKind.Image or AttachmentKind.Video or AttachmentKind.Audio;

    private static string? NormalizeCaption(string? text)
    {
        string? trimmed = text?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static int CaptionOverageBytes(string? caption)
    {
        string? normalized = NormalizeCaption(caption);
        return normalized is null ? 0 :
            Math.Max(0, Encoding.UTF8.GetByteCount(normalized) - AttachmentDraft.MaxCaptionBytes);
    }

    private static bool CaptionTooLong(string? caption) => CaptionOverageBytes(caption) > 0;

    private static string FormatCaptionOverage(int over) =>
        over == 1 ? "1 byte over limit" : $"{over:N0} bytes over limit";

    // Caption fields show the excess as soon as it passes the limit, the same
    // state the send-time recheck rejects. The typed text itself stays untouched.
    private static TextBlock CreateCaptionLimitNote() => new()
    {
        FontSize = 11.5,
        Foreground = ComposerLimitBrush,
        Margin = new Thickness(12, 0, 8, 4),
        IsVisible = false
    };

    private static void UpdateCaptionLimitNote(TextBlock note, string? text)
    {
        int over = CaptionOverageBytes(text);
        note.IsVisible = over > 0;
        note.Text = over > 0 ? FormatCaptionOverage(over) : "";
        AutomationProperties.SetName(note, over > 0 ? note.Text : null);
    }

    private IReadOnlyList<AttachmentDraft> WithPendingCaptions(IReadOnlyList<AttachmentDraft> files)
    {
        if (pendingCaptions.Count == 0) return files;
        var result = files.ToArray();
        for (int i = 0; i < result.Length; i++)
        {
            var draft = result[i];
            if (!CanCaption(draft) || !pendingCaptions.TryGetValue(draft.Id, out string? text)) continue;
            string? caption = NormalizeCaption(text);
            if (caption != draft.Info.Caption)
                result[i] = draft with { Info = draft.Info with { Caption = caption } };
        }
        return result;
    }

    private void RefreshDesktopStage(ConversationEntry chat, IReadOnlyList<AttachmentDraft> files, AttachmentDraft selected)
    {
        desktopAudioPreviewButton = null;
        desktopAudioPreviewEvent = null;
        if (!fileTray.IsVisible)
        {
            desktopStageHost.IsVisible = false;
            desktopStageHost.Child = null;
            return;
        }

        int index = 0;
        for (int i = 0; i < files.Count; i++)
            if (files[i].Id == selected.Id) { index = i; break; }

        double previewHeight = Bounds.Height > 0 ? Math.Clamp(Bounds.Height * 0.22, 92, 188) : 164;
        string displayName = selected.IsPastedText ? "Pasted text" : selected.Info.Name;
        string meta = files.Count > 1
            ? $"{index + 1} of {files.Count} · {displayName} · {AttachmentPresentation.Size(selected.Info.Size)}"
            : $"{displayName} · {AttachmentPresentation.Size(selected.Info.Size)}";

        var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        topRow.Children.Add(new TextBlock
        {
            Text = meta, FontSize = 12, Foreground = SecondaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        });
        var stageActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (selected.IsPastedText)
        {
            var insert = new Button
            {
                Content = "Show in text field", FontSize = 12, Padding = new Thickness(6, 2),
                MinHeight = 26, IsVisible = CanInsertPastedText(selected)
            };
            insert.Classes.Add("link");
            WirePasteInsert(insert, chat, selected);
            stageActions.Children.Add(insert);
        }
        bool image = AccountAvailability.CanPreviewImages && AttachmentPresentation.IsPreviewableImage(selected.Info);
        bool audio = selected.Info.Kind == AttachmentKind.Audio;
        if (image || selected.Info.Kind == AttachmentKind.Text && !selected.IsPastedText)
        {
            var previewBtn = new Button { Content = image ? "Open full view" : "Preview text", FontSize = 11.5, Padding = new Thickness(10, 4), MinHeight = 44 };
            previewBtn.Classes.Add("secondary");
            previewBtn.Click += (_, _) =>
            {
                if (!CanUseAttachments() || current?.Id != chat.Id || !current.StagedFiles.Contains(selected)) return;
                if (image) MediaDraftReviewRequested?.Invoke(current, selected);
                else TextDraftPreviewRequested?.Invoke(current, selected);
            };
            stageActions.Children.Add(previewBtn);
        }
        if (audio)
        {
            var previewAudio = new Button
            {
                Content = "Preview audio", FontSize = 11.5, Padding = new Thickness(10, 4), MinHeight = 26
            };
            previewAudio.Classes.Add("secondary");
            AutomationProperties.SetName(previewAudio, "Preview audio");
            previewAudio.Click += (_, _) =>
            {
                if (CanUseAttachments() && current?.Id == chat.Id && current.StagedFiles.Contains(selected))
                    MediaDraftReviewRequested?.Invoke(current, selected);
            };
            desktopAudioPreviewButton = previewAudio;
            desktopAudioPreviewEvent = DraftAudioEventId(selected.Id);
            stageActions.Children.Add(previewAudio);
        }
        Grid.SetColumn(stageActions, 1);
        topRow.Children.Add(stageActions);

        Control artwork;
        if (fileThumbnails.TryGetValue(selected.Id, out var thumbnail))
        {
            artwork = new Image
            {
                Source = thumbnail,
                Stretch = Stretch.Uniform,
                MaxHeight = previewHeight,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        else if (audio)
        {
            artwork = Icons.Stroke(Icons.Music, 42, SecondaryBrush, 1.8);
        }
        else
        {
            artwork = new StackPanel
            {
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    Icons.Stroke(AttachmentPresentation.Icon(selected.Info.Kind), 34, SecondaryBrush),
                    new TextBlock
                    {
                        Text = displayName, FontSize = 13.5, FontWeight = FontWeight.Medium, Foreground = PrimaryBrush,
                        HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 360
                    },
                    new TextBlock
                    {
                        Text = AttachmentPresentation.Size(selected.Info.Size), FontSize = 12, Foreground = SecondaryBrush,
                        HorizontalAlignment = HorizontalAlignment.Center
                    }
                }
            };
        }

        bool hasThumb = fileThumbnails.ContainsKey(selected.Id);
        var previewFrame = new Border
        {
            Background = hasThumb ? Brushes.Transparent : Palette.DeepSurface,
            BorderBrush = hasThumb ? Brushes.Transparent : DividerBrush,
            BorderThickness = new Thickness(hasThumb ? 0 : 1),
            CornerRadius = new CornerRadius(10),
            MaxHeight = previewHeight,
            Height = hasThumb ? double.NaN : previewHeight,
            MinWidth = hasThumb ? 0 : 280,
            MaxWidth = 520,
            HorizontalAlignment = HorizontalAlignment.Center,
            ClipToBounds = true,
            Padding = hasThumb ? new Thickness(0) : new Thickness(16),
            Child = artwork
        };
        if (audio && !hasThumb)
        {
            previewFrame.Width = previewHeight;
            previewFrame.Height = previewHeight;
            previewFrame.MinWidth = previewHeight;
            previewFrame.MaxWidth = previewHeight;
        }

        var stagePanel = new StackPanel
        {
            Spacing = 8,
            MaxWidth = 520,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        stagePanel.Children.Add(previewFrame);
        stagePanel.Children.Add(topRow);
        if (AttachmentPresentation.MetadataNote(selected.Info, cleanMediaMetadata) is { } metadataNote)
            stagePanel.Children.Add(new TextBlock
            {
                Text = metadataNote, FontSize = 11.5, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap
            });
        desktopStageHost.Child = stagePanel;
        desktopStageHost.IsVisible = true;
        UpdateMobileReviewAudioState(audioPlaybackEventId, audioPlaybackPosition, audioPlaybackDuration, audioPlaybackPlaying);
    }

    private void RefreshDesktopCaptionField(ConversationEntry? chat, IReadOnlyList<AttachmentDraft> files)
    {
        if (!fileTray.IsVisible || chat is null || selectedTrayFileId is not { } selectedId ||
            files.FirstOrDefault(d => d.Id == selectedId && CanCaption(d)) is not { } selected)
        {
            desktopCaptionHost.IsVisible = false;
            desktopCaptionHost.Child = null;
            return;
        }
        // Rebuilding the caption field on a tray refresh would drop the caret mid-edit.
        // Keep the same editor for the same draft; its text follows pendingCaptions.
        if (desktopCaptionHost.Child is { } existing
            && existing.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is { } currentBox
            && currentBox.Tag is Func<bool> currentCommit
            && string.Equals(AutomationProperties.GetName(currentBox), $"Caption for {selected.Info.Name}", StringComparison.Ordinal))
        {
            _ = currentCommit;
            desktopCaptionHost.IsVisible = true;
            return;
        }
        desktopCaptionHost.Child = CreateCaptionBox(chat, selected, placeholder: "Add a caption");
        desktopCaptionHost.IsVisible = true;
    }

    private Control CreateCaptionBox(ConversationEntry chat, AttachmentDraft draft, bool touch = false, string? placeholder = null)
    {
        string initial = pendingCaptions.TryGetValue(draft.Id, out string? pending) ? pending : draft.Info.Caption ?? "";
        var box = new TextBox
        {
            Text = initial,
            PlaceholderText = placeholder ?? "Add a caption",
            FontSize = MessageFontSize,
            LineHeight = touch ? 22 : 21,
            MinHeight = touch ? 48 : 36,
            Padding = touch ? new Thickness(10, 8) : new Thickness(10, 6),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            IsEnabled = CanUseAttachmentsForDisplay
        };
        box.Classes.Add("obsidian-inner");
        AutomationProperties.SetName(box, $"Caption for {draft.Info.Name}");
        var limitNote = CreateCaptionLimitNote();
        UpdateCaptionLimitNote(limitNote, initial);
        var clear = IconActionButton(Icons.Close, "Clear caption", 13);
        clear.Width = clear.Height = 28;
        clear.MinWidth = clear.MinHeight = 28;
        clear.IsVisible = !string.IsNullOrEmpty(initial);
        clear.Click += (_, _) =>
        {
            box.Text = "";
            pendingCaptions[draft.Id] = "";
            AttachmentCaptionRequested?.Invoke(chat, draft, null);
        };
        bool committed = false;
        box.TextChanged += (_, _) =>
        {
            committed = false;
            pendingCaptions[draft.Id] = box.Text ?? "";
            clear.IsVisible = !string.IsNullOrEmpty(box.Text);
            UpdateCaptionLimitNote(limitNote, box.Text);
        };
        box.GotFocus += (_, _) => focusedCaptionBox = box;
        bool Commit()
        {
            if (committed) return true;
            string? caption = NormalizeCaption(box.Text);
            if (CaptionTooLong(caption))
            {
                AttachmentError?.Invoke("That caption is too long.");
                return false;
            }
            committed = true;
            if (caption != draft.Info.Caption)
                AttachmentCaptionRequested?.Invoke(chat, draft, caption);
            return true;
        }
        Flyout? captionEmojiFlyout = null;
        (int Start, int End)? captionEmojiSelection = null;
        Func<bool> commit = Commit;
        box.Tag = commit;
        box.LostFocus += (_, _) =>
        {
            if (ReferenceEquals(focusedCaptionBox, box)) focusedCaptionBox = null;
            if (captionEmojiFlyout?.IsOpen != true) commit();
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && captionEmojiFlyout is { IsOpen: true })
            {
                captionEmojiFlyout.Hide();
                e.Handled = true;
                return;
            }
            if (e.Key != Key.Enter) return;
            captionEmojiFlyout?.Hide();
            e.Handled = true;
            if (commit() && !OperatingSystem.IsAndroid()) composerBox.Focus();
        };
        var captionActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        captionActions.Children.Add(clear);
        if (!touch)
        {
            box.ClearSelectionOnLostFocus = false;
            var emoji = IconActionButton(Icons.Smile, "Add emoji to caption", 15);
            emoji.Width = emoji.Height = 28;
            emoji.MinWidth = emoji.MinHeight = 28;
            emoji.IsEnabled = CanUseAttachmentsForDisplay;
            captionEmojiFlyout = new Flyout
            {
                Placement = PlacementMode.TopEdgeAlignedRight,
                ShowMode = FlyoutShowMode.Transient,
                OverlayDismissEventPassThrough = true,
                OverlayInputPassThroughElement = box
            };
            captionEmojiFlyout.Opening += (_, _) =>
            {
                captionEmojiSelection = CaptureTextSelection(box);
                captionEmojiFlyout.Content = new MediaPicker(glyph =>
                {
                    string text = box.Text ?? "";
                    var (first, last) = box.IsFocused
                        ? CaptureTextSelection(box)
                        : captionEmojiSelection ?? CaptureTextSelection(box);
                    first = Math.Clamp(first, 0, text.Length);
                    last = Math.Clamp(last, first, text.Length);
                    if (!box.IsFocused)
                    {
                        box.SelectionStart = first;
                        box.SelectionEnd = last;
                    }
                    box.SelectedText = glyph;
                    box.CaretIndex = first + glyph.Length;
                    box.SelectionStart = box.SelectionEnd = box.CaretIndex;
                    captionEmojiSelection = (box.CaretIndex, box.CaretIndex);
                    FocusEmojiInput(box);
                }, 352);
            };
            captionEmojiFlyout.Opened += (_, _) => FocusEmojiInput(box, captionEmojiSelection);
            captionEmojiFlyout.Closed += (_, _) =>
            {
                captionEmojiFlyout.Content = null;
                captionEmojiSelection = null;
                if (!box.IsFocused && box.IsAttachedToVisualTree()) commit();
            };
            emoji.Flyout = captionEmojiFlyout;
            captionActions.Children.Add(emoji);
        }

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 4,
            Margin = new Thickness(6, 0, 4, 0),
            Children = { box, captionActions }
        };
        Grid.SetColumn(captionActions, 1);
        var column = new StackPanel { Children = { row, limitNote } };
        return new Border
        {
            Background = InsetBrush,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(touch ? 10 : 18),
            MaxWidth = touch ? double.PositiveInfinity : 520,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 2, 0, 2),
            Child = column
        };
    }

    internal bool CommitFocusedCaption()
    {
        if (focusedCaptionBox?.Tag is Func<bool> commit) return commit();
        return true;
    }

    private Control CreateDesktopFileTile(ConversationEntry chat, AttachmentDraft draft, bool selected)
    {
        Control artwork = fileThumbnails.TryGetValue(draft.Id, out var thumbnail)
            ? new Image { Source = thumbnail, Stretch = Stretch.UniformToFill }
            : Icons.Stroke(AttachmentPresentation.Icon(draft.Info.Kind), 20, SecondaryBrush);
        if (artwork is not Image)
        {
            artwork.HorizontalAlignment = HorizontalAlignment.Center;
            artwork.VerticalAlignment = VerticalAlignment.Center;
        }

        var tileBtn = new Button
        {
            Width = 52, Height = 52, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            Background = Palette.DarkSurface,
            BorderBrush = selected ? PrimaryBrush : StrokeBrush,
            BorderThickness = new Thickness(2),
            ClipToBounds = true,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Content = artwork
        };
        tileBtn.Classes.Add("link");
        AutomationProperties.SetName(tileBtn, draft.IsPastedText ? "Pasted text" : draft.Info.Name);
        ToolTip.SetTip(tileBtn, $"{(draft.IsPastedText ? "Pasted text" : draft.Info.Name)} · {AttachmentPresentation.Size(draft.Info.Size)}");
        tileBtn.Click += (_, _) => SelectDesktopTrayFile(chat, draft);

        var remove = IconActionButton(Icons.Close, $"Remove {draft.Info.Name}", 10);
        remove.Tag = draft.Id;
        remove.Width = remove.Height = 18;
        remove.MinWidth = remove.MinHeight = 18;
        remove.CornerRadius = new CornerRadius(9);
        remove.Background = Brush.Parse("#D8141414");
        remove.BorderBrush = StrokeBrush;
        remove.BorderThickness = new Thickness(1);
        remove.HorizontalAlignment = HorizontalAlignment.Right;
        remove.VerticalAlignment = VerticalAlignment.Top;
        remove.Margin = new Thickness(0, 3, 3, 0);
        // Keep the remove button in the tab order even while it is hidden.
        remove.Opacity = selected ? 1 : 0;
        remove.IsHitTestVisible = selected;
        remove.Click += (_, _) => RemoveFileTile(chat, draft, remove);

        var tileHost = new Grid
        {
            Width = 52, Height = 52,
            Children = { tileBtn, remove }
        };
        if (!selected)
        {
            void UpdateRemove(bool show)
            {
                remove.Opacity = show ? 1 : 0;
                remove.IsHitTestVisible = show;
            }
            tileHost.PointerEntered += (_, _) => UpdateRemove(true);
            tileHost.PointerExited += (_, _) => UpdateRemove(remove.IsFocused || remove.IsPointerOver);
            remove.GotFocus += (_, _) => UpdateRemove(true);
            remove.LostFocus += (_, _) => UpdateRemove(tileHost.IsPointerOver);
        }
        return tileHost;
    }

    private void SelectDesktopTrayFile(ConversationEntry chat, AttachmentDraft draft)
    {
        if (selectedTrayFileId == draft.Id) return;
        CommitFocusedCaption();
        selectedTrayFileId = draft.Id;
        RefreshFileTray(thumbnailChanged: true);
    }

    private void RemoveFileTile(ConversationEntry chat, AttachmentDraft draft, Button remove)
    {
        if (!CanUseAttachments() || current?.Id != chat.Id || !current.StagedFiles.Contains(draft)) return;
        RemoveMediaLibraryItemForDraft(draft.Id);
        if (!OperatingSystem.IsAndroid() && remove.IsFocused)
        {
            var order = current.StagedFiles.Select(item => item.Id).ToArray();
            int index = Array.IndexOf(order, draft.Id);
            Guid? next = order.Length <= 1 ? null : order[index < order.Length - 1 ? index + 1 : index - 1];
            fileFocusAfterRemoval = (draft.Id, next);
        }
        AttachmentRemoveRequested?.Invoke(current, draft);
    }

    private bool CanInsertPastedText(AttachmentDraft draft) => draft.IsPastedText &&
        (long)System.Text.Encoding.UTF8.GetByteCount(composerBox.Text ?? "") + draft.Info.Size <= MaxUtf8Bytes;

    internal bool InsertPastedText(string chatId, Guid id, string text)
    {
        if (current?.Id != chatId || current.StagedFiles.SingleOrDefault(d => d.Id == id) is not { IsPastedText: true } draft ||
            System.Text.Encoding.UTF8.GetByteCount(text) != draft.Info.Size) return false;
        string original = composerBox.Text ?? "";
        int first = Math.Clamp(Math.Min(composerBox.SelectionStart, composerBox.SelectionEnd), 0, original.Length);
        int last = Math.Clamp(Math.Max(composerBox.SelectionStart, composerBox.SelectionEnd), first, original.Length);
        string next = original[..first] + text + original[last..];
        if (System.Text.Encoding.UTF8.GetByteCount(next) > MaxUtf8Bytes) return false;
        CloseMobileAttachmentReview();
        composerBox.Text = next;
        composerBox.CaretIndex = first + text.Length;
        composerBox.SelectionStart = composerBox.SelectionEnd = composerBox.CaretIndex;
        return true;
    }

    internal bool SetFileThumbnail(string chatId, Guid id, WriteableBitmap bitmap)
    {
        if (!CanShowAttachments || current?.Id != chatId || current.StagedFiles.All(d => d.Id != id)) return false;
        fileThumbnails.Remove(id, out var previous);
        fileThumbnails.Add(id, bitmap);
        RefreshFileTray(thumbnailChanged: true);
        if (mobileAttachmentReview.IsVisible && IsMobileReviewInteracting())
        {
            // Keep the active pager and its bitmap alive until the finger settles.
            mobileReviewRefreshPending = true;
            if (previous is not null) deferredThumbnailDisposals.Add(previous);
        }
        else
        {
            RefreshMobileAttachmentReview(force: true);
            if (previous is not null) AttachmentBitmap.ClearAndDispose(previous);
        }
        if (mediaLibraryLayer.IsVisible) UpdateMediaLibraryFooter();
        return true;
    }

    internal void ClearFileThumbnails()
    {
        CloseMobileAttachmentReview();
        DisposeDeferredThumbnails();
        if (fileThumbnails.Count == 0) return;
        var previous = fileThumbnails.Values.ToArray();
        fileThumbnails.Clear();
        RefreshFileTray(thumbnailChanged: true);
        if (mediaLibraryLayer.IsVisible) UpdateMediaLibraryFooter();
        foreach (var bitmap in previous) AttachmentBitmap.ClearAndDispose(bitmap);
    }

    private async Task PickAttachmentAsync()
    {
        if (!CanAddFiles()) return;
        var chat = current!;
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null || !storage.CanOpen) return;
        if (OperatingSystem.IsAndroid())
        {
            ShowAttachmentSources();
            return;
        }
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Attach files", AllowMultiple = true
            });
            AcceptSelectedFiles(chat, files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            AttachmentError?.Invoke("Couldn't open the file picker.");
        }
    }

    private void AcceptSelectedFiles(ConversationEntry chat, IReadOnlyList<IStorageFile> files, IDisposable? clipboardData = null)
    {
        if (files.Count > 0 && current?.Id == chat.Id && CanAddFiles(files.Count) && FilesSelected is { } selected)
        {
            selected(chat, files, clipboardData);
            return;
        }
        foreach (var file in files) file.Dispose();
        clipboardData?.Dispose();
        if (files.Count > 0 && current?.Id == chat.Id && CanUseAttachments())
            AttachmentError?.Invoke($"You can review up to {AttachmentDraft.MaxFiles} files at a time.");
    }

    private void InitializeAttachmentDrop(Grid root)
    {
        if (OperatingSystem.IsAndroid()) return;
        dropOverlay = new Border
        {
            IsVisible = false, IsHitTestVisible = false, Background = Palette.Overlay,
            BorderBrush = PrimaryBrush, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(12),
            Margin = new Thickness(12),
            Child = new TextBlock
            {
                Text = "Drop files to review them", Foreground = PrimaryBrush, FontSize = 20,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetRowSpan(dropOverlay, 5);
        root.Children.Add(dropOverlay);
        DragDrop.SetAllowDrop(root, true);
        void Over(object? _, DragEventArgs e)
        {
            bool allowed = CanAddFiles() && e.DataTransfer.Formats.Contains(DataFormat.File);
            e.DragEffects = allowed ? DragDropEffects.Copy : DragDropEffects.None;
            dropOverlay.IsVisible = allowed;
        }
        DragDrop.AddDragEnterHandler(root, Over);
        DragDrop.AddDragOverHandler(root, Over);
        DragDrop.AddDragLeaveHandler(root, (_, e) =>
        {
            var p = e.GetPosition(root);
            if (p.X < 0 || p.Y < 0 || p.X >= root.Bounds.Width || p.Y >= root.Bounds.Height)
                dropOverlay.IsVisible = false;
        });
        DragDrop.AddDropHandler(root, (_, e) =>
        {
            dropOverlay.IsVisible = false;
            if (!CanAddFiles()) return;
            var files = e.DataTransfer.TryGetFiles()?.ToArray();
            if (files is null) return;
            if (files.Any(item => item is not IStorageFile))
            {
                foreach (var item in files) item.Dispose();
                AttachmentError?.Invoke("Drop files to attach them. Folders can't be attached.");
                return;
            }
            e.Handled = true;
            AcceptSelectedFiles(current!, files.Cast<IStorageFile>().ToArray());
        });
    }
}
