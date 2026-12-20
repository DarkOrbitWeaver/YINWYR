using Avalonia;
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
        AppRoute startRoute = default;
        bool captured = false;
        TranslateTransform? drag = null;
        double startOffset = 0;

        bool CanSwipe() => !closed && IsEnabled && this.IsAttachedToVisualTree() && Compact && !compactDetailOpen &&
            !viewingArchived && !savedMessagesOpen && !inspectorOpen && !sharedScrim.IsVisible &&
            !sheetScrim.IsVisible && !mediaPlayerOverlay.IsVisible && !callSurface.IsVisible;

        double DragOffset(double deltaX)
        {
            double limit = Math.Clamp(Bounds.Width * 0.24, 64, 104);
            double distance = Math.Abs(deltaX);
            if (distance > limit)
            {
                double extra = distance - limit;
                distance = limit + limit * extra / (limit + extra) * 0.35;
            }
            return Math.Clamp(startOffset + Math.CopySign(distance, deltaX), -144, 144);
        }

        void Reset()
        {
            var currentPointer = pointer;
            pointer = null;
            captured = false;
            if (drag is not null && OwnsListNavigation(drag)) ClearTouchMotion(ref touchListMotion);
            drag = null;
            if (currentPointer is not null && currentPointer.Captured == listScroll) currentPointer.Capture(null);
        }

        void Settle()
        {
            if (drag is not { } current) return;
            drag = null;
            if (!OwnsListNavigation(current)) return;
            if (MotionReduced || closed || !this.IsAttachedToVisualTree()) ClearTouchMotion(ref touchListMotion);
            else SettleTouchMotion(current, MotionPrefs.Hover(false));
        }

        listScroll.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!CanSwipe() || pointer is not null || e.Pointer.Type != PointerType.Touch) return;
            var point = e.GetPosition(this);
            if (point.X < 24 || point.X > Bounds.Width - 24) return;
            pointer = e.Pointer;
            start = point;
            startRoute = route;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        listScroll.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            var delta = e.GetPosition(this) - start;
            if (!CanSwipe() || route != startRoute || drag is not null && !OwnsListNavigation(drag))
            {
                Reset();
                return;
            }
            if (!captured)
            {
                if (Math.Abs(delta.Y) > 10 && Math.Abs(delta.Y) >= Math.Abs(delta.X))
                {
                    Reset();
                    return;
                }
                if (Math.Abs(delta.X) < 12 || Math.Abs(delta.X) < 1.5 * Math.Abs(delta.Y)) return;
                if (AdjacentRoute(delta.X) is null) { Reset(); return; }
                captured = true;
                e.Pointer.Capture(listScroll);
                if (pointer != e.Pointer || e.Pointer.Captured != listScroll) { Reset(); return; }
                drag = BeginListNavigationDrag(out startOffset);
            }
            if (drag is not null) drag.X = AdjacentRoute(delta.X) is null ? 0 : DragOffset(delta.X);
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
            if (CanSwipe() && route == startRoute && (drag is null || OwnsListNavigation(drag)) &&
                Math.Abs(delta.X) >= 68 && Math.Abs(delta.X) >= 1.4 * Math.Abs(delta.Y) &&
                AdjacentRoute(delta.X) is { } next)
            {
                double offset = drag?.X ?? DragOffset(delta.X);
                // The replacement enters from the side opposite the drag.
                pendingRouteSwipeOffset = (delta.X < 0 ? 1 : -1) * Math.Abs(offset);
                drag = null;
                Navigate(next);
                return;
            }
            Settle();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        listScroll.PointerCaptureLost += (_, e) =>
        {
            if (e.Pointer != pointer || e.Pointer.Captured == listScroll) return;
            Settle();
            Reset();
        };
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
