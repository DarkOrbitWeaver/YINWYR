using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal sealed partial class ChatPane
{
    private Border? touchActionTarget;
    private readonly ConditionalWeakTable<Border, IReadOnlyList<TouchAction>> bubbleTouchActions = new();
    internal event Action<Control>? TouchActionsRequested;
    internal event Action? TouchActionsClosed;

    internal void ClearTouchActionTarget()
    {
        var target = touchActionTarget;
        touchActionTarget = null;
        if (target is not null) target.DetachedFromVisualTree -= OnTouchActionTargetDetached;
        if (target?.Tag is MessageEntry message) ApplyMatch(target, message);
    }

    private void OnTouchActionTargetDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not Border target || !ReferenceEquals(touchActionTarget, target)) return;

        // A revised message can replace its view during a timeline update.
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(touchActionTarget, target)) TouchActionsClosed?.Invoke();
        });
    }

    private List<TouchAction> BuildConversationActions(ConversationEntry chat)
    {
        bool StillCurrent() => chat.Id == current?.Id && !workspaceBusy;
        var wallpaper = new TouchAction("Chat wallpaper", Icons.Image, () => ChatWallpaperRequested?.Invoke(chat.Id), StillCurrent);
        if (chat.IsSelfConversation) return [wallpaper];
        var actions = new List<TouchAction>
        {
            new(chat.IsPinned ? "Unpin chat" : "Pin chat", chat.IsPinned ? Icons.Unpin : Icons.Pin,
                () => PinToggled?.Invoke(chat), StillCurrent),
            new(chat.IsMuted ? "Unmute notifications" : "Mute notifications", chat.IsMuted ? Icons.Bell : Icons.BellOff,
                () => MuteToggled?.Invoke(chat), StillCurrent),
            new(chat.IsArchived ? "Unarchive chat" : "Archive chat", chat.IsArchived ? Icons.Unarchive : Icons.Archive,
                () => ArchiveToggled?.Invoke(chat), StillCurrent)
        };
        if (AccountAvailability.CanInviteContacts && IsMessagingEnabled() && !chat.IsArchived && !chat.IsGroup &&
            chat.Trust is FriendTrustState.Verified or FriendTrustState.Pinned)
            actions.Add(new("Your devices in this chat", Icons.Devices, () => ManageMembershipRequested?.Invoke(chat), StillCurrent));
        if (CanChangeWallpaper) actions.Add(wallpaper);
        actions.Add(new("Delete chat", Icons.Trash, () => DeleteChatRequested?.Invoke(chat), StillCurrent, Destructive: true));
        return actions;
    }

    internal void BindTouchMessageActions(Border bubble, MessageEntry message, IReadOnlyList<TouchAction> actions)
    {
        bubbleTouchActions.AddOrUpdate(bubble, actions);
        AttachTouchActionSurface(bubble, bubble, message, actions);
    }

    // Bind press feedback and long-press sheet across the full horizontal row so
    // users do not need to hit a small bubble on touch screens.
    internal void AttachRowTouchHold(Grid row, Border bubble, MessageEntry message)
    {
        if (!bubbleTouchActions.TryGetValue(bubble, out var actions)) return;
        AttachTouchActionSurface(row, bubble, message, actions);
        row.AddHandler(InputElement.TappedEvent, (_, e) =>
        {
            if (selectedMessages.Count == 0 || workspaceBusy || e.Handled) return;
            if (e.Source is Visual source && IsNestedMessageControl(source, row)) return;
            e.Handled = true;
            ToggleMessageSelection(message);
        }, RoutingStrategies.Bubble, true);
    }

    private void AttachTouchActionSurface(Control surface, Border bubble, MessageEntry message, IReadOnlyList<TouchAction> actions)
    {
        IPointer? pressed = null;
        Point pressAt = default;
        var pressOverlay = (bubble as MessageBubble)?.PressOverlay;
        IDisposable? pendingPress = null;
        void OnScroll(object? sender, ScrollGestureEventArgs e) => ClearPress();
        // Audio cards give immediate button press feedback. Their hold action sheet does
        // not need a second translucent press veil over the whole bubble.
        bool showPressOverlay = message.Attachment?.Kind != AttachmentKind.Audio;
        void ClearPress(IPointer? pointer = null)
        {
            if (pressed is null || (pointer is not null && pointer != pressed)) return;
            historyScroll.RemoveHandler(InputElement.ScrollGestureEvent, OnScroll);
            pendingPress?.Dispose();
            pendingPress = null;
            pressed = null;
            if (pressOverlay is not null) pressOverlay.IsVisible = false;
        }

        surface.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (pressed is not null || e.Pointer.Type != PointerType.Touch || workspaceBusy ||
                e.Source is Visual source && IsNestedMessageControl(source, surface)) return;
            pressed = e.Pointer;
            pressAt = e.GetPosition(this);
            historyScroll.AddHandler(InputElement.ScrollGestureEvent, OnScroll,
                RoutingStrategies.Bubble, handledEventsToo: true);
            // Give the scroll recognizer time to claim a drag before highlighting the message.
            pendingPress = DispatcherTimer.RunOnce(() =>
            {
                pendingPress = null;
                if (pressed is not null && pressOverlay is not null && showPressOverlay) pressOverlay.IsVisible = true;
            }, TimeSpan.FromMilliseconds(100));
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        surface.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (pressed != e.Pointer) return;
            Vector movement = e.GetPosition(this) - pressAt;
            if (movement.Length > 8) ClearPress(e.Pointer);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        surface.AddHandler(InputElement.PointerReleasedEvent, (_, e) => ClearPress(e.Pointer),
            RoutingStrategies.Tunnel, handledEventsToo: true);
        surface.PointerCaptureLost += (_, e) => ClearPress(e.Pointer);
        surface.PointerExited += (_, e) => ClearPress(e.Pointer);
        surface.DetachedFromVisualTree += (_, _) => ClearPress();

        surface.SetValue(InputElement.IsHoldingEnabledProperty, true);
        surface.Holding += (_, e) =>
        {
            if (e.PointerType == PointerType.Touch) ClearPress();
            if (e.Handled || e.PointerType != PointerType.Touch || e.HoldingState != HoldingState.Started ||
                workspaceBusy || selectedMessages.Count != 0 || !IsCurrentMessage(message) ||
                e.Source is Visual source && IsNestedMessageControl(source, surface))
                return;
            e.Handled = true;
            ShowTouchMessageActions(bubble, message, actions);
        };
    }

    // A media tile is one large tap target; holding anywhere on it still opens the message sheet.
    private static bool IsNestedMessageControl(Visual source, Control boundary)
    {
        if (source is Button own && !own.Classes.Contains("attachment-body")) return true;
        foreach (var ancestor in source.GetVisualAncestors())
        {
            if (ReferenceEquals(ancestor, boundary)) return false;
            if (ancestor is Button button && !button.Classes.Contains("attachment-body")) return true;
        }
        return false;
    }
    private void ShowTouchMessageActions(Border bubble, MessageEntry message, IReadOnlyList<TouchAction> actions)
    {
        ClearTouchActionTarget();
        touchActionTarget = bubble;
        bubble.DetachedFromVisualTree += OnTouchActionTargetDetached;
        ApplyMatch(bubble, message);
        var body = new StackPanel { Spacing = 2 };
        if (CanReact(message))
        {
            // Keep the quick reactions in a compact centered pill. A stretched grid spread
            // the six buttons across the whole sheet with empty gaps between them.
            var reactions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            foreach (var (glyph, name) in QuickReactions)
            {
                bool own = glyph == message.OwnReaction;
                var choice = new Button
                {
                    Content = new TextBlock { Text = glyph, FontFamily = MediaPicker.EmojiFont, FontSize = 27 },
                    Width = 44, Height = 44, MinWidth = 44, MinHeight = 44, Padding = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center
                };
                choice.Classes.Add("picker-category");
                choice.Classes.Add("touch-emoji");
                choice.Classes.Set("active", own);
                AutomationProperties.SetName(choice, own ? $"Remove {name} reaction" : name);
                choice.Click += (_, _) =>
                {
                    TouchActionsClosed?.Invoke();
                    if (CanReact(message) && current is { } chat)
                        ReactionRequested?.Invoke(chat, message.Id, own ? "" : glyph);
                };
                reactions.Children.Add(choice);
            }
            var more = IconActionButton(Icons.Plus, "More reactions", 18);
            more.Width = 44;
            more.Height = 44;
            more.MinWidth = 44;
            more.MinHeight = 44;
            more.HorizontalAlignment = HorizontalAlignment.Center;
            more.VerticalAlignment = VerticalAlignment.Center;
            more.HorizontalContentAlignment = HorizontalAlignment.Center;
            more.VerticalContentAlignment = VerticalAlignment.Center;
            more.Click += (_, _) =>
            {
                TouchActionsClosed?.Invoke();
                OpenReactionPicker(bubble, message, fullCatalog: true);
            };
            reactions.Children.Add(more);
            body.Children.Add(new Border
            {
                Background = Palette.Outgoing,
                CornerRadius = new CornerRadius(22),
                Padding = new Thickness(4),
                Margin = new Thickness(0, 0, 0, 8),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = reactions
            });
        }

        bool StillCurrent() => !workspaceBusy && selectedMessages.Count == 0 && IsCurrentMessage(message);
        var messageActions = actions.Select(action => action with
        {
            Available = () => StillCurrent() && action.Available?.Invoke() != false
        }).ToArray();
        TouchActionList.AddMessageButtons(body, messageActions, StillCurrent, () => TouchActionsClosed?.Invoke());
        TouchActionsRequested?.Invoke(body);
    }
}
