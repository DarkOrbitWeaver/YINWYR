using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Yinwyr.Core;

namespace Yinwyr.Views;

// Windows keyboard behaviour for moving between chats and writing in the open one.
public sealed partial class AppShellView
{
    private void AttachDesktopChatShortcuts()
    {
        // Tunnel, so a focused text box or list doesn't take Alt+arrow or Ctrl+Tab first.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            int step = e.KeyModifiers switch
            {
                KeyModifiers.Alt when e.Key == Key.Down => 1,
                KeyModifiers.Alt when e.Key == Key.Up => -1,
                KeyModifiers.Control when e.Key == Key.Tab => 1,
                KeyModifiers.Control | KeyModifiers.Shift when e.Key == Key.Tab => -1,
                _ => 0
            };
            if (step != 0 && !e.Handled && CanUseChatShortcuts()) e.Handled = OpenAdjacentChat(step);
        }, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, (_, e) =>
        {
            if (e.Handled || e.Source is TextBox || e.Text is not { } text || !CanUseChatShortcuts() || !ChatVisible)
                return;
            e.Handled = chatPane.TypeIntoComposer(text);
        });
    }

    private bool CanUseChatShortcuts() =>
        route == AppRoute.Messages && !callSurface.IsVisible && !fullScreenOverlayScrim.IsVisible &&
        !mediaPlayerOverlay.IsVisible && !mediaViewer.IsVisible && !sheetScrim.IsVisible &&
        !sharedScrim.IsVisible && !profileScrim.IsVisible && !inspectorOpen;

    // Follows the order shown in the list, including while it is filtered by search.
    private bool OpenAdjacentChat(int step)
    {
        var ids = new List<string>();
        for (int i = 0; i < page.Items.Count; i++)
            if (page.Items[i] is { Name: not null, Id: { } id } && conversations.Exists(chat => chat.Id == id))
                ids.Add(id);
        if (ids.Count == 0) return false;
        int at = selectedConversationId is { } selected ? ids.IndexOf(selected) : -1;
        int next = at < 0 ? (step > 0 ? 0 : ids.Count - 1) : Math.Clamp(at + step, 0, ids.Count - 1);
        if (next == at) return true;
        OpenConversation(ids[next], focusComposer: true);
        // Keep the selected row on screen in a long list, without moving focus to it.
        for (int i = 0; i < page.Items.Count; i++)
            if (page.Items[i] is { Name: not null } row && row.Id == ids[next]) page.Rows.ScrollIntoView(i);
        return true;
    }

    // Enter in search opens the top chat or person, so Ctrl+K, a name and Enter is enough.
    private bool OpenFirstSearchResult()
    {
        // TextChanged is posted, so Enter can arrive before the list has caught up with the text.
        if (page.State?.Term != searchBox.Text?.Trim()) RefreshList(searchOnly: true);
        int index = NextRow(-1, 1);
        if (index < 0) return false;
        page.Rows.ScrollIntoView(index);
        page.Rows.UpdateLayout();
        if (RowButton(page, index) is not { } row) return false;
        row.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return true;
    }
}
