using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Yinwyr.Core;

namespace Yinwyr.Views;

internal sealed partial class ChatPane
{
    private readonly HashSet<string> selectedMessages = new(StringComparer.Ordinal);
    // Focus ring only for keyboard focus; a mouse click must not leave a highlighted bubble.
    private Border? keyboardFocusedBubble;
    private Border? selectionBar;
    private TextBlock? selectionCount;
    private Button? deleteSelection;

    private Control CreateSelectionBar()
    {
        selectionCount = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Foreground = PrimaryBrush };
        var cancel = new Button { Content = "Cancel" };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => ClearMessageSelection();
        deleteSelection = new Button { Content = "Delete for me" };
        deleteSelection.Classes.Add("danger");
        deleteSelection.Click += (_, _) =>
        {
            if (!workspaceBusy && current is { } chat && selectedMessages.Count > 0)
                DeleteMessagesRequested?.Invoke(chat, selectedMessages.ToArray());
        };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, deleteSelection }
        };
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            Children = { selectionCount, actions }
        };
        Grid.SetColumn(actions, 1);
        selectionBar = new Border
        {
            IsVisible = false, Background = PanelBrush, Padding = new Avalonia.Thickness(16, 8), Child = row
        };
        return selectionBar;
    }

    private void AttachMessageSelection(Border bubble, MessageEntry message)
    {
        bubble.Focusable = selectedMessages.Count > 0 || !OperatingSystem.IsAndroid();
        bubble.AddHandler(InputElement.TappedEvent, (_, e) =>
        {
            if (selectedMessages.Count == 0 || workspaceBusy) return;
            if (e.Source is Visual source && IsAttachmentButton(source)) return;
            e.Handled = true;
            ToggleMessageSelection(message);
        }, RoutingStrategies.Bubble, true);
        bubble.KeyDown += (_, e) =>
        {
            if (selectedMessages.Count == 0 || e.Key != Key.Space || workspaceBusy) return;
            e.Handled = true;
            ToggleMessageSelection(message);
        };
        bubble.GotFocus += (_, e) =>
        {
            if (e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional) keyboardFocusedBubble = bubble;
            ApplyMatch(bubble, message);
        };
        bubble.LostFocus += (_, _) =>
        {
            if (ReferenceEquals(keyboardFocusedBubble, bubble)) keyboardFocusedBubble = null;
            ApplyMatch(bubble, message);
        };
    }

    private static bool IsAttachmentButton(Visual source)
    {
        if (source is Button own && own.Classes.Contains("attachment-body")) return true;
        return source.GetVisualAncestors().OfType<Button>().Any(b => b.Classes.Contains("attachment-body"));
    }

    private void ToggleMessageSelection(MessageEntry message)
    {
        if (workspaceBusy || !IsCurrentMessage(message) || message.IsPendingSend) return;
        if (!selectedMessages.Remove(message.Id))
        {
            if (selectedMessages.Count >= 100) return;
            selectedMessages.Add(message.Id);
        }
        UpdateMessageSelection();
    }

    private void PruneMessageSelection()
    {
        if (selectedMessages.Count == 0) return;
        var existing = current?.Messages.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        selectedMessages.RemoveWhere(id => existing?.Contains(id) != true);
        UpdateMessageSelection();
    }

    internal void ClearMessageSelection()
    {
        if (selectedMessages.Count == 0) return;
        selectedMessages.Clear();
        UpdateMessageSelection();
    }

    private void UpdateMessageSelection()
    {
        if (selectionBar is not null) selectionBar.IsVisible = selectedMessages.Count > 0;
        if (selectionCount is not null) selectionCount.Text = selectedMessages.Count >= 100 ? "100 selected · limit reached" : $"{selectedMessages.Count} selected";
        if (deleteSelection is not null) deleteSelection.IsEnabled = !workspaceBusy && selectedMessages.Count > 0;
        foreach (var bubble in RealizedBubbles())
        {
            if (bubble.Tag is not MessageEntry message) continue;
            bubble.Focusable = selectedMessages.Count > 0 || !OperatingSystem.IsAndroid();
            ApplyMatch(bubble, message);
        }
    }
}
