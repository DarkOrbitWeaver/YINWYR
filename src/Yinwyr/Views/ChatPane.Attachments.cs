using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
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
    private Border? dropOverlay;
    private bool attachmentAccess;
    private Guid? reviewedId;
    private Guid? expandedTextDraftId;
    private string? reviewedText;
    private (string ChatId, string Text)? pendingTextReview;
    private AttachmentProgress? attachmentProgress;

    internal event Action<ConversationEntry, IStorageFile>? FileSelected;
    internal event Action<ConversationEntry>? FilePickerRequested;
    internal event Action<ConversationEntry, VoiceRecordingGesture?>? VoiceNoteRequested;
    internal event Action<ConversationEntry, string>? TextAttachmentReviewRequested;
    internal event Action<ConversationEntry, AttachmentDraft, string?>? AttachmentSendRequested;
    internal event Action<ConversationEntry, AttachmentDraft>? AttachmentRemoveRequested;
    internal event Action<ConversationEntry, AttachmentDraft>? VoiceDraftReviewRequested;
    internal event Action<ConversationEntry>? StickerLibraryRequested;
    internal event Action<ConversationEntry, AttachmentDraft>? StickerDraftReviewRequested;
    internal event Action? AttachmentTransferCancelRequested;
    internal event Action<string, MessageEntry>? AttachmentOpenRequested;
    internal event Action<string>? AttachmentError;

    private bool CanUseAttachments() => attachmentAccess && messagingAccess && !workspaceBusy &&
        current is { Trust: FriendTrustState.Verified, PeerAccountId: not null };

    private Control AttachmentMessageBody(MessageEntry message, AttachmentInfo info)
    {
        var button = new Button
        {
            Content = AttachmentPresentation.Row(info, PrimaryBrush, SecondaryBrush),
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
            if (!CanUseAttachments() || current?.AttachmentDraft is not { } draft) return;
            string text = composerBox.Text ?? "";
            if (draft.IsTextDraft && !string.Equals(reviewedText, text, StringComparison.Ordinal))
            {
                RequestTextReview(current, text);
                return;
            }
            AttachmentSendRequested?.Invoke(current, draft, draft.IsTextDraft ? text : null);
        };
        attachmentRemove.Content = "Remove";
        attachmentReview.Content = "Review recording";
        attachmentEditor.Classes.Add("link");
        attachmentEditor.Click += (_, _) =>
        {
            if (current?.AttachmentDraft is not { IsTextDraft: true } draft) return;
            expandedTextDraftId = expandedTextDraftId == draft.Id ? null : draft.Id;
            UpdateAttachmentBar();
            UpdateSendButtonState();
            if (expandedTextDraftId is not null) composerBox.Focus();
        };
        attachmentReview.HorizontalAlignment = HorizontalAlignment.Left;
        attachmentReview.Click += (_, _) =>
        {
            if (!CanUseAttachments() || current?.AttachmentDraft is not { } draft) return;
            if (draft.Info.Kind == AttachmentKind.Voice) VoiceDraftReviewRequested?.Invoke(current, draft);
            else if (draft.Info.Kind == AttachmentKind.Sticker) StickerDraftReviewRequested?.Invoke(current, draft);
        };
        attachmentRemove.Click += (_, _) =>
        {
            if (attachmentProgress is not null && workspaceBusy)
            {
                AttachmentTransferCancelRequested?.Invoke();
                return;
            }
            if (CanUseAttachments() && current?.AttachmentDraft is { } draft)
                AttachmentRemoveRequested?.Invoke(current, draft);
        };
        var details = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children = { attachmentTitle, attachmentExcerpt, attachmentStatus } };
        var tile = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        tile.Children.Add(attachmentIcon);
        Grid.SetColumn(details, 1);
        tile.Children.Add(details);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(attachmentEditor);
        actions.Children.Add(attachmentReview);
        actions.Children.Add(attachmentRemove);
        actions.Children.Add(attachmentSend);
        var grid = new StackPanel { Spacing = 3 };
        grid.Children.Add(tile);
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
        attachButton.IsEnabled = CanUseAttachments() && current?.AttachmentDraft is null;
        var draft = current?.AttachmentDraft;
        voiceButton.IsVisible = attachmentAccess && messagingAccess && AccountAvailability.CanUseVoiceNotes &&
            current is not null && draft is null && string.IsNullOrWhiteSpace(composerBox.Text);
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
            if (draft is not null && pendingTextReview?.ChatId == current?.Id) pendingTextReview = null;
        }
        attachmentBar.IsVisible = attachmentAccess && messagingAccess && draft is not null;
        if (dropOverlay is not null && !CanUseAttachments()) dropOverlay.IsVisible = false;
        if (draft is null)
        {
            attachmentExcerpt.Text = "";
            UpdateComposerSurface();
            return;
        }
        bool changed = draft.IsTextDraft && !string.Equals(reviewedText, composerBox.Text ?? "", StringComparison.Ordinal);
        attachmentTitle.Text = draft.IsTextDraft ? "Long message" : draft.Info.Name;
        attachmentIcon.Content = Icons.Stroke(AttachmentPresentation.Icon(draft.Info.Kind), 23, SecondaryBrush);
        attachmentExcerpt.IsVisible = draft.IsTextDraft && !changed;
        attachmentExcerpt.Text = attachmentExcerpt.IsVisible ? TextExcerpt(reviewedText!) : "";
        attachmentStatus.Text = attachmentProgress is { } progress
            ? $"{(progress.Phase == AttachmentPhase.Uploading ? "Uploading" : "Verifying")} · {progress.CompletedBytes:N0} / {progress.TotalBytes:N0} bytes"
            : changed ? "Text changed · Review again"
            : draft.IsTextDraft ? $"Text file · {AttachmentPresentation.Size(draft.Info.Size)}"
            : AttachmentPresentation.Size(draft.Info.Size);
        attachmentEditor.IsVisible = draft.IsTextDraft && !changed;
        attachmentEditor.IsEnabled = !workspaceBusy;
        attachmentEditor.Content = expandedTextDraftId == draft.Id ? "Hide text field" : "Show in text field";
        attachmentSend.Content = changed ? "Review again" : draft.IsTextDraft ? "Send as file" : "Send file";
        attachmentReview.IsVisible = draft.Info.Kind == AttachmentKind.Voice && AccountAvailability.CanUseVoiceNotes ||
            draft.Info.Kind == AttachmentKind.Sticker && AccountAvailability.CanUseStickers;
        attachmentReview.Content = draft.Info.Kind == AttachmentKind.Sticker ? "Review sticker" : "Review recording";
        attachmentReview.IsEnabled = CanUseAttachments();
        if (attachmentReview.IsVisible) attachmentSend.Content = draft.Info.Kind == AttachmentKind.Sticker ? "Send sticker" : "Send voice note";
        attachmentSend.IsEnabled = CanUseAttachments();
        attachmentRemove.Content = attachmentProgress is not null && workspaceBusy ? "Cancel upload" : "Remove";
        attachmentRemove.IsEnabled = CanUseAttachments() || attachmentProgress is not null && workspaceBusy;
        UpdateComposerSurface();
    }

    private void UpdateComposerSurface()
    {
        bool showLongDraftCard = attachmentBar.IsVisible && current?.AttachmentDraft is { IsTextDraft: true } draft &&
            draft.Id != expandedTextDraftId && string.Equals(reviewedText, composerBox.Text, StringComparison.Ordinal);
        composerFrame.IsVisible = voiceComposer.Child is null && !showLongDraftCard;
    }

    private static string TextExcerpt(string text)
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

    private async Task PickAttachmentAsync()
    {
        if (!CanUseAttachments() || current?.AttachmentDraft is not null) return;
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
                Title = "Attach a file", AllowMultiple = false
            });
            if (files.Count == 1 && CanUseAttachments() && current?.Id == chat.Id)
                FileSelected?.Invoke(chat, files[0]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            AttachmentError?.Invoke("Couldn’t open the file picker.");
        }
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
                Text = "Drop a file to review it", Foreground = PrimaryBrush, FontSize = 20,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetRowSpan(dropOverlay, 5);
        root.Children.Add(dropOverlay);
        DragDrop.SetAllowDrop(root, true);
        void Over(object? _, DragEventArgs e)
        {
            bool allowed = CanUseAttachments() && current?.AttachmentDraft is null &&
                e.DataTransfer.Formats.Contains(DataFormat.File);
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
            if (!CanUseAttachments() || current?.AttachmentDraft is not null) return;
            var files = e.DataTransfer.TryGetFiles()?.ToArray();
            if (files is null) return;
            if (files.Length != 1 || files[0] is not IStorageFile file)
            {
                AttachmentError?.Invoke("Drop one file to review it.");
                return;
            }
            e.Handled = true;
            FileSelected?.Invoke(current!, file);
        });
    }
}
