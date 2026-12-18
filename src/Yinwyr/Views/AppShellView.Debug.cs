#if DEBUG
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Core;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private Control? debugPopupOverlay;

    internal ChatPane DebugChatPane => chatPane;

    internal void DebugSelectRoute(AppRoute next) => Navigate(next);

    internal bool DebugOpenFirstConversation()
    {
        if (conversations.Count == 0) return false;
        OpenConversation(conversations[0].Id, focusComposer: false);
        return true;
    }

    internal bool DebugOpenConversationWith(string handle)
    {
        var match = conversations.FirstOrDefault(c =>
            string.Equals(c.DisplayName, handle, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Handle, handle, StringComparison.OrdinalIgnoreCase));
        if (match is null) return false;
        OpenConversation(match.Id, focusComposer: false);
        return true;
    }

    internal void DebugSetOverlay(Control? content)
    {
        if (debugPopupOverlay is not null)
        {
            rootOverlayGrid.Children.Remove(debugPopupOverlay);
            debugPopupOverlay = null;
        }
        if (content is null) return;
        debugPopupOverlay = new Border
        {
            Background = Palette.Panel,
            BorderBrush = Palette.Divider,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 84),
            Child = content
        };
        rootOverlayGrid.Children.Add(debugPopupOverlay);
    }
}
#endif
