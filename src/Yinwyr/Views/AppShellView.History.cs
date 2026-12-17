using Yinwyr.Core;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private readonly Dictionary<string, MessageCursor> historyAnchors = new(StringComparer.Ordinal);
    private CancellationTokenSource? historySearchCancellation;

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
        conversations[index] = conversations[index] with
        {
            Messages = window.Messages, HasOlderMessages = window.HasOlder, HasNewerMessages = window.HasNewer
        };
        if (window.HasNewer || window.HasOlder && window.Messages.Count < 150)
            historyAnchors[chatId] = window.Messages[0].Cursor!;
        else historyAnchors.Remove(chatId);
        return true;
    }

    private void RestoreHistoryWindow(string chatId)
    {
        if (localVault is not { } vault) return;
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
