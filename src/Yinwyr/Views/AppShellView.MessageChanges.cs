using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    internal event Action<string, string, string, string, MessageRevision>? SendEditRequested;
    internal event Action<string, string, string>? WithdrawRequested;

    private bool CanChangeMessage(ConversationEntry chat, MessageEntry message) =>
        !closed && !workspaceBusy && localVault is not null && chat.PeerAccountId is not null &&
        (chat.IsSelfConversation || serviceAuthenticated && AccountAvailability.CanSendMessages) &&
        message.IsOwn && !message.IsWithdrawn &&
        conversations.Any(c => c.Id == chat.Id && c.Messages.Contains(message));

    private void ShowMessageEdit(ConversationEntry chat, MessageEntry message)
    {
        if (!CanChangeMessage(chat, message) || message.Revision is not { } revision) return;
        if (!chatPane.BeginMessageEdit(chat, message, message.EditDraft ?? message.Body, revision)) return;
        if (message.EditDraftRevision is { } saved && saved != revision)
            ShowOperationError("The message changed after this edit draft was saved. Review the latest message before saving.");
    }

    private void SubmitMessageEdit(ConversationEntry chat, MessageEntry message, string text, MessageRevision revision)
    {
        if (!CanChangeMessage(chat, message) || localVault is not { } vault || chat.PeerAccountId is null) return;
        text = MessageText.Normalize(text);
        if (text.Length == 0) return;
        try
        {
            vault.SaveMessageEditDraft(chat.Id, message.Id, text, revision);
            SendEditRequested?.Invoke(chat.PeerAccountId, chat.Id, message.Id, text, revision);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!closed) ShowLocalError("Couldn't save this edit. Check the text and the latest message version.");
        }
    }

    internal void CompleteMessageEdit(string chatId, string eventId) => chatPane.CompleteMessageEdit(chatId, eventId);

    private void ShowSelectableMessageText(MessageEntry message)
    {
        if (closed || message.IsWithdrawn || string.IsNullOrWhiteSpace(message.Body)) return;
        var selectable = new SelectableTextBlock
        {
            Text = message.Body, FontSize = 15, LineHeight = 21, Foreground = PrimaryBrush,
            TextWrapping = TextWrapping.Wrap
        };
        var close = new Button { Content = "Close" };
        close.Classes.Add("secondary");
        close.Click += (_, _) => CloseSheet();
        ShowSheet("Select text",
            new ScrollViewer { MaxHeight = 360, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = selectable },
            close);
    }

    private void ShowMessageWithdrawal(ConversationEntry chat, MessageEntry message)
    {
        if (!CanChangeMessage(chat, message)) return;
        bool saved = chat.IsSelfConversation;
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => CloseSheet();
        var withdraw = new Button { Content = saved ? "Delete" : "Delete for everyone" };
        withdraw.Classes.Add("danger");
        withdraw.Click += (_, _) =>
        {
            if (!CanChangeMessage(chat, message)) return;
            CloseSheet();
            WithdrawRequested?.Invoke(chat.PeerAccountId!, chat.Id, message.Id);
        };
        ShowSheet(saved ? "Delete saved message?" : "Delete for everyone?", new TextBlock
        {
            Text = saved
                ? "Removes this message from Saved messages on this device."
                : "Ask the other devices to remove this message. Copies they already kept may remain.",
            TextWrapping = TextWrapping.Wrap, Foreground = SecondaryBrush
        }, cancel, withdraw);
    }
}
