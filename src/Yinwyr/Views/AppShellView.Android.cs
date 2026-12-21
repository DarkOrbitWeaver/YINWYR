using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Yinwyr.Controls;
using Yinwyr.Core;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private int profileSwipeMotion;

    private void BindProfileSwipeDismissal()
    {
        if (!OperatingSystem.IsAndroid()) return;
        IPointer? pointer = null;
        Point start = default;
        TranslateTransform? drag = null;
        bool captured = false;
        void FinishDrag(TranslateTransform activeDrag, bool dismiss)
        {
            int generation = ++profileSwipeMotion;
            if (MotionReduced || TopLevel.GetTopLevel(this) is not { } top)
            {
                if (ReferenceEquals(profileCard.RenderTransform, activeDrag)) profileCard.RenderTransform = null;
                if (dismiss) CloseProfile();
                return;
            }
            double from = activeDrag.X;
            double target = dismiss ? Math.Max(Bounds.Width, 360) : 0;
            TimeSpan duration = MotionPrefs.DialogOut(false);
            TimeSpan? started = null;
            void Frame(TimeSpan now)
            {
                if (generation != profileSwipeMotion || !inspectorOpen ||
                    !ReferenceEquals(profileCard.RenderTransform, activeDrag)) return;
                started ??= now;
                double t = Math.Clamp((now - started.Value).TotalMilliseconds /
                    Math.Max(1, duration.TotalMilliseconds), 0, 1);
                double eased = 1 - Math.Pow(1 - t, 3);
                activeDrag.X = from + (target - from) * eased;
                if (t < 1)
                {
                    top.RequestAnimationFrame(Frame);
                    return;
                }
                profileCard.RenderTransform = null;
                if (dismiss) CloseProfile();
            }
            top.RequestAnimationFrame(Frame);
        }
        profileCard.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!inspectorOpen || pointer is not null || e.Pointer.Type != PointerType.Touch || !e.Pointer.IsPrimary)
                return;
            var point = e.GetPosition(this);
            if (point.X > 36) return;
            if (e.Source is Visual source && source.GetSelfAndVisualAncestors().OfType<Button>().Any()) return;
            profileSwipeMotion++;
            if (drag is not null && ReferenceEquals(profileCard.RenderTransform, drag))
                profileCard.RenderTransform = null;
            drag = null;
            pointer = e.Pointer;
            start = point;
            captured = false;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        profileCard.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            var delta = e.GetPosition(this) - start;
            if (drag is null)
            {
                if (delta.X < 6 || delta.X < Math.Abs(delta.Y)) return;
                profileCard.RenderTransform = drag = new TranslateTransform();
                e.Pointer.Capture(profileCard);
                captured = true;
            }
            if (!MotionReduced) drag.X = delta.X;
            e.Handled = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        profileCard.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            bool dragged = drag is not null;
            var delta = e.GetPosition(this) - start;
            var activePointer = pointer;
            var activeDrag = drag;
            pointer = null;
            drag = null;
            if (captured)
            {
                captured = false;
                activePointer?.Capture(null);
            }
            if (!dragged || activeDrag is null) return;
            e.Handled = true;
            FinishDrag(activeDrag, delta.X >= 72 && delta.X >= Math.Abs(delta.Y));
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        profileCard.PointerCaptureLost += (_, e) =>
        {
            if (pointer != e.Pointer) return;
            var activeDrag = drag;
            pointer = null;
            captured = false;
            drag = null;
            if (activeDrag is not null) FinishDrag(activeDrag, dismiss: false);
        };
    }

    private void BindTouchSheetDismissal(Border handle)
    {
        IPointer? pointer = null;
        Point start = default;
        TranslateTransform? drag = null;
        void Reset()
        {
            pointer = null;
            if (drag is not null && ReferenceEquals(sheetCard.RenderTransform, drag))
                sheetCard.RenderTransform = null;
            drag = null;
        }
        handle.PointerPressed += (_, e) =>
        {
            if (e.Pointer.Type != PointerType.Touch || pointer is not null) return;
            pointer = e.Pointer;
            start = e.GetPosition(this);
            pointer.Capture(handle);
            e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            if (e.Pointer != pointer) return;
            var delta = e.GetPosition(this) - start;
            if (delta.Y < 6 || delta.Y < Math.Abs(delta.X) || reduceMotion || platformReducedMotion) return;
            if (drag is null)
            {
                sheetMotion?.Cancel();
                sheetCard.RenderTransform = drag = new TranslateTransform();
            }
            drag.Y = delta.Y;
        };
        handle.PointerReleased += (_, e) =>
        {
            if (e.Pointer != pointer) return;
            var delta = e.GetPosition(this) - start;
            Reset();
            e.Pointer.Capture(null);
            e.Handled = true;
            if (delta.Y >= 54 && delta.Y >= Math.Abs(delta.X)) CloseSheet();
        };
        handle.PointerCaptureLost += (_, _) => Reset();
        handle.DetachedFromVisualTree += (_, _) => Reset();
    }

    private void BindChatRowActions(Button row, string chatId)
    {
        row.SetValue(InputElement.IsHoldingEnabledProperty, true);
        row.Holding += (_, e) =>
        {
            if (e.Handled || e.PointerType != PointerType.Touch || e.HoldingState != HoldingState.Started ||
                sheetScrim.IsVisible || workspaceBusy || conversations.Find(chat => chat.Id == chatId) is not { } chat)
                return;
            e.Handled = true;
            bool StillPresent() => !closed && !workspaceBusy && conversations.Any(chat => chat.Id == chatId);
            List<TouchAction> actions =
            [
                new(chat.IsPinned ? "Unpin chat" : "Pin chat", chat.IsPinned ? Icons.Unpin : Icons.Pin,
                    () => TogglePin(chatId), StillPresent),
                new(chat.IsMuted ? "Unmute notifications" : "Mute notifications", chat.IsMuted ? Icons.Bell : Icons.BellOff,
                    () => ToggleMute(chatId), StillPresent),
                new(chat.IsArchived ? "Unarchive chat" : "Archive chat", chat.IsArchived ? Icons.Unarchive : Icons.Archive,
                    () => ToggleArchive(chatId), StillPresent),
                new("Contact details", Icons.User, () => OpenConversationProfile(chatId), StillPresent),
                new("Delete chat", Icons.Trash, () => ConfirmDeleteChat(chat), StillPresent, Destructive: true)
            ];
            if (chat.UnreadCount > 0)
                actions.Insert(2, new("Mark as read", Icons.CheckDouble, () => MarkChatRead(chatId), StillPresent));
            var body = new StackPanel { Spacing = 2 };
            TouchActionList.AddButtons(body, actions, CloseSheet);
            ShowTouchActions(body);
        };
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
        if (closed || previous.Rows.Children.Count > 64 || !string.IsNullOrEmpty(previous.Search.Text)) return;
        inactiveTabs[tab] = previous;
    }

    private RootPage? neighbor;
    private AppRoute? neighborRoute;
    private readonly TranslateTransform pageOffset = new(), neighborOffset = new();
    private int pageMotion;

    private void ClearPageDrag(RootPage? keep = null)
    {
        pageMotion++;
        pageOffset.X = 0;
        pages.IsHitTestVisible = true;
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

    private bool CanPage() => !closed && IsEnabled && this.IsAttachedToVisualTree() && Compact && !compactDetailOpen &&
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
        PositionPages(0);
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
        void Finish()
        {
            if (advance && CanPage() && neighborRoute is { } next && neighbor is { } incoming)
                Navigate(next, incoming);
            else ClearPageDrag();
        }

        if (MotionReduced || Math.Abs(to - from) < 1 || TopLevel.GetTopLevel(this) is not { } top)
        {
            Finish();
            return;
        }
        pages.IsHitTestVisible = false;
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

    internal void BindRootTabSwipe()
    {
        IPointer? pointer = null;
        Point start = default;
        bool captured = false;
        double lastX = 0, velocity = 0;
        ulong pressTime = 0, lastTime = 0;
        int generation = 0;

        void Reset()
        {
            var current = pointer;
            pointer = null;
            captured = false;
            if (current?.Captured == pages) current.Capture(null);
        }

        pages.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!CanPage() || captured || e.Pointer.Type != PointerType.Touch || !e.Pointer.IsPrimary) return;
            // A vertical scroll can consume the previous release before it reaches this host.
            Reset();
            var point = e.GetPosition(this);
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
                var destination = AdjacentRoute(delta.X);
                ShowNeighbor(destination);
                double limit = pages.Bounds.Width;
                PositionPages(destination is null ? Math.Clamp(delta.X * 0.16, -36, 36) : Math.Clamp(delta.X, -limit, limit));
            }
            e.Handled = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        pages.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            bool dragged = captured;
            Reset();
            if (!dragged || generation != pageMotion) return;
            e.Handled = true;
            if (!CanPage()) { ClearPageDrag(); return; }
            double x = e.GetPosition(this).X - start.X;
            // A fast flick can arrive as just one coalesced move before release.
            if (e.Timestamp > lastTime + 90) velocity = 0;
            else if (e.Timestamp > pressTime && e.Timestamp - pressTime <= 180 && x * velocity >= 0)
                velocity = x * 1000 / (e.Timestamp - pressTime);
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
            ClearPageDrag();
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
