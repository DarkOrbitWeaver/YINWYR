using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Yinwyr.Controls;
using Yinwyr.Core;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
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

    private void BindRootTabSwipe()
    {
        IPointer? pointer = null;
        Point start = default;
        bool captured = false;
        TranslateTransform? drag = null;

        bool CanSwipe() => Compact && !compactDetailOpen && !viewingArchived && !inspectorOpen &&
            !sharedScrim.IsVisible && !sheetScrim.IsVisible;

        void Reset()
        {
            pointer = null;
            captured = false;
            if (drag is not null && ReferenceEquals(listContainer.RenderTransform, drag))
                listContainer.RenderTransform = null;
            drag = null;
        }
        async Task ClearRootDragAsync(TranslateTransform current)
        {
            await Task.Delay(MotionPrefs.Hover(false));
            if (ReferenceEquals(listContainer.RenderTransform, current)) listContainer.RenderTransform = null;
        }

        listScroll.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!CanSwipe() || pointer is not null || e.Pointer.Type != PointerType.Touch) return;
            var point = e.GetPosition(this);
            if (point.X < 24 || point.X > Bounds.Width - 24) return;
            pointer = e.Pointer;
            start = point;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        listScroll.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            var delta = e.GetPosition(this) - start;
            if (!captured)
            {
                if (!CanSwipe() || Math.Abs(delta.Y) > 10 && Math.Abs(delta.Y) >= Math.Abs(delta.X))
                {
                    Reset();
                    return;
                }
                if (Math.Abs(delta.X) < 16 || Math.Abs(delta.X) < 1.5 * Math.Abs(delta.Y)) return;
                if (AdjacentRoute(delta.X) is null) { Reset(); return; }
                captured = true;
                e.Pointer.Capture(listScroll);
                routeMotion?.Cancel();
                if (!reduceMotion && !platformReducedMotion)
                    listContainer.RenderTransform = drag = new TranslateTransform();
            }
            if (drag is not null) drag.X = Math.Clamp(delta.X * 0.5, -140, 140);
            e.Handled = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        listScroll.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            var delta = e.GetPosition(this) - start;
            if (!captured)
            {
                Reset();
                return;
            }
            pointer = null;
            captured = false;
            e.Pointer.Capture(null);
            e.Handled = true;
            if (CanSwipe() && Math.Abs(delta.X) >= 68 && Math.Abs(delta.X) >= 1.4 * Math.Abs(delta.Y) &&
                AdjacentRoute(delta.X) is { } next)
            {
                double direction = delta.X < 0 ? 1 : -1;
                pendingRouteSwipeOffset = direction * Math.Clamp(Bounds.Width * 0.16, 48, 72);
                drag = null;
                Navigate(next);
                return;
            }
            if (drag is not null && !reduceMotion && !platformReducedMotion)
            {
                var current = drag;
                drag = null;
                var duration = MotionPrefs.Hover(false);
                current.Transitions = new Transitions
                {
                    new DoubleTransition { Property = TranslateTransform.XProperty, Duration = duration, Easing = new CubicEaseOut() }
                };
                current.X = 0;
                _ = ClearRootDragAsync(current);
            }
            else Reset();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        listScroll.PointerCaptureLost += (_, e) => { if (e.Pointer.Captured != listScroll && pointer is not null) Reset(); };
        listScroll.DetachedFromVisualTree += (_, _) => Reset();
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
