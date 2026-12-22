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
    private TranslateTransform? historyPull;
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
        if (historyPageLoading || workspaceBusy || current?.Messages is not { Count: > 0 } messages) return;
        bool older = page == HistoryPage.Older;
        if (older ? !current.HasOlderMessages : !current.HasNewerMessages) return;
        if (messages[older ? 0 : messages.Count - 1].Cursor is not { } cursor) return;
        historyPageLoading = true;
        loadingHistoryPage = page;
        UpdateHistoryIndicators();
        HistoryPageRequested?.Invoke(current.Id, cursor, older);
    }

    private void RequestHistoryNearEdge()
    {
        if (!localWorkspace || current is null || workspaceBusy || historyPageLoading || restorePending ||
            HistoryPageRequested is null || historyScroll.Viewport.Height <= 0 || historyScroll.Extent.Height <= 0)
            return;
        // Start the next page early enough that a fast Android fling reaches real
        // history instead of a blank strip at the top.
        double threshold = Math.Max(240, historyScroll.Viewport.Height * 1.15);
        if (historyScroll.Offset.Y <= threshold)
        {
            if (current.HasOlderMessages) RequestHistoryPage(HistoryPage.Older);
            return;
        }
        double remaining = historyScroll.Extent.Height - historyScroll.Viewport.Height - historyScroll.Offset.Y;
        if (remaining <= threshold && current.HasNewerMessages)
            RequestHistoryPage(HistoryPage.Newer);
    }

    internal void CompleteHistoryPage(string chatId)
    {
        if (current?.Id != chatId) return;
        historyPageLoading = false;
        loadingHistoryPage = null;
        UpdateHistoryIndicators();
        // A short page can leave the viewport near the same edge, so check once more
        // after the restored anchor has settled.
        Dispatcher.UIThread.Post(RequestHistoryNearEdge, DispatcherPriority.Background);
    }

    internal void FailHistoryPage(string chatId)
    {
        if (current?.Id != chatId) return;
        historyPageLoading = false;
        loadingHistoryPage = null;
        UpdateHistoryIndicators();
    }

    private void ResetHistoryPaging()
    {
        historyPageLoading = false;
        loadingHistoryPage = null;
        historyPull = null;
        timelineHost.RenderTransform = null;
        UpdateHistoryIndicators();
    }

    private void UpdateHistoryIndicators()
    {
        olderHistoryIndicator.IsVisible = historyPageLoading && loadingHistoryPage == HistoryPage.Older;
        newerHistoryIndicator.IsVisible = historyPageLoading && loadingHistoryPage == HistoryPage.Newer;
    }

    private static Border CreateHistoryIndicator(string label)
    {
        var bar = new ProgressBar { IsIndeterminate = true, Width = 34, MinWidth = 0, Height = 2,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        var text = new TextBlock { Text = label, FontSize = 11.5, Foreground = Palette.Secondary,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { bar, text } };
        return new Border
        {
            IsVisible = false, IsHitTestVisible = false, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Background = Palette.Panel, BorderBrush = Palette.Divider, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999), Padding = new Thickness(10, 4), Child = row
        };
    }

    private void BindHistoryOverscroll()
    {
        IPointer? pointer = null;
        Point start = default;
        bool pulling = false;

        void SpringBack(TranslateTransform transform)
        {
            if (!ReferenceEquals(timelineHost.RenderTransform, transform)) return;
            if (TopLevel.GetTopLevel(this) is not { } top)
            {
                timelineHost.RenderTransform = null;
                return;
            }
            double from = transform.Y;
            TimeSpan duration = MotionPrefs.DialogOut(false);
            TimeSpan? started = null;
            void Frame(TimeSpan now)
            {
                if (!ReferenceEquals(timelineHost.RenderTransform, transform)) return;
                started ??= now;
                double t = Math.Clamp((now - started.Value) / duration, 0, 1);
                // Cubic ease-out from where the finger let go to rest. Inverting this
                // curve snaps the timeline to the top first and then replays the pull.
                transform.Y = from * Math.Pow(1 - t, 3);
                if (t < 1) { top.RequestAnimationFrame(Frame); return; }
                timelineHost.RenderTransform = null;
            }
            top.RequestAnimationFrame(Frame);
        }

        void ReleasePull()
        {
            pulling = false;
            pointer = null;
            var transform = historyPull;
            historyPull = null;
            if (transform is null) return;
            if (reducedMotion) timelineHost.RenderTransform = null;
            else SpringBack(transform);
        }

        historyScroll.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (pulling || e.Pointer.Type != PointerType.Touch || historyScroll.Offset.Y > 0.5 ||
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
