using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Yinwyr.Controls;
using Yinwyr.Core;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private SwipeDismissal? profileDismissal, mediaDismissal;

    private void BindMediaBarOpenGesture()
    {
        if (!OperatingSystem.IsAndroid()) return;
        IPointer? pointer = null;
        Point start = default;
        bool captured = false, startedOnButton = false, dragging = false;
        double lastY = 0, velocity = 0;
        ulong pressTime = 0, lastTime = 0;
        TranslateTransform? drag = null;
        bool IsSeekSource(Visual source)
        {
            foreach (var ancestor in source.GetSelfAndVisualAncestors())
                if (ancestor is Slider or ScrollBar || ReferenceEquals(ancestor, mediaSeekSurface)) return true;
            return false;
        }
        void ResetDrag()
        {
            var active = pointer;
            pointer = null;
            captured = startedOnButton = dragging = false;
            if (active?.Captured == mediaBar) active.Capture(null);
            if (drag is not null && ReferenceEquals(mediaBar.RenderTransform, drag)) mediaBar.RenderTransform = null;
            drag = null;
        }
        mediaBar.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!mediaBar.IsVisible || pointer is not null || e.Pointer.Type != PointerType.Touch || !e.Pointer.IsPrimary)
                return;
            if (e.Source is Visual source && IsSeekSource(source)) return;
            startedOnButton = e.Source is Visual hit && hit.GetSelfAndVisualAncestors().OfType<Button>().Any();
            pointer = e.Pointer;
            start = e.GetPosition(mediaBar);
            pressTime = lastTime = e.Timestamp;
            lastY = velocity = 0;
            captured = dragging = false;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        mediaBar.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            var delta = e.GetPosition(mediaBar) - start;
            if (!dragging)
            {
                if (delta.Y >= -10) { if (Math.Abs(delta.X) > 10 || delta.Y > 10) ResetDrag(); return; }
                if (Math.Abs(delta.Y) <= Math.Abs(delta.X)) return;
                e.Pointer.Capture(mediaBar);
                if (e.Pointer.Captured != mediaBar) { ResetDrag(); return; }
                captured = dragging = true;
            }
            if (e.Timestamp > lastTime)
            {
                double speed = (delta.Y - lastY) * 1000 / (e.Timestamp - lastTime);
                velocity = lastY == 0 ? speed : velocity * 0.35 + speed * 0.65;
                lastTime = e.Timestamp;
                lastY = delta.Y;
            }
            if (!MotionReduced)
            {
                if (drag is null)
                {
                    drag = new TranslateTransform();
                    mediaBar.RenderTransform = drag;
                }
                drag.Y = Math.Clamp(delta.Y * 0.45, -40, 0);
            }
            e.Handled = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        mediaBar.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            bool wasDragging = dragging, wasButton = startedOnButton;
            var delta = e.GetPosition(mediaBar) - start;
            var activePointer = pointer;
            if (captured)
            {
                captured = false;
                if (activePointer?.Captured == mediaBar) activePointer.Capture(null);
            }
            pointer = null;
            dragging = false;
            if (drag is not null && ReferenceEquals(mediaBar.RenderTransform, drag)) mediaBar.RenderTransform = null;
            drag = null;
            if (wasDragging)
            {
                if (e.Timestamp > lastTime + 90) velocity = 0;
                else if (e.Timestamp > pressTime && e.Timestamp - pressTime <= 220 && delta.Y * velocity >= 0)
                    velocity = delta.Y * 1000 / (e.Timestamp - pressTime);
                e.Handled = true;
                if (delta.Y <= -24 || velocity <= -500) OpenMediaPlayer();
                return;
            }
            if (!wasButton && Math.Abs(delta.Y) < 8 && Math.Abs(delta.X) < 8)
            {
                e.Handled = true;
                OpenMediaPlayer();
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        mediaBar.PointerCaptureLost += (_, e) =>
        {
            if (e.Pointer == pointer && e.Pointer.Captured != mediaBar) ResetDrag();
        };
    }

    private static bool StartsOnInput(PointerPressedEventArgs e) => e.Source is Visual source &&
        source.GetSelfAndVisualAncestors().Any(v => v is TextBox or Slider or ScrollBar or ToggleSwitch);

    internal void BindMediaFullScreenGesture() => mediaDismissal = new SwipeDismissal(mediaPlayerCard, mediaPlayerCard,
        vertical: true, MotionPrefs.Panel(false),
        // The lower controls stay clear of the drag, and a scrolled body scrolls back first.
        e => mediaPlayerOverlay.IsVisible && !fullMediaQueuePanel.IsVisible && !StartsOnInput(e) &&
            e.GetPosition(mediaPlayerCard).Y <= 56 + 14 + Math.Max(fullMediaCover.Bounds.Height, 200) + 110 &&
            (!fullMediaBodyScroll.IsVisible || fullMediaBodyScroll.Offset.Y <= 0.5),
        (distance, speed) => speed > -400 && (distance >= 88 || speed >= 650),
        CloseMediaPlayer, () => MotionReduced);

    internal void BindProfileSwipeDismissal() => profileDismissal = new SwipeDismissal(profileCard, profileCard,
        vertical: false, MotionPrefs.DialogOut(false), e => inspectorOpen && !StartsOnInput(e),
        (distance, speed) => HorizontalSwipePager.ShouldCommitSwipe(distance, 0, speed, Bounds.Width),
        CloseProfile, () => MotionReduced);

    private void BindTouchSheetDismissal(Border handle) => _ = new SwipeDismissal(handle, sheetCard,
        vertical: true, MotionPrefs.DialogOut(false), _ => true,
        (distance, speed) => speed > -400 && (distance >= 54 || speed >= 650),
        CloseSheet, () => MotionReduced);

    private readonly HashSet<string> selectedChats = new(StringComparer.Ordinal);
    private Grid? selectionBar;
    private bool changingChats;

    private void BindChatRowActions(Button row, string chatId)
    {
        bool held = false;
        row.AddHandler(InputElement.PointerPressedEvent, (_, _) => held = false, RoutingStrategies.Tunnel);
        row.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (!held) return;
            held = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        row.SetValue(InputElement.IsHoldingEnabledProperty, true);
        row.Holding += (_, e) =>
        {
            if (e.Handled || e.PointerType != PointerType.Touch || e.HoldingState != HoldingState.Started ||
                sheetScrim.IsVisible || workspaceBusy || changingChats) return;
            e.Handled = true;
            held = true;
            ToggleChatSelection(chatId);
        };
    }

    private void ToggleChatSelection(string id)
    {
        if (changingChats || !conversations.Any(c => c.Id == id && !c.IsSelfConversation)) return;
        if (!selectedChats.Add(id)) selectedChats.Remove(id);
        UpdateChatSelection();
    }

    private void ClearChatSelection()
    {
        if (selectedChats.Count == 0 && selectionBar is null) return;
        selectedChats.Clear();
        UpdateChatSelection();
    }

    private void UpdateChatSelection()
    {
        if (selectionBar?.Parent is Grid previous)
        {
            previous.Children.Remove(selectionBar);
            foreach (var child in previous.Children) child.IsVisible = true;
        }
        selectionBar = null;
        var chats = conversations.Where(c => selectedChats.Contains(c.Id) && !c.IsSelfConversation).ToArray();
        selectedChats.IntersectWith(chats.Select(c => c.Id));
        foreach (var row in RealizedRowButtons(page.Rows))
            if (row.Parent is ContentPresenter { Content: ListRow item })
                row.Classes.Set("active", selectedChats.Contains(item.Id));

        if (chats.Length == 0 || page.Heading.Parent is not Grid header) return;
        foreach (var child in header.Children) child.IsVisible = false;
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto,Auto") };
        selectionBar = bar;
        Grid.SetColumnSpan(bar, 2);
        header.Children.Add(bar);
        void Add(string label, string icon, Action action)
        {
            var button = new Button { Content = Icons.Stroke(icon, 19, PrimaryBrush), Width = 48, Height = 48, Padding = new Thickness(0) };
            button.Classes.Add("icon-btn");
            AutomationProperties.SetName(button, label);
            ToolTip.SetTip(button, label);
            Grid.SetColumn(button, bar.Children.Count);
            button.Click += (_, _) => { if (!changingChats && selectionBar == bar) action(); };
            bar.Children.Add(button);
        }
        Add("Cancel selection", Icons.Close, ClearChatSelection);
        var count = new TextBlock { Text = chats.Length.ToString(), Margin = new Thickness(6, 0, 0, 0), FontSize = 18,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Foreground = PrimaryBrush };
        AutomationProperties.SetName(count, $"{chats.Length} selected");
        Grid.SetColumn(count, 1);
        bar.Children.Add(count);

        async void Apply(Func<ConversationEntry, ConversationEntry> update)
        {
            changingChats = true;
            bar.IsEnabled = false;
            count.Text = "…";
            try
            {
                foreach (var chat in chats)
                {
                    if (closed || !selectedChats.Contains(chat.Id)) break;
                    if (!await ChangeSettingsAsync(chat.Id, update))
                    {
                        if (!closed) ShowLocalError("Some chats couldn't be updated.");
                        break;
                    }
                    selectedChats.Remove(chat.Id);
                }
            }
            finally
            {
                changingChats = false;
                if (!closed) UpdateChatSelection();
            }
        }
        bool pin = !chats.All(c => c.IsPinned);
        bool mute = !chats.All(c => c.IsMuted);
        bool archive = !chats.All(c => c.IsArchived);
        Add(pin ? "Pin" : "Unpin", pin ? Icons.Pin : Icons.Unpin,
            () => Apply(c => c with { IsPinned = pin, IsArchived = false }));
        Add(mute ? "Mute" : "Unmute", mute ? Icons.BellOff : Icons.Bell,
            () => Apply(c => c with { IsMuted = mute }));
        Add(archive ? "Archive" : "Unarchive", archive ? Icons.Archive : Icons.Unarchive,
            () => Apply(c => c with { IsArchived = archive, IsPinned = false }));
        Add("More actions", Icons.More, () =>
        {
            var actions = new List<TouchAction>();
            if (chats.Length == 1)
            {
                var chat = chats[0];
                if (chat.UnreadCount > 0)
                    actions.Add(new("Mark as read", Icons.CheckDouble, () => { ClearChatSelection(); MarkChatRead(chat.Id); }));
                actions.Add(new(chat.IsGroup ? "Group details" : "Contact details", Icons.User,
                    () => { ClearChatSelection(); OpenConversationProfile(chat.Id); }));
            }
            string label = chats.All(c => c.IsGroup) ? "Clear history" : "Delete chats";
            if (chats.Length == 1 && !chats[0].IsGroup) label = "Delete chat";
            actions.Add(new(label, Icons.Trash, () => ConfirmDeleteChats(chats), Destructive: true));
            var body = new StackPanel { Spacing = 2 };
            TouchActionList.AddButtons(body, actions, CloseSheet);
            ShowTouchActions(body);
        });
    }

    private void OpenConversationProfile(string chatId)
    {
        if (selectedConversationId != chatId && ConfirmVoiceNavigation(() => OpenConversationProfile(chatId))) return;
        OpenConversation(chatId, focusComposer: false);
        if (selectedConversationId == chatId) OpenContactDetails();
    }

    private readonly Dictionary<AppRoute, RootPage> inactiveTabs = [];

    private void RetainTab(AppRoute tab, RootPage previous)
    {
        if (closed || !string.IsNullOrEmpty(previous.Search.Text)) return;
        inactiveTabs[tab] = previous;
    }

    private RootPage? neighbor;
    private AppRoute? neighborRoute;
    private readonly TranslateTransform pageOffset = new(), neighborOffset = new();
    private int pageMotion;
    private bool pageSettling, settleAdvances;

    private void ClearPageDrag(RootPage? keep = null)
    {
        pageMotion++;
        pageSettling = false;
        pageOffset.X = 0;
        if (compactTabHost is not null) ApplyCompactTabState(route, null, 0);
        if (neighbor is null) return;
        if (neighbor != keep)
        {
            pages.Children.Remove(neighbor.View);
            if (neighborRoute is { } tab) RetainTab(tab, neighbor);
        }
        neighbor.View.RenderTransform = null;
        neighbor.View.IsHitTestVisible = true;
        neighbor.View.ClearValue(KeyboardNavigation.TabNavigationProperty);
        neighbor.View.ClearValue(AutomationProperties.AccessibilityViewProperty);
        neighbor = null;
        neighborRoute = null;
    }

    private bool CanPage() => selectedChats.Count == 0 && !closed && IsEnabled && this.IsAttachedToVisualTree() && Compact && !compactDetailOpen &&
        !viewingArchived && !inspectorOpen && !sharedScrim.IsVisible && !profileScrim.IsVisible &&
        !sheetScrim.IsVisible && !mediaPlayerOverlay.IsVisible && !callSurface.IsVisible;

    private void SelectTab(AppRoute destination)
    {
        if (!OperatingSystem.IsAndroid() || !CanPage() || MotionReduced || destination == route)
        {
            Navigate(destination);
            return;
        }
        ClearPageDrag();
        ClearTouchMotion(ref touchListMotion);
        ShowNeighbor(destination);
        // Rows are only created inside the visible area, so the incoming page starts one unit in view.
        PositionPages(destination > route ? -1 : 1);
        SettlePages(true, 0);
    }

    private void ShowNeighbor(AppRoute? destination)
    {
        if (destination == neighborRoute) return;
        if (neighbor is not null) pages.Children.Remove(neighbor.View);
        neighborRoute = destination;
        neighbor = null;
        if (destination is not { } next) return;

        var incoming = inactiveTabs.Remove(next, out var cached) ? cached : CreateRootPage(next);
        incoming.AddFriend.IsVisible = next == AppRoute.Friends && CanShowAddFriend;
        incoming.Lock.IsVisible = next == AppRoute.Settings && AppLockEnabled && !railContainer.IsVisible;
        incoming.View.IsHitTestVisible = false;
        KeyboardNavigation.SetTabNavigation(incoming.View, KeyboardNavigationMode.None);
        AutomationProperties.SetAccessibilityView(incoming.View, AccessibilityView.Raw);
        incoming.View.RenderTransform = neighborOffset;
        PopulatePage(incoming, next, "");
        pages.Children.Add(incoming.View);
        if (textScale != 1) UiTextScale.Apply(incoming.View, textScale);
        neighbor = incoming;
    }

    private void PositionPages(double x)
    {
        if (page.View.RenderTransform != pageOffset) page.View.RenderTransform = pageOffset;
        pageOffset.X = x;
        double width = pages.Bounds.Width;
        neighborOffset.X = x + (neighborRoute > route ? width : -width);
        if (compactTabHost is null) return;
        double progress = neighborRoute is not null && width > 0 ? Math.Clamp(Math.Abs(x) / width, 0, 1) : 0;
        ApplyCompactTabState(route, neighborRoute, progress);
    }

    private void SettlePages(bool advance, double velocity)
    {
        double width = pages.Bounds.Width;
        double from = pageOffset.X;
        double to = advance ? (neighborRoute > route ? -width : width) : 0;
        int generation = ++pageMotion;
        settleAdvances = advance;
        void Finish()
        {
            pageSettling = false;
            if (advance && CanPage() && neighborRoute is { } next && neighbor is { } incoming)
                Navigate(next, incoming);
            else ClearPageDrag();
        }

        if (MotionReduced || Math.Abs(to - from) < 1 || TopLevel.GetTopLevel(this) is not { } top)
        {
            Finish();
            return;
        }
        // The page stays touchable so a finger can catch and reverse it.
        pageSettling = true;
        double duration = Math.Clamp(1000 * Math.Abs(to - from) / Math.Max(900, Math.Abs(velocity)), 130, 220);
        TimeSpan? start = null;
        void Frame(TimeSpan now)
        {
            if (generation != pageMotion) return;
            if (!CanPage() || pages.Bounds.Width != width) { ClearPageDrag(); return; }
            start ??= now;
            double t = (now - start.Value).TotalMilliseconds / duration;
            if (t >= 1) { Finish(); return; }
            PositionPages(to + (from - to) * Math.Pow(1 - t, 3));
            top.RequestAnimationFrame(Frame);
        }
        top.RequestAnimationFrame(Frame);
    }

    private SwipeDismissal? chatSwipeBack;
    private bool revealChatList;

    internal void BindChatSwipeBack()
    {
        if (chatSwipeBack is not null) return;
        bool CanLeave() => !closed && Compact && compactDetailOpen && ChatVisible && chatPane.CanSwipeBack &&
            workspaceGrid.IsEffectivelyEnabled && !inspectorOpen && !sheetScrim.IsVisible && !sharedScrim.IsVisible &&
            !workspaceBusy;
        chatSwipeBack = new SwipeDismissal(chatPane, detailContainer, vertical: false, MotionPrefs.DialogOut(false),
            e => CanLeave() && !StartsOnInput(e),
            (distance, speed) => HorizontalSwipePager.ShouldCommitSwipe(distance, 0, speed, Bounds.Width),
            () => { if (CanLeave()) TryBack(fromChatSwipe: true); }, () => MotionReduced,
            visible =>
            {
                revealChatList = visible;
                ProjectLayout();
            }, CanLeave);
    }

    internal void BindRootTabSwipe()
    {
        IPointer? pointer = null;
        Point start = default;
        bool captured = false, caught = false;
        double origin = 0, lastX = 0, velocity = 0;
        ulong pressTime = 0, lastTime = 0;
        int generation = 0;

        void Reset()
        {
            var current = pointer;
            pointer = null;
            captured = caught = false;
            origin = 0;
            if (current?.Captured == pages) current.Capture(null);
        }

        pages.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!CanPage() || captured || e.Pointer.Type != PointerType.Touch || !e.Pointer.IsPrimary) return;
            // A vertical scroll can consume the previous release before it reaches this host.
            Reset();
            var point = e.GetPosition(this);
            if (pageSettling && neighbor is not null)
            {
                // Stop the settle where it is; this finger now owns the page.
                pageMotion++;
                pageSettling = false;
                pointer = e.Pointer;
                start = point;
                origin = pageOffset.X;
                pressTime = lastTime = e.Timestamp;
                lastX = velocity = 0;
                generation = pageMotion;
                caught = true;
                e.Pointer.Capture(pages);
                captured = e.Pointer.Captured == pages;
                e.Handled = true;
                return;
            }
            if (point.X < 24 || point.X > Bounds.Width - 24 ||
                e.Source is Visual source && source.GetSelfAndVisualAncestors().OfType<TextBox>().Any()) return;
            pointer = e.Pointer;
            start = point;
            pressTime = lastTime = e.Timestamp;
            lastX = velocity = 0;
            generation = pageMotion;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        pages.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            var delta = e.GetPosition(this) - start;
            if (!CanPage() || generation != pageMotion)
            {
                Reset();
                ClearPageDrag();
                return;
            }
            if (!captured)
            {
                if (Math.Abs(delta.Y) > 10 && Math.Abs(delta.Y) >= Math.Abs(delta.X)) { Reset(); return; }
                if (Math.Abs(delta.X) < 12 || Math.Abs(delta.X) < 1.5 * Math.Abs(delta.Y)) return;
                e.Pointer.Capture(pages);
                if (e.Pointer.Captured != pages) { Reset(); return; }
                captured = true;
                ClearTouchMotion(ref touchListMotion);
            }
            if (e.Timestamp > lastTime)
            {
                double speed = (delta.X - lastX) * 1000 / (e.Timestamp - lastTime);
                velocity = lastX == 0 ? speed : velocity * 0.35 + speed * 0.65;
                lastTime = e.Timestamp;
                lastX = delta.X;
            }
            if (!MotionReduced)
            {
                double offset = origin + delta.X;
                var destination = AdjacentRoute(offset);
                ShowNeighbor(destination);
                double limit = pages.Bounds.Width;
                PositionPages(destination is null ? Math.Clamp(offset * 0.16, -36, 36) : Math.Clamp(offset, -limit, limit));
            }
            e.Handled = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        pages.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            bool dragged = captured, wasCaught = caught;
            double from = origin;
            Reset();
            if (!dragged || generation != pageMotion) return;
            e.Handled = true;
            if (!CanPage()) { ClearPageDrag(); return; }
            double moved = e.GetPosition(this).X - start.X;
            // A tap on a caught page lets it finish where it was heading.
            if (wasCaught && Math.Abs(moved) < 8) { SettlePages(settleAdvances, 0); return; }
            // A fast flick can arrive as just one coalesced move before release.
            if (e.Timestamp > lastTime + 90) velocity = 0;
            else if (!wasCaught && e.Timestamp > pressTime && e.Timestamp - pressTime <= 180 && moved * velocity >= 0)
                velocity = moved * 1000 / (e.Timestamp - pressTime);
            double x = from + moved;
            double projected = x + Math.Clamp(velocity * 0.12, -150, 150);
            var destination = AdjacentRoute(x);
            bool advance = destination.HasValue && Math.Abs(x) > 18 &&
                Math.Sign(x) * projected > pages.Bounds.Width * 0.32;
            if (advance) ShowNeighbor(destination);
            SettlePages(advance, velocity);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        pages.PointerCaptureLost += (_, e) =>
        {
            if (e.Pointer != pointer || e.Pointer.Captured == pages) return;
            Reset();
            // A lost touch animates the page back instead of snapping it.
            if (neighbor is not null && CanPage()) SettlePages(false, 0);
            else ClearPageDrag();
        };
        pages.AddHandler(ScrollGestureEvent, (_, _) =>
        {
            if (!captured) Reset();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        pages.DetachedFromVisualTree += (_, _) => { Reset(); ClearPageDrag(); };
        pages.SizeChanged += (_, _) => { if (captured || neighbor is not null) { Reset(); ClearPageDrag(); } };
    }

    private AppRoute? AdjacentRoute(double dragX) => (route, dragX < 0) switch
    {
        (AppRoute.Messages, true) => AppRoute.Friends,
        (AppRoute.Friends, false) => AppRoute.Messages,
        (AppRoute.Friends, true) => AppRoute.Settings,
        (AppRoute.Settings, false) => AppRoute.Friends,
        _ => null
    };
}
