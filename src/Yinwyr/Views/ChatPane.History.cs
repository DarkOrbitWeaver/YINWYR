using Yinwyr.Core;

namespace Yinwyr.Views;

internal sealed partial class ChatPane
{
    private enum HistoryPage { Older, Newer }

    internal event Action<string, MessageCursor, bool>? HistoryPageRequested;
    internal event Action<string, string>? HistorySearchRequested;
    internal event Action<string, MessageCursor>? SearchTargetRequested;

    private MessageSearchResults? historySearch;
    private int historyMatchIndex = -1;
    private bool historySearchFailed;
    private bool HasHistorySearch => localWorkspace && HistorySearchRequested is not null && searchTerm.Length > 0;
    private MessageCursor? ActiveHistoryMatch => historySearch is { } result && historyMatchIndex >= 0 && historyMatchIndex < result.Matches.Count
        ? result.Matches[historyMatchIndex] : null;

    private void RequestHistoryPage(HistoryPage page)
    {
        if (workspaceBusy || current?.Messages is not { Count: > 0 } messages) return;
        bool older = page == HistoryPage.Older;
        if (messages[older ? 0 : messages.Count - 1].Cursor is { } cursor)
            HistoryPageRequested?.Invoke(current.Id, cursor, older);
    }

    private void RequestHistorySearch()
    {
        historySearch = null;
        historyMatchIndex = -1;
        historySearchFailed = false;
        if (localWorkspace && current is { } chat) HistorySearchRequested?.Invoke(chat.Id, searchTerm);
    }

    private void ResetHistorySearch()
    {
        historySearch = null;
        historyMatchIndex = -1;
        historySearchFailed = false;
        if (current is { } chat) HistorySearchRequested?.Invoke(chat.Id, "");
    }

    internal void SetHistorySearchResults(string chatId, string term, MessageSearchResults? result)
    {
        if (current?.Id != chatId || searchTerm != term || !searchBar.IsVisible) return;
        historySearch = result;
        historySearchFailed = result is null;
        historyMatchIndex = (result?.Matches.Count ?? 0) - 1;
        HighlightActiveMatch();
        UpdateHistorySearchCount();
    }

    private void StepHistoryMatch(int delta)
    {
        if (historySearch is not { Matches.Count: > 0 } result) return;
        historyMatchIndex = (historyMatchIndex + delta + result.Matches.Count) % result.Matches.Count;
        HighlightActiveMatch();
        UpdateHistorySearchCount();
    }

    private void UpdateHistorySearchCount()
    {
        searchCountText.Text = historySearchFailed ? "Search unavailable" : historySearch is null ? "Searching…" :
            historySearch.Matches.Count == 0 ? "No matches" :
            $"{historyMatchIndex + 1} of {historySearch.Matches.Count}{(historySearch.Truncated ? "+" : "")}";
    }
}
