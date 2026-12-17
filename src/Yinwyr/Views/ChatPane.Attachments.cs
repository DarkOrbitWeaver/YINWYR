using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal sealed partial class ChatPane
{
    private readonly Border attachmentBar;
    private readonly Button voiceButton;
    private readonly TextBlock attachmentTitle = new();
    private readonly TextBlock attachmentStatus = new();
    private readonly TextBlock attachmentExcerpt = new();
    private readonly ContentControl attachmentIcon = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button attachmentSend = new();
    private readonly Button attachmentRemove = new();
    private readonly Button attachmentReview = new();
    private readonly Button attachmentEditor = new() { Content = "Show in text field" };
    private readonly Grid specialAttachmentTile = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
    private readonly StackPanel fileTileGroups = new() { Orientation = Orientation.Horizontal, Spacing = 10 };
    private readonly ScrollViewer fileTray = new()
    {
        IsVisible = false, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
    };
    private readonly TextBlock fileTransferStatus = new() { Foreground = SecondaryBrush, FontSize = 12 };
    private IReadOnlyList<AttachmentDraft> renderedFiles = [];
    private readonly Dictionary<Guid, WriteableBitmap> fileThumbnails = [];
    private bool renderedTrayWide;
    private bool renderedTrayEnabled;
    private Border? dropOverlay;
    private bool attachmentAccess;
    private Guid? reviewedId;
    private Guid? expandedTextDraftId;
    private string? reviewedText;
    private (string ChatId, string Text)? pendingTextReview;
    private AttachmentProgress? attachmentProgress;

    internal event Action<ConversationEntry, IReadOnlyList<IStorageFile>, IDisposable?>? FilesSelected;
    internal event Action<ConversationEntry, Bitmap>? ClipboardImageSelected;
    internal event Action<ConversationEntry>? FilePickerRequested;
    internal event Action<ConversationEntry, VoiceRecordingGesture?>? VoiceNoteRequested;
    internal event Action<ConversationEntry, string>? TextAttachmentReviewRequested;
    internal event Action<ConversationEntry, IReadOnlyList<AttachmentDraft>, string?>? AttachmentSendRequested;
    internal event Action<ConversationEntry, AttachmentDraft>? AttachmentRemoveRequested;
    internal event Action<ConversationEntry, AttachmentDraft>? VoiceDraftReviewRequested;
    internal event Action<ConversationEntry>? StickerLibraryRequested;
    internal event Action<ConversationEntry, AttachmentDraft>? StickerDraftReviewRequested;
    internal event Action<ConversationEntry, AttachmentDraft>? ImageDraftReviewRequested;
    internal event Action? AttachmentTransferCancelRequested;
    internal event Action<string, MessageEntry>? AttachmentOpenRequested;
    internal event Action<string>? AttachmentError;

    private bool CanUseAttachments() => attachmentAccess && messagingAccess && !workspaceBusy &&
        current is { Trust: FriendTrustState.Verified, PeerAccountId: not null };

    private bool CanAddFiles(int count = 1) => CanUseAttachments() && current is { } chat && count > 0 &&
        count <= AttachmentDraft.MaxFiles - chat.StagedFiles.Count && chat.StagedFiles.All(d => d.IsRegularFile);

    private AttachmentDraft? SpecialAttachment =>
        current?.StagedFiles is [var draft] && !draft.IsRegularFile ? draft : null;

    private Control AttachmentMessageBody(MessageEntry message, AttachmentInfo info)
    {
        var button = new Button
        {
            Content = AttachmentPresentation.Row(info, PrimaryBrush, SecondaryBrush,
                message.Album is { } album ? $"Album · {album.Index + 1} of {album.Count}" : null),
            HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8),
            MinWidth = 130
        };
        button.Click += (_, _) =>
        {
            if (attachmentAccess && !workspaceBusy && current is not null && IsCurrentMessage(message))
                AttachmentOpenRequested?.Invoke(current.Id, message);
        };
        AutomationProperties.SetName(button, $"Open {info.Name}");
        return button;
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
        attachmentSend.Content = "Send file";
        attachmentSend.Classes.Add("primary");
        attachmentSend.Click += (_, _) =>
        {
            if (!CanUseAttachments() || current is not { StagedFiles.Count: > 0 } chat) return;
            var draft = SpecialAttachment;
            string text = composerBox.Text ?? "";
            if (draft?.IsTextDraft == true && !string.Equals(reviewedText, text, StringComparison.Ordinal))
            {
                RequestTextReview(chat, text);
                return;
            }
            AttachmentSendRequested?.Invoke(chat, chat.StagedFiles, draft?.IsTextDraft == true ? text : null);
        };
        attachmentRemove.Content = "Remove";
        attachmentReview.Content = "Review recording";
        attachmentEditor.Classes.Add("link");
        attachmentEditor.Click += (_, _) =>
        {
            if (SpecialAttachment is not { IsTextDraft: true } draft) return;
            expandedTextDraftId = expandedTextDraftId == draft.Id ? null : draft.Id;
            UpdateAttachmentBar();
            UpdateSendButtonState();
            if (expandedTextDraftId is not null) composerBox.Focus();
        };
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
        fileTray.Content = fileTileGroups;
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(attachmentEditor);
        actions.Children.Add(attachmentReview);
        actions.Children.Add(attachmentRemove);
        actions.Children.Add(attachmentSend);
        var grid = new StackPanel { Spacing = 3 };
        grid.Children.Add(specialAttachmentTile);
        grid.Children.Add(fileTray);
        grid.Children.Add(fileTransferStatus);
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
        attachButton.IsVisible = attachmentAccess && messagingAccess && current is not null;
        attachButton.IsEnabled = CanAddFiles();
        var draft = SpecialAttachment;
        var files = current?.StagedFiles ?? [];
        voiceButton.IsVisible = attachmentAccess && messagingAccess && AccountAvailability.CanUseVoiceNotes &&
            current is not null && files.Count == 0 && string.IsNullOrWhiteSpace(composerBox.Text);
        voiceButton.IsEnabled = CanUseAttachments();
        sendButton.IsVisible = !voiceButton.IsVisible;
        if (draft?.Id != reviewedId)
        {
            expandedTextDraftId = null;
            reviewedId = draft?.Id;
            // A restored draft may have changed since it was staged. Require a new review
            // unless this view just requested the exact text for this conversation.
            reviewedText = draft?.IsTextDraft == true && pendingTextReview?.ChatId == current?.Id
                ? pendingTextReview?.Text : null;
            attachmentIcon.Content = draft is null ? null : Icons.Stroke(AttachmentPresentation.Icon(draft.Info.Kind), 23, SecondaryBrush);
            if (draft is not null && pendingTextReview?.ChatId == current?.Id) pendingTextReview = null;
        }
        attachmentBar.IsVisible = attachmentAccess && messagingAccess && files.Count > 0;
        if (dropOverlay is not null && !CanAddFiles()) dropOverlay.IsVisible = false;
        specialAttachmentTile.IsVisible = draft is not null;
        fileTray.IsVisible = draft is null && attachmentBar.IsVisible;
        RefreshFileTray();
        foreach (Guid id in fileThumbnails.Keys.Where(id => !fileTray.IsVisible || files.All(d => d.Id != id)).ToArray())
        {
            AttachmentBitmap.ClearAndDispose(fileThumbnails[id]);
            fileThumbnails.Remove(id);
        }
        string? progressText = attachmentProgress is { } progress
            ? $"{(progress.Phase == AttachmentPhase.Uploading ? "Uploading" : "Verifying")} · {progress.CompletedBytes:N0} / {progress.TotalBytes:N0} bytes"
            : null;
        fileTransferStatus.IsVisible = draft is null && progressText is not null;
        fileTransferStatus.Text = fileTransferStatus.IsVisible ? progressText : "";
        attachmentRemove.Content = progressText is not null && workspaceBusy ? "Cancel upload" : "Remove";
        attachmentRemove.IsEnabled = CanUseAttachments() || progressText is not null && workspaceBusy;
        attachmentRemove.IsVisible = draft is not null || progressText is not null && workspaceBusy;
        attachmentSend.IsEnabled = CanUseAttachments() && files.Count > 0;
        if (draft is null)
        {
            attachmentTitle.Text = attachmentStatus.Text = attachmentExcerpt.Text = "";
            attachmentEditor.IsVisible = attachmentReview.IsVisible = false;
            attachmentSend.Content = files.Count > 1 ? $"Send {files.Count} files" : "Send file";
            UpdateComposerSurface();
            return;
        }
        bool changed = draft.IsTextDraft && !string.Equals(reviewedText, composerBox.Text ?? "", StringComparison.Ordinal);
        attachmentTitle.Text = draft.IsTextDraft ? "Long message" : draft.Info.Name;
        attachmentExcerpt.IsVisible = draft.IsTextDraft && !changed;
        attachmentExcerpt.Text = attachmentExcerpt.IsVisible ? TextExcerpt(reviewedText!) : "";
        attachmentStatus.Text = progressText ?? (changed ? "Text changed · Review again"
            : draft.IsTextDraft ? $"Text file · {AttachmentPresentation.Size(draft.Info.Size)}"
            : AttachmentPresentation.Size(draft.Info.Size));
        attachmentEditor.IsVisible = draft.IsTextDraft && !changed;
        attachmentEditor.IsEnabled = !workspaceBusy;
        attachmentEditor.Content = expandedTextDraftId == draft.Id ? "Hide text field" : "Show in text field";
        attachmentSend.Content = changed ? "Review again" : draft.IsTextDraft ? "Send as file" : "Send file";
        attachmentReview.IsVisible = draft.Info.Kind == AttachmentKind.Voice && AccountAvailability.CanUseVoiceNotes ||
            draft.Info.Kind == AttachmentKind.Sticker && AccountAvailability.CanUseStickers;
        attachmentReview.Content = draft.Info.Kind == AttachmentKind.Sticker ? "Review sticker" : "Review recording";
        attachmentReview.IsEnabled = CanUseAttachments();
        if (attachmentReview.IsVisible) attachmentSend.Content = draft.Info.Kind == AttachmentKind.Sticker ? "Send sticker" : "Send voice note";
        UpdateComposerSurface();
    }

    private void UpdateComposerSurface()
    {
        bool showLongDraftCard = attachmentBar.IsVisible && SpecialAttachment is { IsTextDraft: true } draft &&
            draft.Id != expandedTextDraftId && string.Equals(reviewedText, composerBox.Text, StringComparison.Ordinal);
        composerFrame.IsVisible = voiceComposer.Child is null && !showLongDraftCard;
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

    internal void ShowAttachmentProgress(AttachmentProgress progress)
    {
        attachmentProgress = progress;
        UpdateAttachmentBar();
    }

    private void RefreshFileTray(bool thumbnailChanged = false)
    {
        var chat = current;
        IReadOnlyList<AttachmentDraft> files = fileTray.IsVisible && chat is not null ? chat.StagedFiles : [];
        bool wide = !OperatingSystem.IsAndroid() && Bounds.Width >= 620 && Bounds.Height >= 560;
        bool enabled = CanUseAttachments();
        if (!thumbnailChanged && wide == renderedTrayWide && enabled == renderedTrayEnabled && files.SequenceEqual(renderedFiles)) return;
        if (!files.SequenceEqual(renderedFiles)) fileTray.Offset = default;
        renderedFiles = files;
        renderedTrayWide = wide;
        renderedTrayEnabled = enabled;
        fileTileGroups.Children.Clear();
        var groups = files.GroupBy(d => d.Info.Kind switch
        {
            AttachmentKind.Image or AttachmentKind.Video => "Media",
            AttachmentKind.Audio => "Audio",
            _ => "Files"
        }).OrderBy(g => g.Key switch { "Media" => 0, "Audio" => 1, _ => 2 }).ToArray();
        foreach (var group in groups)
        {
            var tiles = new UniformGrid { Rows = wide && group.Count() >= 3 ? 2 : 1 };
            foreach (var draft in group) tiles.Children.Add(CreateFileTile(chat!, draft, enabled));
            var column = new StackPanel { Spacing = 3 };
            if (groups.Length > 1)
                column.Children.Add(new TextBlock { Text = group.Key, FontSize = 11, Foreground = SecondaryBrush });
            column.Children.Add(tiles);
            fileTileGroups.Children.Add(column);
        }
    }

    private Control CreateFileTile(ConversationEntry chat, AttachmentDraft draft, bool enabled)
    {
        var icon = Icons.Stroke(AttachmentPresentation.Icon(draft.Info.Kind), 20, PrimaryBrush);
        Control preview = fileThumbnails.TryGetValue(draft.Id, out var thumbnail) ? new Image
        {
            Source = thumbnail, MaxWidth = 84, Height = 44, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left
        } : icon;
        if (AccountAvailability.CanPreviewImages && AttachmentPresentation.IsPreviewableImage(draft.Info))
        {
            var open = IconActionButton(Icons.Image, $"Preview {draft.Info.Name}", 20);
            open.Content = preview;
            if (thumbnail is not null)
            {
                open.Width = 86;
                open.Height = 46;
            }
            open.IsEnabled = enabled;
            open.Click += (_, _) =>
            {
                if (CanUseAttachments() && current?.Id == chat.Id && current.StagedFiles.Contains(draft))
                    ImageDraftReviewRequested?.Invoke(current, draft);
            };
            preview = open;
        }
        var remove = IconActionButton(Icons.Close, $"Remove {draft.Info.Name}", 14);
        remove.MinHeight = remove.MinWidth = OperatingSystem.IsAndroid() ? 44 : 28;
        remove.VerticalAlignment = VerticalAlignment.Top;
        remove.IsEnabled = enabled;
        remove.Click += (_, _) =>
        {
            if (CanUseAttachments() && current?.Id == chat.Id && current.StagedFiles.Contains(draft))
                AttachmentRemoveRequested?.Invoke(current, draft);
        };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { preview, remove } };
        preview.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(remove, 1);
        var name = new TextBlock { Text = draft.Info.Name, FontSize = 12, Foreground = PrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(name, draft.Info.Name);
        var size = new TextBlock { Text = AttachmentPresentation.Size(draft.Info.Size), FontSize = 11, Foreground = SecondaryBrush };
        return new Border
        {
            Width = 132, Margin = new Thickness(0, 0, 5, 5), Padding = new Thickness(8, 2, 5, 5),
            CornerRadius = new CornerRadius(8), Background = OutgoingBrush,
            Child = new StackPanel { Children = { header, name, size } }
        };
    }

    internal bool SetFileThumbnail(string chatId, Guid id, WriteableBitmap bitmap)
    {
        if (!fileTray.IsVisible || current?.Id != chatId || current.StagedFiles.All(d => d.Id != id)) return false;
        fileThumbnails.Remove(id, out var previous);
        fileThumbnails.Add(id, bitmap);
        RefreshFileTray(thumbnailChanged: true);
        if (previous is not null) AttachmentBitmap.ClearAndDispose(previous);
        return true;
    }

    internal void ClearFileThumbnails()
    {
        if (fileThumbnails.Count == 0) return;
        var previous = fileThumbnails.Values.ToArray();
        fileThumbnails.Clear();
        RefreshFileTray(thumbnailChanged: true);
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
            FilePickerRequested?.Invoke(chat);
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
            AttachmentError?.Invoke("Couldn’t open the file picker.");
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
            IsVisible = false, IsHitTestVisible = false, Background = Brush("#EE151515"),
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
                AttachmentError?.Invoke("Drop files to attach them. Folders can’t be attached.");
                return;
            }
            e.Handled = true;
            AcceptSelectedFiles(current!, files.Cast<IStorageFile>().ToArray());
        });
    }
}
