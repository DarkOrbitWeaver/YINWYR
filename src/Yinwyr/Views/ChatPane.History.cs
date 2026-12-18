using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Yinwyr.Core;

namespace Yinwyr.Views;

internal sealed partial class ChatPane
{
    private enum HistoryPage { Older, Newer }
    private const double MaxHistoryPull = 76;

    internal event Action<string, MessageCursor, bool>? HistoryPageRequested;
    private bool historyPageLoading;
    private HistoryPage? loadingHistoryPage;
    private Button? olderPageButton;
    private Button? newerPageButton;
    private TranslateTransform? historyPull;
    internal event Action<string, string>? HistorySearchRequested;
    internal event Action<string, MessageCursor>? SearchTargetRequested;

    private MessageSearchResults? historySearch;
    private int historyMatchIndex = -1;
    private bool historySearchFailed;
    private bool HasHistorySearch => localWorkspace && HistorySearchRequested is not null && searchTerm.Length > 0;
    private MessageCursor? ActiveHistoryMatch => historySearch is { } result && historyMatchIndex >= 0 && historyMatchIndex < result.Matches.Count
        ? result.Matches[historyMatchIndex] : null;

    private void RequestHistoryPage(HistoryPage page, bool automatic = false)
    {
        if (historyPageLoading || workspaceBusy || current?.Messages is not { Count: > 0 } messages) return;
        bool older = page == HistoryPage.Older;
        if (older ? !current.HasOlderMessages : !current.HasNewerMessages) return;
        if (messages[older ? 0 : messages.Count - 1].Cursor is not { } cursor) return;
        historyPageLoading = true;
        loadingHistoryPage = page;
        UpdateHistoryPageButtons();
        HistoryPageRequested?.Invoke(current.Id, cursor, older);
    }

    private void RequestHistoryNearEdge()
    {
        if (!localWorkspace || current is null || workspaceBusy || historyPageLoading || restorePending ||
            HistoryPageRequested is null || historyScroll.Viewport.Height <= 0 || historyScroll.Extent.Height <= 0)
            return;
        double threshold = Math.Max(160, historyScroll.Viewport.Height * 0.72);
        if (historyScroll.Offset.Y <= threshold)
        {
            if (current.HasOlderMessages) RequestHistoryPage(HistoryPage.Older, automatic: true);
            return;
        }
        double remaining = historyScroll.Extent.Height - historyScroll.Viewport.Height - historyScroll.Offset.Y;
        if (remaining <= threshold && current.HasNewerMessages)
            RequestHistoryPage(HistoryPage.Newer, automatic: true);
    }

    internal void CompleteHistoryPage(string chatId)
    {
        if (current?.Id != chatId) return;
        historyPageLoading = false;
        loadingHistoryPage = null;
        UpdateHistoryPageButtons();
        // A short page can leave the viewport near the same edge, so check once more
        // after the restored anchor has settled.
        Dispatcher.UIThread.Post(RequestHistoryNearEdge, DispatcherPriority.Background);
    }

    internal void FailHistoryPage(string chatId)
    {
        if (current?.Id != chatId) return;
        historyPageLoading = false;
        loadingHistoryPage = null;
        UpdateHistoryPageButtons();
    }

    private void ResetHistoryPaging()
    {
        historyPageLoading = false;
        loadingHistoryPage = null;
        olderPageButton = null;
        newerPageButton = null;
        historyPull = null;
        timelineHost.RenderTransform = null;
    }

    private void ApplyHistoryPageButton(Button button, HistoryPage page)
    {
        bool loading = historyPageLoading && loadingHistoryPage == page;
        button.Content = page == HistoryPage.Older
            ? (loading ? "Loading earlier messages..." : "Load earlier messages")
            : (loading ? "Loading newer messages..." : "Load newer messages");
        button.IsEnabled = !loading;
    }

    private void UpdateHistoryPageButtons()
    {
        if (olderPageButton is not null) ApplyHistoryPageButton(olderPageButton, HistoryPage.Older);
        if (newerPageButton is not null) ApplyHistoryPageButton(newerPageButton, HistoryPage.Newer);
    }

    private void BindHistoryOverscroll()
    {
        IPointer? pointer = null;
        Point start = default;
        bool pulling = false;

        async Task SpringBackAsync(TranslateTransform transform)
        {
            if (!ReferenceEquals(timelineHost.RenderTransform, transform)) return;
            transform.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = TranslateTransform.YProperty,
                    Duration = MotionPrefs.DialogOut(false),
                    Easing = new Avalonia.Animation.Easings.CubicEaseOut()
                }
            };
            // A transition needs a frame with the starting value before the target
            // is applied. Same approach as ViewMotion.
            await Task.Delay(16);
            if (!ReferenceEquals(timelineHost.RenderTransform, transform)) return;
            transform.Y = 0;
            await Task.Delay(MotionPrefs.DialogOut(false));
            if (ReferenceEquals(timelineHost.RenderTransform, transform)) timelineHost.RenderTransform = null;
        }

        void ReleasePull()
        {
            pulling = false;
            pointer = null;
            var transform = historyPull;
            historyPull = null;
            if (transform is null) return;
            if (reducedMotion) timelineHost.RenderTransform = null;
            else _ = SpringBackAsync(transform);
        }

        historyScroll.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (pointer is not null || e.Pointer.Type != PointerType.Touch || historyScroll.Offset.Y > 0.5 ||
                workspaceBusy || restorePending || historyPageLoading || selectedMessages.Count > 0 ||
                reactionPicker is { IsOpen: true } || reactionDetails is { IsOpen: true }) return;
            pointer = e.Pointer;
            start = e.GetPosition(historyScroll);
            pulling = false;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        historyScroll.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            if (!pulling)
            {
                if (historyScroll.Offset.Y > 0.5) { pointer = null; return; }
                var delta = e.GetPosition(historyScroll) - start;
                if (Math.Abs(delta.Y) < 10) return;
                if (delta.Y <= 0 || Math.Abs(delta.X) > Math.Abs(delta.Y)) { pointer = null; return; }
                pulling = true;
                e.Pointer.Capture(historyScroll);
                if (reducedMotion) { e.Handled = true; return; }
                historyPull = new TranslateTransform();
                timelineHost.RenderTransform = historyPull;
            }
            var offset = Math.Max(0, e.GetPosition(historyScroll).Y - start.Y);
            // Resist near the limit so the pull feels like a soft stop.
            double pull = MaxHistoryPull * (1 - 1 / (1 + offset / 180));
            if (historyPull is not null) historyPull.Y = pull;
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        historyScroll.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            bool wasPulling = pulling;
            if (wasPulling) e.Pointer.Capture(null);
            ReleasePull();
            if (wasPulling) e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        historyScroll.PointerCaptureLost += (_, e) =>
        {
            if (pulling && !ReferenceEquals(e.Pointer.Captured, historyScroll)) ReleasePull();
        };
        historyScroll.DetachedFromVisualTree += (_, _) => ReleasePull();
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
