using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Yinwyr.Views;

// Shows that chats are waiting while you are somewhere else in the app.
public sealed partial class AppShellView
{
    private readonly List<Button> messagesNavButtons = [];
    private readonly List<(Border Badge, TextBlock Text)> unreadBadges = [];

    private Control WithUnreadBadge(Control icon, bool beside)
    {
        var text = new TextBlock
        {
            FontSize = 10, FontWeight = FontWeight.Bold, Foreground = CanvasBrush,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        var badge = new Border
        {
            Name = "UnreadBadge", IsVisible = false, IsHitTestVisible = false,
            Background = PrimaryBrush, CornerRadius = new CornerRadius(999),
            MinWidth = 16, Height = 16, Padding = new Thickness(4, 0),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            // Hangs off the icon's corner without changing the tab's layout.
            RenderTransform = new TranslateTransform(beside ? 6 : 10, beside ? -8 : -6), Child = text
        };
        unreadBadges.Add((badge, text));
        return new Grid { HorizontalAlignment = HorizontalAlignment.Center, Children = { icon, badge } };
    }

    // Counts chats, not messages. Muted and archived chats stay quiet.
    private void UpdateUnreadBadges()
    {
        int count = 0;
        foreach (var chat in conversations)
            if (chat is { UnreadCount: > 0, IsMuted: false, IsArchived: false }) count++;
        string label = count > 99 ? "99+" : count.ToString();
        foreach (var (badge, text) in unreadBadges)
        {
            badge.IsVisible = count > 0;
            text.Text = label;
        }
        string name = count == 0 ? "Messages" : count == 1 ? "Messages, 1 unread chat" : $"Messages, {count} unread chats";
        foreach (var button in messagesNavButtons) AutomationProperties.SetName(button, name);
    }
}
