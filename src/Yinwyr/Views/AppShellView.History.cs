using Avalonia.Controls;
using Avalonia.Threading;
using Yinwyr.Core;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private const int MaxHistoryCacheEntries = 6;
    private CancellationTokenSource? historySearchCancellation;
    private CancellationTokenSource? historyOpenCancellation;
    private sealed record HistoryCacheEntry(MessageWindow Window, MessageEntry Latest, long Revision, long MutationStamp);
    private readonly Dictionary<string, HistoryCacheEntry> historyCache = new(StringComparer.Ordinal);
    private bool readCheckQueued;
    // Counts window replacements, so a page read against a window that is gone is dropped.
    private int historyWindowGeneration;
    private readonly HashSet<string> readInCurrentWindow = new(StringComparer.Ordinal);

    internal void ClearHistoryCache()
    {
        CancelHistoryOpen();
        historyCache.Clear();
        chatPane.ClearMediaLibraryPreviews();
        chatPane.ClearBubbleThumbnails();
        Dispatcher.UIThread.Post(() => chatPane.ClearBubbleThumbnails(), DispatcherPriority.Background);
    }

    private void CancelHistoryOpen()
    {
        var active = historyOpenCancellation;
        historyOpenCancellation = null;
        active?.Cancel();
    }

    private static bool CacheMatchesLatest(HistoryCacheEntry cached, IReadOnlyList<MessageEntry> summary)
    {
        if (cached.Window.Messages.Count == 0 || summary.Count == 0) return false;
        var latest = summary[^1];
        var cachedLatest = cached.Latest;
        return cachedLatest.Id == latest.Id && cachedLatest.Body == latest.Body &&
            cachedLatest.Timestamp == latest.Timestamp && cachedLatest.IsEdited == latest.IsEdited &&
            cachedLatest.IsWithdrawn == latest.IsWithdrawn && cachedLatest.Delivery == latest.Delivery &&
            cachedLatest.OwnReaction == latest.OwnReaction && cachedLatest.Attachment == latest.Attachment &&
            (cachedLatest.Reactions ?? []).SequenceEqual(latest.Reactions ?? [], StringComparer.Ordinal);
    }

    private void StoreHistoryCache(string chatId, MessageWindow window, MessageEntry latest, long revision, long mutationStamp)
    {
        if (window.Messages.Count == 0) return;
        historyCache[chatId] = new HistoryCacheEntry(window, latest, revision, mutationStamp);
        while (historyCache.Count > MaxHistoryCacheEntries)
        {
            string? oldest = historyCache.Keys.FirstOrDefault(key => key != chatId);
            if (oldest is null) break;
            historyCache.Remove(oldest);
        }
    }

    private MessageWindow? WindowAroundAnchor(ConversationEntry conversation, string? anchorId)
    {
        int anchorIndex = -1;
        if (anchorId is not null)
        {
            for (int i = 0; i < conversation.Messages.Count; i++)
            {
                if (conversation.Messages[i].Id != anchorId) continue;
                anchorIndex = i;
                break;
            }
            if (anchorIndex < 0) return null;
        }
        if (anchorIndex >= 32)
        {
            int start = Math.Max(0, anchorIndex - 75);
            int count = Math.Min(150, conversation.Messages.Count - start);
            var slice = conversation.Messages.Skip(start).Take(count).ToArray();
            bool hasOlder = start > 0 || conversation.HasOlderMessages;
            bool hasNewer = start + count < conversation.Messages.Count || conversation.HasNewerMessages;
            return new MessageWindow(slice, hasOlder, hasNewer);
        }
        if (anchorId is not null) return null;
        int latestStart = Math.Max(0, conversation.Messages.Count - 150);
        var latest = conversation.Messages.Skip(latestStart).ToArray();
        return new MessageWindow(latest, latestStart > 0 || conversation.HasOlderMessages,
            conversation.HasNewerMessages);
    }

    private static MessageWindow? ReadHistoryWindow(EncryptedVault vault, string chatId, MessageCursor? firstUnread,
        ChatPane.HistoryPosition? savedPosition)
    {
        // Fill the viewport first. Scrolling loads the remaining history.
        const int openingRows = 48;
        MessageWindow? window = null;
        if (firstUnread is not null)
        {
            window = vault.ReadConversationWindow(chatId, firstUnread, before: false, inclusive: true, limit: openingRows);
        }
        else if (savedPosition?.MessageId is { } anchorId &&
            vault.ReadMessageCursor(chatId, anchorId) is { } anchorCursor)
        {
            // Load a page on each side of the saved reading anchor so returning to a
            // chat restores the message and its surrounding context.
            var before = vault.ReadConversationWindow(chatId, anchorCursor, before: true, inclusive: true, limit: 76);
            var after = vault.ReadConversationWindow(chatId, anchorCursor, before: false, inclusive: false, limit: 74);
            if (before is not null)
                window = MergeWindows(before, after ?? new MessageWindow([], false, false));
        }
        if (window is null) window = vault.ReadConversationWindow(chatId, null, limit: openingRows);
        return window;
    }

    private async Task LoadOpenedConversationAsync(EncryptedVault vault, string chatId, bool readFirstUnread,
        ChatPane.HistoryPosition? savedPosition, CancellationTokenSource cancellation, HistoryCacheEntry? cached)
    {
        var token = cancellation.Token;
#if YINWYR_PERFORMANCE_TRACE
        long started = PerformanceTrace.Timestamp();
#endif
        try
        {
            var loaded = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                long stamp = vault.MutationStamp;
                long revisionBefore = vault.ReadHistoryRevision(chatId, token);
                if (cached is not null && cached.Revision == revisionBefore)
                {
                    long revisionAfterCache = vault.ReadHistoryRevision(chatId, token);
                    if (revisionBefore == revisionAfterCache)
                        return (firstUnread: (MessageCursor?)null, window: (MessageWindow?)cached.Window,
                            revisionBefore, MutationStamp: stamp == vault.MutationStamp && (stamp & 1) == 0 ? stamp : -1);
                    revisionBefore = revisionAfterCache;
                }
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    var firstUnread = readFirstUnread ? vault.ReadFirstUnreadMessage(chatId) : null;
                    token.ThrowIfCancellationRequested();
                    var window = ReadHistoryWindow(vault, chatId, firstUnread, savedPosition);
                    long revisionAfter = vault.ReadHistoryRevision(chatId, token);
                    if (revisionBefore == revisionAfter)
                        return (firstUnread, window, revisionBefore,
                            MutationStamp: stamp == vault.MutationStamp && (stamp & 1) == 0 ? stamp : -1);
                    revisionBefore = revisionAfter;
                    stamp = vault.MutationStamp;
                }
                throw new InvalidOperationException("Conversation changed while loading.");
            }, token);
            if (token.IsCancellationRequested || closed || !ReferenceEquals(localVault, vault) ||
                selectedConversationId != chatId || route != AppRoute.Messages) return;
            if (loaded.window is not { Messages.Count: > 0 } window) return;
            int index = conversations.FindIndex(conversation => conversation.Id == chatId);
            if (index < 0) return;
            var latest = cached?.Latest ?? conversations[index].Messages.LastOrDefault();
            conversations[index] = conversations[index] with
            {
                Messages = window.Messages,
                HasOlderMessages = window.HasOlder,
                HasNewerMessages = window.HasNewer
            };
            if (latest is null || window.Messages.Any(message => message.Id == latest.Id))
                StoreHistoryCache(chatId, window, latest ?? window.Messages[^1], loaded.revisionBefore, loaded.MutationStamp);
            readInCurrentWindow.Clear();
            historyWindowGeneration++;
            ChatPane.HistoryPosition? position = savedPosition;
            if (loaded.firstUnread is { } firstUnread)
                position = new ChatPane.HistoryPosition(firstUnread.EventId, 32, false, default);
            if (position is { MessageId: { } savedId } && !window.Messages.Any(message => message.Id == savedId))
                position = null;
            chatPane.LoadConversation(conversations[index], drafts.GetValueOrDefault(chatId, ""), position, Compact);
            QueueVisibleRead();
