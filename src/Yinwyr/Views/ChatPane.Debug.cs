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
        if (emojiButton.Flyout is not Flyout flyout)
            throw new InvalidOperationException("The desktop emoji picker is unavailable.");
        if (open) flyout.ShowAt(emojiButton);
        else flyout.Hide();
    }

    internal void DebugSetHoverReactOpen(int rowIndex, bool open)
    {
        if (!open)
        {
            reactionPicker?.Hide();
            return;
        }

        var triggers = this.GetVisualDescendants()
            .OfType<Button>()
            .Where(b => Equals(AutomationProperties.GetName(b), "React to message"))
            .ToArray();
        if (rowIndex < 0 || rowIndex >= triggers.Length)
            throw new InvalidOperationException("The message reaction button is unavailable.");
        triggers[rowIndex].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (reactionPicker is not { IsOpen: true })
            throw new InvalidOperationException("The message reaction picker did not open.");
    }

    internal void DebugSetMobileFilesPreview(bool enabled) => debugForceMobileFiles = enabled;

    internal void DebugSelectStagedFile(Guid draftId)
    {
        if (current is not { } chat || chat.StagedFiles.FirstOrDefault(draft => draft.Id == draftId) is not { } file)
            throw new InvalidOperationException("The staged audit file is missing.");
        SelectDesktopTrayFile(chat, file);
    }
}
#endif
