using Avalonia.Controls;
using Avalonia.Threading;
using Yinwyr.Core;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private CancellationTokenSource? historySearchCancellation;
    private bool readCheckQueued;
    private readonly HashSet<string> readInCurrentWindow = new(StringComparer.Ordinal);

    private void QueueVisibleRead()
    {
        if (closed || readCheckQueued || localVault is null || !ChatVisible) return;
        readCheckQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            readCheckQueued = false;
            if (closed || route != AppRoute.Messages || !ChatVisible || SheetVisible || inspectorOpen ||
                sharedScrim.IsVisible || TopLevel.GetTopLevel(this) is not { } top ||
                top is Window { IsActive: false } || visibleRowButtons.Any(row => row.RowButton.ContextMenu?.IsOpen == true) ||
                conversations.Find(chat => chat.Id == selectedConversationId) is not { UnreadCount: > 0 } selected)
                return;

            var unread = selected.Messages.Where(message => message.IsUnread && !readInCurrentWindow.Contains(message.Id)).Select(message => message.Id)
                .ToHashSet(StringComparer.Ordinal);
            var visible = chatPane.VisibleUnreadMessages(unread);
            if (visible.Count > 0) MarkChatRead(selected.Id, visible);
        }, DispatcherPriority.Background);
    }

    private void MarkChatRead(string chatId, IReadOnlyList<string>? visible = null)
    {
        int index = conversations.FindIndex(chat => chat.Id == chatId);
        if (closed || index < 0) return;
        var chat = conversations[index];
        int remaining = 0;
        try
        {
            if (localVault is { } vault)
            {
                if (visible is null) vault.MarkConversationRead(chatId);
                else remaining = vault.MarkVisibleMessagesRead(chatId, visible);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (visible is null) ShowLocalError("Couldn’t mark this chat as read.");
            else System.Diagnostics.Trace.TraceWarning("Couldn’t update local unread state.");
            return;
        }

        if (visible is not null) readInCurrentWindow.UnionWith(visible);
        // Keep the displayed message objects and entry divider stable while the badge changes.
        conversations[index] = chat with { UnreadCount = remaining };
        string? focusedChat = visibleRowButtons.Find(row => row.RowButton.IsFocused).Id;
        RefreshList();
        if (focusedChat is not null) visibleRowButtons.Find(row => row.Id == focusedChat).RowButton?.Focus();
    }

    private void CancelHistorySearch()
    {
        var previous = historySearchCancellation;
        historySearchCancellation = null;
        previous?.Cancel();
    }

    private void StartHistorySearch(string chatId, string term)
    {
        CancelHistorySearch();
        if (closed || term.Length == 0 || localVault is not { } vault) return;
        var cancellation = new CancellationTokenSource();
        historySearchCancellation = cancellation;
        _ = SearchHistoryAsync(vault, chatId, term, cancellation);
    }

    private async Task SearchHistoryAsync(EncryptedVault vault, string chatId, string term, CancellationTokenSource cancellation)
    {
        try
        {
            var token = cancellation.Token;
            await Task.Delay(250, token);
            var result = await Task.Run(() => vault.SearchConversation(chatId, term, token), token);
            if (!closed && ReferenceEquals(historySearchCancellation, cancellation) && ReferenceEquals(localVault, vault))
                chatPane.SetHistorySearchResults(chatId, term, result);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!closed && ReferenceEquals(historySearchCancellation, cancellation))
                chatPane.SetHistorySearchResults(chatId, term, null);
        }
        finally
        {
            if (ReferenceEquals(historySearchCancellation, cancellation)) historySearchCancellation = null;
            cancellation.Dispose();
        }
    }

    private bool ApplyHistoryWindow(string chatId, MessageWindow window)
    {
        int index = conversations.FindIndex(c => c.Id == chatId);
        if (index < 0 || window.Messages.Count == 0) return false;
        readInCurrentWindow.Clear();
        conversations[index] = conversations[index] with
        {
            Messages = window.Messages, HasOlderMessages = window.HasOlder, HasNewerMessages = window.HasNewer
        };
        return true;
    }

    private static MessageWindow MergeWindows(MessageWindow older, MessageWindow newer)
    {
        var known = older.Messages.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var messages = older.Messages.Concat(newer.Messages.Where(m => known.Add(m.Id))).ToArray();
        return new MessageWindow(messages, older.HasOlder, newer.HasNewer);
    }

    private void RestoreHistoryWindow(string chatId, MessageCursor? firstUnread = null)
    {
        if (localVault is not { } vault) return;
        MessageWindow? window = null;
        if (firstUnread is not null)
        {
            window = vault.ReadConversationWindow(chatId, firstUnread, before: false, inclusive: true);
        }
        else if (scrolls.TryGetValue(chatId, out var saved) && saved.MessageId is { } anchorId &&
            vault.ReadMessageCursor(chatId, anchorId) is { } anchorCursor)
        {
            // Load a page on each side of the saved reading anchor so returning to a
            // chat restores the message and its surrounding context.
            var before = vault.ReadConversationWindow(chatId, anchorCursor, before: true, inclusive: true, limit: 76);
            var after = vault.ReadConversationWindow(chatId, anchorCursor, before: false, inclusive: false, limit: 74);
            if (before is not null)
                window = MergeWindows(before, after ?? new MessageWindow([], false, false));
        }
        if (window is null) window = vault.ReadConversationWindow(chatId, null);
        if (window is not null && window.Messages.Count > 0) ApplyHistoryWindow(chatId, window);
    }

    private void LoadHistoryPage(string chatId, MessageCursor cursor, bool older)
    {
        if (closed || workspaceBusy || selectedConversationId != chatId || localVault is not { } vault) return;
        int index = conversations.FindIndex(c => c.Id == chatId);
        if (index < 0) return;
        var existing = conversations[index];
        var position = chatPane.CaptureHistoryPosition();
        try
        {
            var page = vault.ReadConversationWindow(chatId, cursor, before: older);
            if (page is null)
            {
                chatPane.FailHistoryPage(chatId);
                ShowLocalError("Couldn't load this part of the conversation.");
                return;
            }
            var messages = existing.Messages.ToList();
            var known = messages.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            if (older) messages.InsertRange(0, page.Messages.Where(m => known.Add(m.Id)));
            else messages.AddRange(page.Messages.Where(m => known.Add(m.Id)));
            conversations[index] = existing with
            {
                Messages = messages,
                HasOlderMessages = older ? page.HasOlder : existing.HasOlderMessages,
                HasNewerMessages = older ? existing.HasNewerMessages : page.HasNewer
            };
            chatPane.LoadConversation(conversations[index], drafts.GetValueOrDefault(chatId, ""), position, Compact);
            chatPane.CompleteHistoryPage(chatId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            chatPane.FailHistoryPage(chatId);
            ShowLocalError("Couldn't load this part of the conversation.");
        }
    }
    private void ShowHistoryTarget(string chatId, MessageCursor cursor)
    {
        if (closed || selectedConversationId != chatId || localVault is not { } vault) return;
        try
        {
            var window = vault.ReadConversationWindow(chatId, cursor, before: true, inclusive: true);
            if (window is null || !window.Messages.Any(m => m.Id == cursor.EventId) || !ApplyHistoryWindow(chatId, window))
            { ShowLocalError("This message is no longer available."); return; }
            var chat = conversations.First(c => c.Id == chatId);
            chatPane.LoadConversation(chat, drafts.GetValueOrDefault(chatId, ""), null, Compact);
            chatPane.RevealMessage(cursor.EventId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        { ShowLocalError("Couldn’t load this message."); }
    }
}
