using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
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
        !closed && !workspaceBusy && serviceAuthenticated && AccountAvailability.CanSendMessages &&
        localVault is not null && chat.PeerAccountId is not null && message.IsOwn && !message.IsWithdrawn &&
        conversations.Any(c => c.Id == chat.Id && c.Messages.Contains(message));

    private void ShowMessageEdit(ConversationEntry chat, MessageEntry message)
    {
        if (!CanChangeMessage(chat, message) || message.Revision is not { } revision) return;
        var input = new TextBox
        {
            Text = message.EditDraft ?? message.Body, AcceptsReturn = true, MaxLength = AuthenticatedAppEvent.MaxBodyUtf8Bytes,
            TextWrapping = TextWrapping.Wrap, MinHeight = 100, MaxHeight = 260, IsUndoEnabled = false
        };
        input.DetachedFromVisualTree += (_, _) => input.Text = "";
        AutomationProperties.SetName(input, "Edit message text");
        TextInputOptions.SetIsSensitive(input, true);
        TextInputOptions.SetShowSuggestions(input, false);
        var error = new TextBlock { Foreground = WarningText, TextWrapping = TextWrapping.Wrap };
        var body = new StackPanel { Spacing = 8, Children = { input, error } };
        if (message.EditDraftRevision is { } saved && saved != revision)
            body.Children.Insert(0, new TextBlock
            {
                Text = "The message changed after this edit draft was saved. Review the latest message before sending.",
                TextWrapping = TextWrapping.Wrap, Foreground = SecondaryBrush
            });
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => CloseSheet();
        var save = new Button { Content = "Save edit" };
        save.Classes.Add("primary");
        save.Click += (_, _) =>
        {
            if (!CanChangeMessage(chat, message)) return;
            string text = input.Text ?? "";
            try
            {
                localVault!.SaveMessageEditDraft(chat.Id, message.Id, text, revision);
                CloseSheet();
                SendEditRequested?.Invoke(chat.PeerAccountId!, chat.Id, message.Id, text, revision);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                error.Text = "Couldn’t save this edit. Check the text and the latest message version.";
            }
        };
        if (message.EditDraft is not null)
        {
            var discard = new Button { Content = "Discard saved draft" };
            discard.Click += async (_, _) =>
            {
                try
                {
                    localVault!.DiscardMessageEditDraft(chat.Id, message.Id);
                    CloseSheet();
                    await RefreshLocalWorkspaceAsync();
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
                { if (!closed) ShowLocalError("Couldn’t discard the saved edit."); }
            };
            ShowSheet("Edit message", body, cancel, discard, save);
        }
        else ShowSheet("Edit message", body, cancel, save);
        input.Focus();
    }

    private void ShowMessageWithdrawal(ConversationEntry chat, MessageEntry message)
    {
        if (!CanChangeMessage(chat, message)) return;
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => CloseSheet();
        var withdraw = new Button { Content = "Delete for everyone" };
        withdraw.Classes.Add("danger");
        withdraw.Click += (_, _) =>
        {
            if (!CanChangeMessage(chat, message)) return;
            CloseSheet();
            WithdrawRequested?.Invoke(chat.PeerAccountId!, chat.Id, message.Id);
        };
        ShowSheet("Delete for everyone?", new TextBlock
        {
            Text = "Ask the other devices to remove this message. Copies they already kept may remain.",
            TextWrapping = TextWrapping.Wrap, Foreground = SecondaryBrush
        }, cancel, withdraw);
    }
}
