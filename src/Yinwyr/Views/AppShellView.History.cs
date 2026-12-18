using Avalonia.Controls;
using Avalonia.Threading;
using Yinwyr.Core;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private readonly Dictionary<string, MessageCursor> historyAnchors = new(StringComparer.Ordinal);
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
        if (window.HasNewer || window.HasOlder && window.Messages.Count < 150)
            historyAnchors[chatId] = window.Messages[0].Cursor!;
        else historyAnchors.Remove(chatId);
        return true;
    }

    private void RestoreHistoryWindow(string chatId, MessageCursor? firstUnread = null)
    {
        if (localVault is not { } vault) return;
        if (firstUnread is not null)
        {
            var unread = vault.ReadConversationWindow(chatId, firstUnread, before: false, inclusive: true);
            if (unread is not null && ApplyHistoryWindow(chatId, unread)) return;
        }
        if (!historyAnchors.TryGetValue(chatId, out var anchor))
        {
            var latest = vault.ReadConversationWindow(chatId, null);
            if (latest is not null) ApplyHistoryWindow(chatId, latest);
            return;
        }
        var window = vault.ReadConversationWindow(chatId, anchor, before: false, inclusive: true);
        if (window is null || !ApplyHistoryWindow(chatId, window)) historyAnchors.Remove(chatId);
    }

    private void ShowHistoryPage(string chatId, MessageCursor cursor, bool older)
    {
        if (closed || workspaceBusy || selectedConversationId != chatId || localVault is not { } vault) return;
        try
        {
            var window = vault.ReadConversationWindow(chatId, cursor, before: older);
            if (window is null || !ApplyHistoryWindow(chatId, window)) return;
            var chat = conversations.First(c => c.Id == chatId);
            chatPane.LoadConversation(chat, drafts.GetValueOrDefault(chatId, ""), null, Compact);
            chatPane.RevealMessage(window.Messages[older ? window.Messages.Count - 1 : 0].Id);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        { ShowLocalError("Couldn’t load this part of the conversation."); }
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
