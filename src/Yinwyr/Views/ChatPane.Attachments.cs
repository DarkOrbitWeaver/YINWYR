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
    private readonly Button attachmentEditor = new() { Content = "Show in text field" };
    private readonly ContentControl longDraftActionHost = new() { IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid specialAttachmentTile = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
    private const double FileTileStride = 126;
    private readonly StackPanel fileTileGroups = new() { Orientation = Orientation.Horizontal, Spacing = 5 };
    private readonly ScrollViewer fileTray = new()
    {
        IsVisible = false, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
    };
    private readonly TextBlock fileTransferStatus = new() { Foreground = SecondaryBrush, FontSize = 12 };
    private readonly TextBlock fileDraftNotice = new() { Foreground = SecondaryBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private IReadOnlyList<AttachmentDraft> renderedFiles = [];
    private readonly Dictionary<Guid, WriteableBitmap> fileThumbnails = [];
    private string? renderedTrayChat;
    private (Guid Removed, Guid? Next)? fileFocusAfterRemoval;
    private Border? dropOverlay;
    private bool attachmentAccess;
    private Guid? reviewedId;
    private Guid? expandedTextDraftId;
    private string? reviewedText;
    private (string ChatId, string Text)? pendingTextReview;
    private AttachmentProgress? attachmentProgress;
    private string? transferFileName;
    private int transferNumber, transferCount;

    internal event Action<ConversationEntry, IReadOnlyList<IStorageFile>, IDisposable?>? FilesSelected;
    internal event Action<ConversationEntry, Bitmap>? ClipboardImageSelected;
    internal event Action<ConversationEntry>? FilePickerRequested;
    internal event Action<ConversationEntry, VoiceRecordingGesture?>? VoiceNoteRequested;
    internal event Action<ConversationEntry, string>? TextAttachmentReviewRequested;
    internal event Action<ConversationEntry, IReadOnlyList<AttachmentDraft>, string?, bool>? AttachmentSendRequested;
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
        actions.Children.Add(longDraftActionHost);
        var grid = new StackPanel { Spacing = 3 };
        grid.Children.Add(specialAttachmentTile);
        grid.Children.Add(fileTray);
        grid.Children.Add(fileTransferStatus);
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
        string? progressText = null;
        if (attachmentProgress is { } progress)
        {
            string phase = progress.Phase == AttachmentPhase.Uploading ? "Uploading" : "Verifying";
            string position = transferCount > 1 ? $" {transferNumber} of {transferCount}" : "";
            string file = transferFileName is { } name ? $" · {name}" : "";
            progressText = $"{phase}{position}{file} · {progress.CompletedBytes:N0} / {progress.TotalBytes:N0} bytes";
        }
        fileTransferStatus.IsVisible = draft is null && progressText is not null;
        fileTransferStatus.Text = fileTransferStatus.IsVisible ? progressText : "";
        attachmentRemove.Content = progressText is not null && workspaceBusy ? "Cancel upload" : "Remove";
        attachmentRemove.IsEnabled = CanUseAttachments() || progressText is not null && workspaceBusy;
        attachmentRemove.IsVisible = draft is not null || progressText is not null && workspaceBusy;
        fileDraftNotice.Text = files.Count == 0 ? "" : current is { } chat && replies.ContainsKey(chat.Id)
            ? "Clear the reply to send these attachments."
            : draft?.IsTextDraft != true && !string.IsNullOrWhiteSpace(composerBox.Text)
                ? "Attachments only. Your text stays in drafts." : "";
        fileDraftNotice.IsVisible = !string.IsNullOrEmpty(fileDraftNotice.Text);
        if (draft is null)
        {
            attachmentTitle.Text = attachmentStatus.Text = attachmentExcerpt.Text = "";
            attachmentEditor.IsVisible = attachmentReview.IsVisible = false;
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
        attachmentReview.IsVisible = draft.Info.Kind == AttachmentKind.Voice && AccountAvailability.CanUseVoiceNotes ||
            draft.Info.Kind == AttachmentKind.Sticker && AccountAvailability.CanUseStickers;
        attachmentReview.Content = draft.Info.Kind == AttachmentKind.Sticker ? "Review sticker" : "Review recording";
        attachmentReview.IsEnabled = CanUseAttachments();
        UpdateComposerSurface();
    }

    private void UpdateComposerSurface()
    {
        bool showLongDraftCard = attachmentBar.IsVisible && SpecialAttachment is { IsTextDraft: true } draft &&
            draft.Id != expandedTextDraftId && string.Equals(reviewedText, composerBox.Text, StringComparison.Ordinal);
        if (showLongDraftCard && !ReferenceEquals(longDraftActionHost.Content, composerActions))
        {
            composerActionHost.Content = null;
            longDraftActionHost.Content = composerActions;
        }
        else if (!showLongDraftCard && !ReferenceEquals(composerActionHost.Content, composerActions))
        {
            longDraftActionHost.Content = null;
            composerActionHost.Content = composerActions;
        }
        longDraftActionHost.IsVisible = showLongDraftCard;
        composerFrame.IsVisible = voiceComposer.Child is null && !showLongDraftCard;
        composerBox.IsVisible = !showLongDraftCard;
        emojiButton.IsVisible = !showLongDraftCard;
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

    private void RefreshFileTray(bool thumbnailChanged = false)
    {
        var chat = current;
        IReadOnlyList<AttachmentDraft> files = fileTray.IsVisible && chat is not null ? chat.StagedFiles : [];
        fileTileGroups.IsEnabled = CanUseAttachments();
        if (chat?.Id != renderedTrayChat) fileFocusAfterRemoval = null;
        RestoreAttachmentFocus(files);
        if (!thumbnailChanged && files.SequenceEqual(renderedFiles)) return;
        double offset = fileTray.Offset.X;
        if (chat?.Id != renderedTrayChat) offset = 0;
        else if (renderedFiles.Count > 0 && files.Count > 0)
        {
            int before = Math.Min((int)(offset / FileTileStride), renderedFiles.Count - 1);
            var orderedIds = files.Select(item => item.Id).ToArray();
            for (int i = before; i < renderedFiles.Count; i++)
            {
                int after = Array.IndexOf(orderedIds, renderedFiles[i].Id);
                if (after < 0) continue;
                offset = Math.Max(0, offset + (after - i) * FileTileStride);
                break;
            }
        }
        renderedFiles = files;
        renderedTrayChat = chat?.Id;
        fileTileGroups.Children.Clear();
        foreach (var draft in files) fileTileGroups.Children.Add(CreateFileTile(chat!, draft));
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
            var button = fileTileGroups.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => Equals(b.Tag, focus.Next));
            if (button is null || !button.Focus()) composerBox.Focus();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private Control CreateFileTile(ConversationEntry chat, AttachmentDraft draft)
    {
        var icon = Icons.Stroke(AttachmentPresentation.Icon(draft.Info.Kind), 20, PrimaryBrush);
        Control preview = fileThumbnails.TryGetValue(draft.Id, out var thumbnail) ? new Image
        {
            Source = thumbnail, MaxWidth = OperatingSystem.IsAndroid() ? 61 : 77, Height = 34,
            Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left
        } : icon;
        if (AccountAvailability.CanPreviewImages && AttachmentPresentation.IsPreviewableImage(draft.Info))
        {
            var open = IconActionButton(Icons.Image, $"Preview {draft.Info.Name}", 20);
            open.Content = preview;
            if (thumbnail is not null)
            {
                open.Width = OperatingSystem.IsAndroid() ? 61 : 77;
                open.Height = OperatingSystem.IsAndroid() ? 48 : 36;
            }
            open.Click += (_, _) =>
            {
                if (CanUseAttachments() && current?.Id == chat.Id && current.StagedFiles.Contains(draft))
                    ImageDraftReviewRequested?.Invoke(current, draft);
            };
            preview = open;
        }
        var remove = IconActionButton(Icons.Close, $"Remove {draft.Info.Name}", 14);
        remove.Tag = draft.Id;
        remove.Width = remove.Height = OperatingSystem.IsAndroid() ? 48 : 26;
        remove.Background = InsetBrush;
        remove.VerticalAlignment = VerticalAlignment.Top;
        remove.Click += (_, _) =>
        {
            if (CanUseAttachments() && current?.Id == chat.Id && current.StagedFiles.Contains(draft))
            {
                if (!OperatingSystem.IsAndroid() && remove.IsFocused)
                {
                    var order = current.StagedFiles.Select(item => item.Id).ToArray();
                    int index = Array.IndexOf(order, draft.Id);
                    Guid? next = order.Length <= 1 ? null : order[index < order.Length - 1 ? index + 1 : index - 1];
                    fileFocusAfterRemoval = (draft.Id, next);
                }
                AttachmentRemoveRequested?.Invoke(current, draft);
            }
        };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { preview, remove } };
        preview.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(remove, 1);
        string extension = Path.GetExtension(draft.Info.Name);
        string stem = extension.Length is > 0 and <= 10 ? draft.Info.Name[..^extension.Length] : draft.Info.Name;
        var name = new TextBlock { Text = stem, FontSize = 12, Foreground = PrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis };
        var filename = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"), HorizontalAlignment = HorizontalAlignment.Left,
            Children = { name }
        };
        if (stem.Length != draft.Info.Name.Length)
        {
            var suffix = new TextBlock { Text = extension, FontSize = 12, Foreground = PrimaryBrush };
            Grid.SetColumn(suffix, 1);
            filename.Children.Add(suffix);
        }
        ToolTip.SetTip(filename, draft.Info.Name);
        var size = new TextBlock { Text = AttachmentPresentation.Size(draft.Info.Size), FontSize = 11, Foreground = SecondaryBrush };
        return new Border
        {
            Width = FileTileStride - fileTileGroups.Spacing, Padding = new Thickness(5, 3, 3, 5),
            CornerRadius = new CornerRadius(8), Background = OutgoingBrush,
            Child = new StackPanel { Children = { header, filename, size } }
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
