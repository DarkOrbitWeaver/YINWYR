using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace Yinwyr.Controls;

// UI-only gesture contract. No audio device, timer, file, network or send is opened.
internal enum VoiceGestureState { Idle, Held, Locked }
internal enum VoiceGestureAction { None, Begin, Lock, Finish, Cancel }

internal sealed class VoiceGesture
{
    internal VoiceGestureState State { get; private set; }

    internal VoiceGestureAction Begin()
    {
        if (State != VoiceGestureState.Idle) return VoiceGestureAction.None;
        State = VoiceGestureState.Held;
        return VoiceGestureAction.Begin;
    }

    internal VoiceGestureAction Move(Vector delta)
    {
        if (State != VoiceGestureState.Held) return VoiceGestureAction.None;
        if (delta.X <= -64 && -delta.X >= Math.Abs(delta.Y) * 1.2)
            return Cancel();
        if (delta.Y <= -64 && -delta.Y >= Math.Abs(delta.X) * 1.2)
        {
            State = VoiceGestureState.Locked;
            return VoiceGestureAction.Lock;
        }
        return VoiceGestureAction.None;
    }

    internal VoiceGestureAction Release() => State == VoiceGestureState.Held ? Finish() : VoiceGestureAction.None;

    internal VoiceGestureAction Finish()
    {
        if (State == VoiceGestureState.Idle) return VoiceGestureAction.None;
        State = VoiceGestureState.Idle;
        return VoiceGestureAction.Finish;
    }

    internal VoiceGestureAction Cancel()
    {
        if (State == VoiceGestureState.Idle) return VoiceGestureAction.None;
        State = VoiceGestureState.Idle;
        return VoiceGestureAction.Cancel;
    }
}

internal sealed class VoiceComposerPreview
{
    private readonly VoiceGesture gesture = new();
    private readonly TextBlock hint;
    private readonly Button finish;
    private readonly Button cancel;
    private IPointer? pointer;
    private Point origin;
    private TopLevel? pointerRoot;
    private readonly IBrush light = new SolidColorBrush(Color.Parse("#F5F5F5"));

    internal Button Trigger { get; }
    internal Border Panel { get; }
    internal VoiceGestureState State => gesture.State;

    internal VoiceComposerPreview()
    {
        Trigger = new Button
        {
            Content = Icons.Stroke(Icons.Mic, 21, light), MinWidth = 44, MinHeight = 44,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            IsVisible = false, Padding = new Thickness(0)
        };
        Trigger.Classes.Add("icon-btn");
        AutomationProperties.SetName(Trigger, "Voice message gesture preview");
        ToolTip.SetTip(Trigger, "Voice message preview");

        hint = new TextBlock { Foreground = light, TextWrapping = TextWrapping.Wrap,
            FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        cancel = new Button { Content = "Cancel", MinHeight = 44 };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => Cancel();
        finish = new Button { Content = "Finish", MinHeight = 44, IsVisible = false };
        finish.Classes.Add("primary");
        finish.Click += (_, _) => Apply(gesture.Finish());
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        row.Children.Add(hint);
        Grid.SetColumn(cancel, 1);
        Grid.SetColumn(finish, 2);
        row.Children.Add(cancel);
        row.Children.Add(finish);
        Panel = new Border
        {
            IsVisible = false, Padding = new Thickness(12, 6), CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 0, 0, 6), Background = new SolidColorBrush(Color.Parse("#1C1C1C")),
            Child = row
        };

        Trigger.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (pointer is not null || gesture.State != VoiceGestureState.Idle ||
                (e.Pointer.Type == PointerType.Mouse && !e.GetCurrentPoint(Trigger).Properties.IsLeftButtonPressed)) return;
            pointerRoot = TopLevel.GetTopLevel(Trigger);
            origin = e.GetPosition(pointerRoot);
            pointer = e.Pointer;
            e.Pointer.Capture(Trigger);
            Apply(gesture.Begin());
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        Trigger.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (e.Pointer != pointer) return;
            Apply(gesture.Move(e.GetPosition(pointerRoot) - origin));
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        Trigger.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (e.Pointer != pointer) return;
            Apply(gesture.Release());
            ReleasePointer();
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        Trigger.PointerCaptureLost += (_, e) =>
        {
            if (e.Pointer != pointer || e.Pointer.Captured == Trigger) return;
            pointer = null;
            pointerRoot = null;
            Cancel();
        };
        Trigger.DetachedFromVisualTree += (_, _) => Cancel();
        Trigger.Click += (_, _) =>
        {
            // Keyboard/assistive activation uses the hands-free preview directly.
            if (gesture.State != VoiceGestureState.Idle) return;
            Apply(gesture.Begin());
            Apply(gesture.Move(new Vector(0, -64)));
        };
    }

    internal void Cancel()
    {
        Apply(gesture.Cancel());
        ReleasePointer();
    }

    private void ReleasePointer()
    {
        var captured = pointer;
        pointer = null;
        pointerRoot = null;
        if (captured?.Captured == Trigger) captured.Capture(null);
    }

    private void Apply(VoiceGestureAction action)
    {
        if (action == VoiceGestureAction.None) return;
        Panel.IsVisible = gesture.State != VoiceGestureState.Idle;
        finish.IsVisible = gesture.State == VoiceGestureState.Locked;
        hint.Text = gesture.State switch
        {
            VoiceGestureState.Held => "Preview · Slide up to lock\nSlide left to cancel",
            VoiceGestureState.Locked => "Preview · Hands-free",
            _ => ""
        };
        if (gesture.State == VoiceGestureState.Idle) ReleasePointer();
    }
}