#if YINWYR_PERFORMANCE_TRACE
            PerformanceTrace.Record("chat-page-ready-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()),
                window.Messages.Count);
            if (TopLevel.GetTopLevel(this) is { } top)
                top.RequestAnimationFrame(_ => PerformanceTrace.Record("chat-page-frame-request-us",
                    PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp())));
#endif
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            if (!token.IsCancellationRequested && !closed && selectedConversationId == chatId)
                ShowLocalError("Couldn't load this conversation. Try opening it again.");
        }
        finally
        {
            if (ReferenceEquals(historyOpenCancellation, cancellation)) historyOpenCancellation = null;
            cancellation.Dispose();
        }
    }

    // Replaces a historical window with the newest page and follows its end.
    private void LoadLatestMessages(string chatId)
    {
        if (localVault is not { } vault || selectedConversationId != chatId) return;
        CancelHistoryOpen();
        scrolls.Remove(chatId);
        var cancellation = new CancellationTokenSource();
        historyOpenCancellation = cancellation;
        _ = LoadOpenedConversationAsync(vault, chatId, readFirstUnread: false, savedPosition: null, cancellation, cached: null);
    }

    private void QueueVisibleRead()
    {
        if (closed || readCheckQueued || localVault is null || !ChatVisible) return;
        readCheckQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            readCheckQueued = false;
            if (closed || route != AppRoute.Messages || !ChatVisible || SheetVisible || inspectorOpen ||
                sharedScrim.IsVisible || TopLevel.GetTopLevel(this) is not { } top ||
                top is Window { IsActive: false } || RealizedRowButtons(page.Rows).Any(row => row.ContextMenu?.IsOpen == true) ||
                conversations.Find(chat => chat.Id == selectedConversationId) is not { UnreadCount: > 0 } selected)
                return;

            var unread = selected.Messages.Where(message => message.IsUnread && !readInCurrentWindow.Contains(message.Id)).Select(message => message.Id)
                .ToHashSet(StringComparer.Ordinal);
            var visible = chatPane.VisibleUnreadMessages(unread);
            if (visible.Count > 0) MarkChatRead(selected.Id, visible);
        }, DispatcherPriority.Background);
    }

    private async void MarkChatRead(string chatId, IReadOnlyList<string>? visible = null)
    {
        int index = conversations.FindIndex(chat => chat.Id == chatId);
        if (closed || index < 0 || localVault is not { } vault) return;
        int remaining = 0;
        try
        {
            if (visible is null) await Task.Run(() => vault.MarkConversationRead(chatId));
            else remaining = await Task.Run(() => vault.MarkVisibleMessagesRead(chatId, visible));
        }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (visible is null) ShowLocalError("Couldn't mark this chat as read.");
            else System.Diagnostics.Trace.TraceWarning("Couldn't update local unread state.");
            return;
        }
        if (closed || !ReferenceEquals(localVault, vault)) return;
        OwnerSyncQueued?.Invoke();
        index = conversations.FindIndex(chat => chat.Id == chatId);
        if (index < 0) return;
        if (visible is not null) readInCurrentWindow.UnionWith(visible);
        // Keep the displayed message objects and entry divider stable while the badge changes.
        var chat = conversations[index];
        conversations[index] = chat with { UnreadCount = remaining };
        chatPane.SetUnreadBelow(chatId, remaining);
        RefreshList();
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
        historyWindowGeneration++;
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


    private async void LoadHistoryPage(string chatId, MessageCursor cursor, bool older)
    {
        if (closed || workspaceBusy || selectedConversationId != chatId || localVault is not { } vault) return;
        int index = conversations.FindIndex(c => c.Id == chatId);
        if (index < 0) return;
        int generation = historyWindowGeneration;
        try
        {
            var page = await Task.Run(() => vault.ReadConversationWindow(chatId, cursor, before: older));
            if (closed || !ReferenceEquals(localVault, vault) || selectedConversationId != chatId)
            {
                chatPane.FailHistoryPage(chatId);
                return;
            }
            if (page is null)
            {
                chatPane.FailHistoryPage(chatId);
                ShowLocalError("Couldn't load this part of the conversation.");
                return;
            }
            if (workspaceBusy || generation != historyWindowGeneration)
            {
                chatPane.FailHistoryPage(chatId);
                return;
            }
            index = conversations.FindIndex(c => c.Id == chatId);
            if (index < 0) { chatPane.FailHistoryPage(chatId); return; }
            var existing = conversations[index];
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
            // The list may have kept scrolling during the read, so take its position only now.
            var position = chatPane.CaptureHistoryPosition(pinShortWindowToTop: older);
            chatPane.LoadConversation(conversations[index], drafts.GetValueOrDefault(chatId, ""), position, Compact);
            chatPane.CompleteHistoryPage(chatId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            chatPane.FailHistoryPage(chatId);
            if (!closed && selectedConversationId == chatId)
                ShowLocalError("Couldn't load this part of the conversation.");
        }
    }

    private async void ShowHistoryTarget(string chatId, MessageCursor cursor)
    {
        if (closed || selectedConversationId != chatId || localVault is not { } vault) return;
        CancelHistoryOpen();
        var cancellation = new CancellationTokenSource();
        historyOpenCancellation = cancellation;
        try
        {
            var window = await Task.Run(() => vault.ReadConversationWindow(chatId, cursor, before: true, inclusive: true),
                cancellation.Token);
            if (cancellation.IsCancellationRequested || closed || !ReferenceEquals(localVault, vault) ||
                selectedConversationId != chatId || route != AppRoute.Messages) return;
            if (window is null || !window.Messages.Any(m => m.Id == cursor.EventId) || !ApplyHistoryWindow(chatId, window))
            { ShowLocalError("This message is no longer available."); return; }
            var chat = conversations.First(c => c.Id == chatId);
            chatPane.LoadConversation(chat, drafts.GetValueOrDefault(chatId, ""), null, Compact);
            chatPane.RevealMessage(cursor.EventId);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!cancellation.IsCancellationRequested && !closed && selectedConversationId == chatId)
                ShowLocalError("Couldn't load this message.");
        }
        finally
        {
            if (ReferenceEquals(historyOpenCancellation, cancellation)) historyOpenCancellation = null;
            cancellation.Dispose();
        }
    }
}
