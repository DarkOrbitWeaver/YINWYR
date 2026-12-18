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
    private readonly Grid specialAttachmentTile = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
    private readonly WrapPanel desktopFileTiles = new() { ItemWidth = 116, ItemHeight = 154 };
    private readonly Dictionary<Guid, Button> pasteInsertButtons = [];
    private readonly Dictionary<Guid, string> pendingCaptions = [];
    private TextBox? focusedCaptionBox;
    private readonly ScrollViewer fileTray = new()
    {
        IsVisible = false, MaxHeight = 240,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly TextBlock fileTransferStatus = new() { Foreground = SecondaryBrush, FontSize = 12 };
    private readonly ProgressBar fileTransferProgress = new() { Height = 3, Minimum = 0, Maximum = 100, IsVisible = false };
    private readonly TextBlock fileDraftNotice = new() { Foreground = SecondaryBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private IReadOnlyList<AttachmentDraft> renderedFiles = [];
    private readonly Dictionary<Guid, WriteableBitmap> fileThumbnails = [];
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
    internal event Action<ConversationEntry>? FilePickerRequested;
    internal event Action<ConversationEntry, VoiceRecordingGesture?>? VoiceNoteRequested;
    internal event Action<ConversationEntry, string>? TextAttachmentReviewRequested;
    internal event Action<ConversationEntry, Guid>? PastedTextInsertRequested;
    internal event Action<ConversationEntry, AttachmentDraft>? TextDraftPreviewRequested;
    internal event Action<ConversationEntry, IReadOnlyList<AttachmentDraft>, string?, bool>? AttachmentSendRequested;
    internal event Action<ConversationEntry, AttachmentDraft>? AttachmentRemoveRequested;
    internal event Action<ConversationEntry, AttachmentDraft, string?>? AttachmentCaptionRequested;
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
                info.Caption ?? (message.Album is { } album ? $"Album · {album.Index + 1} of {album.Count}" : null)),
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
            composerBox.Focus();
            composerBox.CaretIndex = composerBox.Text?.Length ?? 0;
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
        fileTray.Content = desktopFileTiles;
        mobileFileSummary.Classes.Add("link");
        mobileFileSummary.HorizontalAlignment = HorizontalAlignment.Left;
        mobileFileSummary.Click += (_, _) =>
        {
            if (CanUseAttachments() && current is { } chat) ShowMobileAttachmentReview(chat.Id);
        };
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(attachmentEditor);
        actions.Children.Add(attachmentReview);
        actions.Children.Add(attachmentRemove);
        var grid = new StackPanel { Spacing = 3 };
        grid.Children.Add(specialAttachmentTile);
        grid.Children.Add(mobileFileSummary);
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
        fileTray.IsVisible = !OperatingSystem.IsAndroid() && draft is null && attachmentBar.IsVisible;
        mobileFileSummary.IsVisible = OperatingSystem.IsAndroid() && draft is null && attachmentBar.IsVisible;
        mobileFileSummary.IsEnabled = CanUseAttachments();
        RefreshFileTray();
        foreach (var file in files.Where(d => d.IsPastedText))
            if (pasteInsertButtons.TryGetValue(file.Id, out var insert)) insert.IsVisible = CanInsertPastedText(file);
        foreach (Guid id in pendingCaptions.Keys.Where(id => files.All(d => d.Id != id)).ToArray())
            pendingCaptions.Remove(id);
        foreach (Guid id in fileThumbnails.Keys.Where(id => !attachmentBar.IsVisible || files.All(d => d.Id != id)).ToArray())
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
            progressText = $"{phase}{position}{file} · {progress.CompletedBytes:N0} / {progress.TotalBytes:N0} bytes";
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
        attachmentRemove.IsEnabled = CanUseAttachments() || progressText is not null && workspaceBusy;
        attachmentRemove.IsVisible = draft is not null || progressText is not null && workspaceBusy;
        fileDraftNotice.Text = files.Count > 0 && current is { } chat && replies.ContainsKey(chat.Id)
            ? "Clear the reply to send these attachments." : "";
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
        attachmentEditor.IsVisible = false;
        attachmentEditor.IsEnabled = !workspaceBusy;
        attachmentEditor.Content = "Show in text field";
        attachmentReview.IsVisible = draft.Info.Kind == AttachmentKind.Voice && AccountAvailability.CanUseVoiceNotes ||
            draft.Info.Kind == AttachmentKind.Sticker && AccountAvailability.CanUseStickers;
        attachmentReview.Content = draft.Info.Kind == AttachmentKind.Sticker ? "Review sticker" : "Review recording";
        attachmentReview.IsEnabled = CanUseAttachments();
        UpdateComposerSurface();
    }

    private void UpdateComposerSurface()
    {
        composerFrame.IsVisible = voiceComposer.Child is null;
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
        IReadOnlyList<AttachmentDraft> files = attachmentBar.IsVisible && SpecialAttachment is null && chat is not null
            ? chat.StagedFiles : [];
        if (OperatingSystem.IsAndroid())
        {
            if (thumbnailChanged || !files.SequenceEqual(renderedFiles))
            {
                renderedFiles = files;
                renderedTrayChat = chat?.Id;
                RefreshMobileFileSummary(files);
            }
            return;
        }
        desktopFileTiles.IsEnabled = CanUseAttachments();
        if (chat?.Id != renderedTrayChat) fileFocusAfterRemoval = null;
        RestoreAttachmentFocus(files);
        if (!thumbnailChanged && files.SequenceEqual(renderedFiles)) return;
        double offset = fileTray.Offset.Y;
        if (chat?.Id != renderedTrayChat) offset = 0;
        renderedFiles = files;
        renderedTrayChat = chat?.Id;
        desktopFileTiles.Children.Clear();
        pasteInsertButtons.Clear();
        foreach (var draft in files) desktopFileTiles.Children.Add(CreateDesktopFileTile(chat!, draft));
        if (offset == 0) fileTray.Offset = default;
        else Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(renderedFiles, files)) fileTray.Offset = new Vector(0, offset);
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

    private Control CreateCaptionBox(ConversationEntry chat, AttachmentDraft draft, bool touch = false)
    {
        string initial = pendingCaptions.TryGetValue(draft.Id, out string? pending) ? pending : draft.Info.Caption ?? "";
        var box = new TextBox
        {
            Text = initial,
            PlaceholderText = "Add a caption",
            FontSize = touch ? 14 : 12,
            MinHeight = touch ? 48 : 24,
            Padding = touch ? new Thickness(10, 8) : new Thickness(6, 3),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
        // No obsidian-inner class here: its template style makes the field transparent, and a caption box needs a visible edge.
            IsEnabled = CanUseAttachments()
        };
        box.Classes.Add("obsidian-inner");
        AutomationProperties.SetName(box, $"Caption for {draft.Info.Name}");
        box.TextChanged += (_, _) => pendingCaptions[draft.Id] = box.Text ?? "";
        box.GotFocus += (_, _) => focusedCaptionBox = box;
        bool committed = false;
        bool Commit()
        {
            if (committed) return true;
            string? caption = NormalizeCaption(box.Text);
            if (caption is not null && Encoding.UTF8.GetByteCount(caption) > AttachmentDraft.MaxCaptionBytes)
            {
                AttachmentError?.Invoke("That caption is too long.");
                return false;
            }
            committed = true;
            if (caption != draft.Info.Caption)
                AttachmentCaptionRequested?.Invoke(chat, draft, caption);
            return true;
        }
        Func<bool> commit = Commit;
        box.Tag = commit;
        box.LostFocus += (_, _) =>
        {
            if (ReferenceEquals(focusedCaptionBox, box)) focusedCaptionBox = null;
            commit();
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (commit() && !OperatingSystem.IsAndroid()) composerBox.Focus();
        };
        return new Border
        {
            Background = InsetBrush,
            BorderBrush = MutedBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 3, 0, 0),
            Child = box
        };
    }

    internal bool CommitFocusedCaption()
    {
        if (focusedCaptionBox?.Tag is Func<bool> commit) return commit();
        return true;
    }

    private Control CreateDesktopFileTile(ConversationEntry chat, AttachmentDraft draft)
    {
        var visual = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto,Auto") };
        Control artwork = fileThumbnails.TryGetValue(draft.Id, out var thumbnail)
            ? new Image { Source = thumbnail, Stretch = Stretch.UniformToFill }
            : Icons.Stroke(AttachmentPresentation.Icon(draft.Info.Kind), 28, SecondaryBrush);
        var previewArea = new Border { Height = 66, CornerRadius = new CornerRadius(7), ClipToBounds = true,
            Background = InsetBrush, Child = artwork };
        if (artwork is not Image)
            artwork.HorizontalAlignment = HorizontalAlignment.Center;
        bool image = AccountAvailability.CanPreviewImages && AttachmentPresentation.IsPreviewableImage(draft.Info);
        if (image || draft.Info.Kind == AttachmentKind.Text)
        {
            var open = new Button { Content = previewArea, Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch };
            open.Classes.Add("link");
            AutomationProperties.SetName(open, $"Preview {draft.Info.Name}");
            open.Click += (_, _) =>
            {
                if (CanUseAttachments() && current?.Id == chat.Id && current.StagedFiles.Contains(draft))
                {
                    if (image) ImageDraftReviewRequested?.Invoke(current, draft);
                    else TextDraftPreviewRequested?.Invoke(current, draft);
                }
            };
            visual.Children.Add(open);
        }
        else visual.Children.Add(previewArea);

        string fileName = draft.IsPastedText ? "Pasted text" : draft.Info.Name;
        string extension = Path.GetExtension(fileName);
        bool split = extension.Length is > 1 and <= 9 && fileName.Length > extension.Length;
        var stem = new TextBlock { Text = split ? fileName[..^extension.Length] : fileName, FontSize = 12,
            Foreground = PrimaryBrush, TextTrimming = TextTrimming.CharacterEllipsis };
        var name = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), HorizontalAlignment = HorizontalAlignment.Left,
            Children = { stem } };
        if (split)
        {
            var suffix = new TextBlock { Text = extension, FontSize = 12, Foreground = PrimaryBrush };
            Grid.SetColumn(suffix, 1);
            name.Children.Add(suffix);
        }
        ToolTip.SetTip(name, draft.Info.Name);
        Grid.SetRow(name, 1);
        visual.Children.Add(name);
        Control footer;
        if (draft.IsPastedText)
        {
            var insert = new Button { Content = "Show in text field", FontSize = 11, Padding = new Thickness(0),
                MinHeight = 20, IsVisible = CanInsertPastedText(draft), HorizontalAlignment = HorizontalAlignment.Left };
            insert.Classes.Add("link");
            WirePasteInsert(insert, chat, draft);
            footer = insert;
        }
        else footer = new TextBlock { Text = AttachmentPresentation.Size(draft.Info.Size), FontSize = 11, Foreground = SecondaryBrush };
        Grid.SetRow(footer, 3);
        if (CanCaption(draft))
        {
            var caption = CreateCaptionBox(chat, draft);
            Grid.SetRow(caption, 2);
            visual.Children.Add(caption);
        }
        visual.Children.Add(footer);

        var remove = IconActionButton(Icons.Close, $"Remove {draft.Info.Name}", 12);
        remove.Tag = draft.Id;
        remove.Width = remove.Height = 24;
        remove.Background = InsetBrush;
        remove.HorizontalAlignment = HorizontalAlignment.Right;
        remove.VerticalAlignment = VerticalAlignment.Top;
        remove.Click += (_, _) => RemoveFileTile(chat, draft, remove);
        var card = new Grid { Children = { visual, remove } };
        return new Border { Background = Palette.DarkSurface, CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4), Margin = new Thickness(3), Child = card };
    }

    private void RemoveFileTile(ConversationEntry chat, AttachmentDraft draft, Button remove)
    {
        if (!CanUseAttachments() || current?.Id != chat.Id || !current.StagedFiles.Contains(draft)) return;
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
        if (!attachmentBar.IsVisible || current?.Id != chatId || current.StagedFiles.All(d => d.Id != id)) return false;
        fileThumbnails.Remove(id, out var previous);
        fileThumbnails.Add(id, bitmap);
        RefreshFileTray(thumbnailChanged: true);
        RefreshMobileAttachmentReview(force: true);
        if (previous is not null) AttachmentBitmap.ClearAndDispose(previous);
        return true;
    }

    internal void ClearFileThumbnails()
    {
        CloseMobileAttachmentReview();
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
                AttachmentError?.Invoke("Drop files to attach them. Folders can’t be attached.");
                return;
            }
            e.Handled = true;
            AcceptSelectedFiles(current!, files.Cast<IStorageFile>().ToArray());
        });
    }
}
