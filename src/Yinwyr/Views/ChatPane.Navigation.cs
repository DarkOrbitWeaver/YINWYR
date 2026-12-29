using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Controls;
using Yinwyr.Core;

namespace Yinwyr.Views;

// Getting back to the newest message, and the keyboard shortcuts that act on the open chat.
internal sealed partial class ChatPane
{
    // Far enough from the end that a small nudge doesn't bring the button up.
    private const double JumpThreshold = 160;

    private Border jumpToLatest = null!;
    private Button jumpToLatestButton = null!;
    private Border jumpBadge = null!;
    private TextBlock jumpBadgeText = null!;
    private int unreadBelow;

    // Raised when the newest messages are outside the loaded history window.
    internal event Action<string>? LatestRequested;

    private Control BuildJumpToLatest()
    {
        double size = OperatingSystem.IsAndroid() ? 48 : 40;
        jumpToLatestButton = IconActionButton(Icons.ChevronDown, "Jump to latest message", 18);
        jumpToLatestButton.Width = jumpToLatestButton.Height = size;
        jumpToLatestButton.MinWidth = jumpToLatestButton.MinHeight = size;
        jumpToLatestButton.CornerRadius = new CornerRadius(size / 2);
        jumpToLatestButton.Click += (_, _) =>
        {
            JumpToLatest();
            // The button hides once used, so hand focus on. Android would raise the keyboard.
            if (!OperatingSystem.IsAndroid()) FocusComposer();
        };
        jumpBadgeText = new TextBlock
        {
            FontSize = 11, FontWeight = FontWeight.Bold, Foreground = CanvasBrush,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        jumpBadge = new Border
        {
            Name = "JumpToLatestBadge", IsVisible = false, IsHitTestVisible = false,
            Background = PrimaryBrush, CornerRadius = new CornerRadius(999),
            MinWidth = 20, MinHeight = 20, Padding = new Thickness(5, 0),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Child = jumpBadgeText
        };
        var circle = new Border
        {
            Background = Palette.Raised, BorderBrush = Palette.StrongBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999), Margin = new Thickness(0, 10, 0, 0),
            Child = jumpToLatestButton
        };
        return jumpToLatest = new Border
        {
            Name = "JumpToLatest", IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 16, 12),
            Child = new Grid { Children = { circle, jumpBadge } }
        };
    }

    private bool IsAwayFromLatest() => current is { Messages.Count: > 0 } chat &&
        (chat.HasNewerMessages ||
         historyScroll.Extent.Height - historyScroll.Viewport.Height - historyScroll.Offset.Y > JumpThreshold);

    private void UpdateJumpToLatest()
    {
        // Rows are briefly at the wrong offset while a saved position is being restored.
        if (restorePending) return;
        bool show = IsAwayFromLatest();
        jumpToLatest.IsVisible = show;
        // Keep clear of the upload card, which sits along the bottom of the history.
        double bottom = show && pendingUploadCard.IsVisible ? 12 + pendingUploadCard.Bounds.Height + 8 : 12;
        if (jumpToLatest.Margin.Bottom != bottom) jumpToLatest.Margin = new Thickness(0, 0, 16, bottom);
        int unread = show ? unreadBelow : 0;
        jumpBadge.IsVisible = unread > 0;
        jumpBadgeText.Text = unread > 99 ? "99+" : unread > 0 ? unread.ToString() : "";
        string name = unread > 0 ? $"Jump to latest message, {unread} unread" : "Jump to latest message";
        if (AutomationProperties.GetName(jumpToLatestButton) != name)
        {
            AutomationProperties.SetName(jumpToLatestButton, name);
            ToolTip.SetTip(jumpToLatestButton, name);
        }
    }

    internal void SetUnreadBelow(string chatId, int unread)
    {
        if (current?.Id != chatId) return;
        unreadBelow = unread;
        UpdateJumpToLatest();
    }

    internal void JumpToLatest()
    {
        if (current is not { Messages.Count: > 0 } chat) return;
        bool atEnd = historyScroll.Extent.Height - historyScroll.Viewport.Height - historyScroll.Offset.Y <= 1;
        if (atEnd && !chat.HasNewerMessages) return;
        // A queued restore would put the old reading position back.
        historyRevision++;
        restorePending = false;
        if (timelineRows.Count > 0) timelineHost.ScrollIntoView(timelineRows.Count - 1);
        timelineHost.UpdateLayout();
        historyScroll.ScrollToEnd();
        if (chat.HasNewerMessages)
        {
            ResetHistoryPaging();
            LatestRequested?.Invoke(chat.Id);
        }
        UpdateJumpToLatest();
    }

    // Up in an empty composer edits your newest text message, as desktop messengers do.
    private bool TryEditLastMessage()
    {
        if (current is not { HasNewerMessages: false } chat || editingMessage is not null || replyBar.IsVisible ||
            chat.StagedFiles.Count > 0 || !string.IsNullOrEmpty(composerBox.Text))
            return false;
        for (int i = chat.Messages.Count - 1; i >= 0; i--)
        {
            var message = chat.Messages[i];
            if (!message.IsOwn || message.IsWithdrawn) continue;
            // Only the newest own message: silently editing an older one would be a surprise.
            if (message.Attachment is not null || !message.Revision.HasValue || !CanChangeOwnMessage(message))
                return false;
            EditMessageRequested?.Invoke(chat, message);
            return true;
        }
        return false;
    }

    internal bool CancelReply()
    {
        if (current is null || !replyBar.IsVisible || !replies.Remove(current.Id)) return false;
        UpdateReplyBar();
        UpdateSendButtonState();
        composerBox.Focus();
        return true;
    }

    // Typing with nothing else taking text goes to the open chat's composer.
    internal bool TypeIntoComposer(string text)
    {
        if (current is null || string.IsNullOrWhiteSpace(text) || !composerBox.IsEffectivelyVisible ||
            !composerBox.IsEffectivelyEnabled || composerBox.IsReadOnly || !composerBox.Focus())
            return false;
        composerBox.SelectedText = text;
        return true;
    }
}
