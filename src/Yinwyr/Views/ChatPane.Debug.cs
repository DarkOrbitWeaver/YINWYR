#if DEBUG
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Yinwyr.Views;

internal sealed partial class ChatPane
{
    internal string? DebugCurrentChatId => current?.Id;

    internal void DebugOpenDetails() => DetailsRequested?.Invoke();

    internal void DebugToggleMessageInfo(int messageIndex)
    {
        if (current is null || current.Messages.Count == 0) return;
        int idx = Math.Clamp(messageIndex, 0, current.Messages.Count - 1);
        ToggleMessageInfo(current.Messages[idx]);
    }

    internal void DebugSetEmojiPickerOpen(bool open)
    {
        if (emojiButton.Flyout is not Flyout flyout) return;
        if (open) flyout.ShowAt(emojiButton);
        else flyout.Hide();
    }

    internal void DebugSetHoverReactOpen(int rowIndex, bool open)
    {
        var triggers = this.GetVisualDescendants()
            .OfType<Button>()
            .Where(b => Equals(AutomationProperties.GetName(b), "React to message"))
            .ToArray();
        if (triggers.Length == 0) return;
        var trigger = triggers[Math.Clamp(rowIndex, 0, triggers.Length - 1)];
        trigger.IsVisible = true;
        trigger.Opacity = 1;
        if (open) trigger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        else trigger.Flyout?.Hide();
    }

    internal void DebugSelectStagedCaption(string chatId, Guid draftId, string caption)
    {
        if (current?.Id != chatId) return;
        pendingCaptions[draftId] = caption;
        RefreshDesktopCaptionField(current, current.StagedFiles);
    }
}
#endif
