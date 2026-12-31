using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Yinwyr.Core;
using Yinwyr.Core.Calls;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Yinwyr.Controls;
using Yinwyr.Views;

namespace Yinwyr.Product.Tests;

internal static partial class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.SequenceEqual(new[] { "--preview" }))
        {
            App.ConfigureDesktop = (window, _) => window.Opened += (_, _) => OpenPreview(window);
            return BuildApp().StartWithClassicDesktopLifetime([]);
        }
        string? captureDirectory = null;
        string? focus = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--focus")
            {
                if (i + 1 >= args.Length) throw new ArgumentException("--focus needs a test name.");
                focus = args[++i];
            }
            else captureDirectory = Path.GetFullPath(args[i]);
        }
        App.ConfigureDesktop = (window, _) => window.Opened += async (_, _) =>
        {
            window.Title = "YINWYR — Product tests";
            int exitCode = 0;
            try
            {
                if (focus == "groups") await ExerciseGroupAndPresenceViewsAsync(window, captureDirectory);
                else { await ExerciseAsync(window, captureDirectory, focus); if (focus is null) await ExerciseGroupAndPresenceViewsAsync(window, captureDirectory); }
                Console.WriteLine(focus is null ? "Product interaction checks passed." : $"Product check '{focus}' passed.");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                exitCode = 1;
            }
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
                lifetime.Shutdown(exitCode);
        };
        return BuildApp().StartWithClassicDesktopLifetime([]);
    }

    private static AppBuilder BuildApp()
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect();
        if (OperatingSystem.IsWindows())
            builder.With(new Win32PlatformOptions { OverlayPopups = true });
        else if (OperatingSystem.IsLinux())
            builder.With(new X11PlatformOptions { OverlayPopups = true });
        return builder;
    }

    private static void OpenPreview(MainWindow window)
    {
        window.Title = "YINWYR — Layout preview (sample data)";
        var shell = PreviewWorkspace.Create();
        window.SetView(shell);
        shell.SelectConversation("mira");
    }

    private static async Task ExerciseViewerTextFollowsItemAsync(MainWindow window)
    {
        static DecodedAttachmentImage Frame() => new(4, 4, new byte[4 * 4 * 4]);
        var loads = new Queue<TaskCompletionSource<DecodedAttachmentImage?>>([new(), new()]);
        var (failing, working) = (loads.ElementAt(0), loads.ElementAt(1));
        using var viewer = new AttachmentImageView(
            [new AttachmentGalleryItem("a", "first.png", "First caption"),
             new AttachmentGalleryItem("b", "second.png", "Second caption")],
            0, (index, _) => index == 0 ? Task.FromResult<DecodedAttachmentImage?>(Frame()) : loads.Dequeue().Task);
        window.SetView(viewer);
        await SettleAsync(window);
        bool Shows(string text) => viewer.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.IsEffectivelyVisible && t.Text == text);
        void Click(string name) => viewer.GetVisualDescendants().OfType<Button>()
            .First(b => AutomationProperties.GetName(b) == name)
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(Shows("first.png") && Shows("First caption"), "The viewer names the visible photo.");
        Click("Next item");
        await SettleAsync(window);
        Require(!Shows("first.png") && !Shows("First caption") && !Shows("second.png") && !Shows("Second caption"),
            "While the next photo loads, the viewer shows neither photo's name or caption.");
        failing.SetException(new IOException("fixture"));
        await SettleAsync(window);
        Require(Shows("first.png") && Shows("First caption") && Shows("1 of 2"),
            "A failed load keeps the visible photo and its own text.");
        Click("Retry item");
        working.SetResult(Frame());
        await SettleAsync(window);
        Require(Shows("second.png") && Shows("Second caption") && Shows("2 of 2"), "The loaded photo shows its own name and caption.");
    }

    private static async Task ExercisePagerCatchAsync(MainWindow window)
    {
        var current = new Avalonia.Media.TranslateTransform();
        var peekOffset = new Avalonia.Media.TranslateTransform();
        var peek = new Border { IsVisible = false, IsHitTestVisible = false, RenderTransform = peekOffset };
        var page = new Border { Background = Avalonia.Media.Brushes.Gray, RenderTransform = current };
        var host = new Grid { Background = Avalonia.Media.Brushes.Transparent, Children = { peek, page } };
        int commits = 0;
        var pager = new HorizontalSwipePager(host, peek, current, peekOffset, 1, 3, () => true, null,
            _ => new Border(), _ => commits++, reduceMotion: false);
        window.SetView(new UserControl { Content = host });
        await SettleAsync(window);
        var start = host.TranslatePoint(new Point(host.Bounds.Width * 0.6, host.Bounds.Height / 2), window)!.Value;
        async Task<Finger> CatchCommitAsync()
        {
            var flick = new Finger(window);
            flick.Press(start);
            flick.Move(start - new Vector(200, 0), 80);
            flick.Release(start - new Vector(200, 0), 105);
            await Task.Delay(50);
            var finger = new Finger(window);
            finger.Press(start);
            return finger;
        }
        var held = await CatchCommitAsync();
        double at = pager.DragOffset;
        await Task.Delay(300);
        Require(commits == 0 && at < -150 && Math.Abs(pager.DragOffset - at) < 0.5 && pager.IsPeeking, "A finger on a committing page holds it.");
        held.Move(start + new Vector(-at / 2, 0), 200);
        held.Move(start + new Vector(-at - 20, 0), 400);
        held.Release(start + new Vector(-at - 20, 0), 600);
        await Task.Delay(320);
        Require(commits == 0 && pager.DragOffset == 0 && !pager.IsPeeking, "Dragging a caught page back cancels the commit.");
        (await CatchCommitAsync()).Release(start, 40);
        await Task.Delay(320);
        Require(commits == 1, "Releasing a caught page without moving finishes its commit once.");
        Require(!HorizontalSwipePager.ShouldCommitSwipe(-180, 0, 900, 400) && HorizontalSwipePager.ShouldCommitSwipe(-180, 0, 0, 400),
            "Flicking back cancels a page change that a plain release would commit.");
    }

    // Covers Avalonia's own list momentum. ScrollMomentum, the second fling kept for
    // Android, does not attach on desktop.
    private static async Task ExerciseMomentumCatchAsync(MainWindow window)
    {
        var rows = new StackPanel();
        for (int i = 0; i < 600; i++)
            rows.Children.Add(new Button { Content = "Row", Height = 40, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch });
        var scroll = new ScrollViewer { Content = rows };
        window.SetView(new UserControl { Content = scroll });
        await SettleAsync(window);
        var start = scroll.TranslatePoint(new Point(scroll.Bounds.Width / 2, scroll.Bounds.Height * 0.8), window)!.Value;
        async Task FlickAsync()
        {
            var flick = new Finger(window);
            flick.Press(start);
            flick.Move(start - new Vector(0, 40), 16);
            flick.Move(start - new Vector(0, 140), 32);
            flick.Move(start - new Vector(0, 260), 48);
            double from = scroll.Offset.Y;
            flick.Release(start - new Vector(0, 260), 52);
            await Task.Delay(140);
            Require(scroll.Offset.Y > from + 20, "A flick keeps the list gliding.");
        }
        foreach (var (at, where) in new[] { (start, "a row button"), (start + new Vector(0, 20), "the gap below a row") })
        {
            await FlickAsync();
            var stop = new Finger(window);
            stop.Press(at);
            double caught = scroll.Offset.Y;
            await Task.Delay(220);
            Require(Math.Abs(scroll.Offset.Y - caught) < 0.5, $"A touch on {where} stops the glide at once.");
            stop.Release(at, 230);
        }
    }

    private static async Task ExerciseExpiredSessionAsync(MainWindow window)
    {
        AccountAvailability.SetDebugOverride(true);
        var shell = PreviewWorkspace.Create();
        shell.SetPreviewMessagingAccess(false);
        window.SetView(shell);
        shell.SelectConversation("mira");
        shell.WriteDraft("Written offline");
        await SettleAsync(window);
        Button Send() => shell.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Send message");
        bool AsksForSignIn() => shell.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.IsEffectivelyVisible && t.Text == "Sign in to send");
        var sent = new List<string>();
        shell.SendTextRequested += (_, _, text, _, _) => sent.Add(text);

        shell.SetServiceAccess(true, false);
        Require(Send().IsEnabled && !AsksForSignIn(), "An expired session without a connection still accepts messages for the queue.");
        shell.SetWorkspaceBusy(true);
        shell.SetWorkspaceBusy(false);
        Require(Send().IsEnabled && !AsksForSignIn(), "Finishing a background operation does not close the composer again.");
        Send().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(sent.SequenceEqual(["Written offline"]), "Sending in that state hands the message over once.");
        shell.SetServiceAccess(true, false, signInNeeded: true);
        Require(!Send().IsEnabled && AsksForSignIn(), "A session the service refuses asks for a sign-in.");
        shell.SetWorkspaceBusy(true);
        shell.SetWorkspaceBusy(false);
        Require(AsksForSignIn(), "The sign-in hint stays while operations finish.");
        shell.SetServiceAccess(true, true);
        Require(Send().IsEnabled && !AsksForSignIn(), "A renewed session sends normally.");
        AccountAvailability.SetDebugOverride(false);
    }

    private static async Task ExerciseSwipeDismissalAsync(MainWindow window)
    {
        int dismissed = 0, clicks = 0;
        var rows = new StackPanel();
        for (int i = 0; i < 80; i++)
        {
            var row = new Button { Content = "Row", Height = 44, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
            row.Click += (_, _) => clicks++;
            rows.Children.Add(row);
        }
        var scroll = new ScrollViewer { Content = rows };
        var card = new Border { Background = Avalonia.Media.Brushes.Gray, Child = scroll };
        _ = new SwipeDismissal(card, card, vertical: false, MotionPrefs.DialogOut(false), _ => true,
            (distance, speed) => HorizontalSwipePager.ShouldCommitSwipe(distance, 0, speed, 400), () => dismissed++, () => false);
        window.SetView(new UserControl { Content = card });
        await SettleAsync(window);
        double Shift() => (card.RenderTransform as Avalonia.Media.TranslateTransform)?.X ?? 0;
        var at = new Point(window.Bounds.Width * 0.3, window.Bounds.Height * 0.5);

        var drag = new Finger(window);
        drag.Press(at);
        drag.Move(at + new Vector(50, 0), 100);
        drag.Release(at + new Vector(50, 0), 400);
        var tap = new Finger(window);
        tap.Press(at + new Vector(50, 0));
        double held = Shift();
        await Task.Delay(260);
        Require(held > 0 && Math.Abs(Shift() - held) < 0.5, "A touch holds a card that is settling.");
        tap.Release(at + new Vector(50, 0), 300);
        await Task.Delay(320);
        Require(Shift() == 0 && dismissed == 0, "Releasing a caught card finishes its settle instead of leaving it displaced.");

        var scrolling = new Finger(window);
        scrolling.Press(at);
        for (int step = 1; step <= 6; step++) scrolling.Move(at - new Vector(0, step * 7), (ulong)(step * 16));
        scrolling.Release(at - new Vector(0, 42), 400);
        Require(scroll.Offset.Y > 0, "The card content scrolled.");
        var swipe = new Finger(window);
        swipe.Press(at);
        Require(swipe.Hit?.GetSelfAndVisualAncestors().OfType<Button>().Any() == true, "The swipe starts on a row button.");
        swipe.Move(at + new Vector(40, 0), 30);
        swipe.Move(at + new Vector(200, 0), 60);
        swipe.Release(at + new Vector(200, 0), 70);
        await Task.Delay(320);
        Require(dismissed == 1 && Shift() == 0, "A swipe still dismisses the card after its content was scrolled.");
        Require(clicks == 0, "A swipe that starts on a button does not press it.");
    }

    private static async Task ExerciseHistoryTouchAsync(MainWindow window)
    {
        var pane = new ChatPane();
        window.SetView(pane);
        pane.LoadConversation(MakeChat("mira", "Mira", Enumerable.Range(0, 60).Select(i =>
            new MessageEntry($"m{i}", "Mira", $"Message {i}", "12:30", false, false, MessageDeliveryState.Delivered)).ToArray()),
            "", null, false);
        await SettleAsync(window);
        var scroll = pane.GetVisualDescendants().OfType<ScrollViewer>()
            .First(s => s.IsEffectivelyVisible && s.Extent.Height > s.Viewport.Height * 2);
        scroll.Offset = default;
        await SettleAsync(window);
        var list = scroll.GetVisualDescendants().OfType<ItemsControl>().First();
        double Pull() => (list.RenderTransform as Avalonia.Media.TranslateTransform)?.Y ?? 0;
        var at = scroll.TranslatePoint(new Point(scroll.Bounds.Width / 2, scroll.Bounds.Height / 2), window)!.Value;
        var scrolling = new Finger(window);
        scrolling.Press(at);
        for (int step = 1; step <= 5; step++) scrolling.Move(at - new Vector(0, step * 7), (ulong)(step * 16));
        scrolling.Release(at - new Vector(0, 35), 400);
        Require(scroll.Offset.Y > 0, "The history scrolled away from its top.");
        scroll.Offset = default;
        await SettleAsync(window);
        var pull = new Finger(window);
        pull.Press(at);
        pull.Move(at + new Vector(0, 60), 30);
        Require(Pull() > 0, "The top of the history still gives under the finger after a slow scroll started there.");
        pull.Lose();
        await Task.Delay(260);
        Require(Pull() == 0, "The history springs back when the touch ends.");

        var bubble = pane.GetVisualDescendants().OfType<Border>().First(b => b.Tag is MessageEntry &&
            b.TranslatePoint(default, window) is { Y: > 160 });
        at = bubble.TranslatePoint(new Point(20, bubble.Bounds.Height / 2), window)!.Value;
        double Shift() => (bubble.RenderTransform as Avalonia.Media.TranslateTransform)?.X ?? 0;
        var swipe = new Finger(window);
        swipe.Press(at);
        swipe.Move(at - new Vector(30, 0), 40);
        swipe.Move(at - new Vector(80, 0), 80);
        double held = Shift();
        swipe.Release(at - new Vector(80, 0), 100);
        Require(held < -40, "The bubble follows a reply swipe.");
        await SettleAsync(window);
        Require(Shift() == 0 && pane.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible &&
            AutomationProperties.GetName(b) == "Cancel reply"), "The reply swipe returns to rest and starts a reply.");
    }

    // A touch delivered the way Avalonia's touch device does it: hit-tested on press,
    // captured by the element under the finger, and handed straight to a gesture
    // recognizer once one takes the pointer over.
    private sealed class Finger(Window window)
    {
        private const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        private static int nextId = 900;
        private readonly Pointer pointer = new(nextId++, PointerType.Touch, true);
        private Control? target;
        public Visual? Hit => target;

        public void Press(Point at, ulong time = 1)
        {
            target = (Control)window.InputHitTest(at)!;
            pointer.Capture(target);
            target.RaiseEvent(new PointerPressedEventArgs(target, pointer, window, at, time,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
        }

        public void Move(Point at, ulong time) => Send(new PointerEventArgs(InputElement.PointerMovedEvent, target!, pointer, window, at,
            time, new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));

        public void Release(Point at, ulong time)
        {
            Send(new PointerReleasedEventArgs(target!, pointer, window, at, time,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
            pointer.Capture(null);
        }

        public void Lose() => pointer.Capture(null);

        private void Send(PointerEventArgs args)
        {
            var recognizer = typeof(Pointer).GetProperty("CapturedGestureRecognizer", Any)!.GetValue(pointer);
            if (recognizer is null) { ((pointer.Captured as Control) ?? target!).RaiseEvent(args); return; }
            typeof(Avalonia.Input.GestureRecognizers.GestureRecognizer)
                .GetMethod(args is PointerReleasedEventArgs ? "PointerReleasedInternal" : "PointerMovedInternal", Any)!
                .Invoke(recognizer, [args]);
        }
    }

    private static async Task ExerciseChatSwipeBackAsync(MainWindow window, string? captures)
    {
        var shell = PreviewWorkspace.Create();
        shell.BindChatSwipeBack();
        window.Width = 410;
        window.Height = 780;
        window.SetView(shell);
        await SettleAsync(window);
        var search = shell.GetVisualDescendants().OfType<TextBox>()
            .Single(t => t.PlaceholderText == "Search chats and friends");
        shell.SelectConversation("mira");
        await SettleAsync(window);
        var chat = shell.GetVisualDescendants().OfType<ChatPane>().Single();
        Require(chat.IsEffectivelyVisible && !search.IsEffectivelyVisible, "The compact chat covers the list.");
        var start = chat.TranslatePoint(new Point(60, 155), window)!.Value;
        var end = start + new Vector(220, 0);
        var finger = new Finger(window);
        finger.Press(start);
        finger.Move(end, 80);
        await SettleAsync(window);
        Require(search.IsEffectivelyVisible && chat.IsEffectivelyVisible &&
                chat.TranslatePoint(default, window)!.Value.X > 175,
            "A drag reveals the same chat list while the chat follows the finger.");
        Capture(window, captures, "chat-back-drag.png");
        finger.Move(start, 480);
        finger.Release(start, 600);
        await Task.Delay(300);
        Require(chat.IsEffectivelyVisible && !search.IsEffectivelyVisible, "Reversing the swipe keeps the chat open.");
        finger = new Finger(window);
        finger.Press(start);
        finger.Move(end, 80);
        finger.Release(end, 160);
        await Task.Delay(300);
        Require(search.IsEffectivelyVisible && !chat.IsEffectivelyVisible, "Committing the swipe returns to the chat list.");
        window.Width = 1040;
        window.Height = 720;
    }

    private static async Task ExerciseTabSwipeAsync(MainWindow window, string? captures)
    {
        var shell = PreviewWorkspace.Create();
        shell.BindRootTabSwipe();
        window.Width = 410;
        window.Height = 780;
        window.SetView(shell);
        // X11 applies the size later, and a resize during a drag cancels it by design.
        for (int i = 0; i < 40 && Math.Abs(shell.Bounds.Width - 410) > 1; i++) await Task.Delay(25);
        await SettleAsync(window);
        var names = shell.VisibleNames.ToArray();
        var list = shell.GetVisualDescendants().OfType<ScrollViewer>()
            .First(s => s.IsEffectivelyVisible && s.Content is ItemsControl && s.Bounds.Height > 250);
        var pointer = new Pointer(380, PointerType.Touch, true);
        var start = list.TranslatePoint(new Point(310, 165), window)!.Value;
        var halfway = start - new Vector(200, 0);
        TouchPress(list, window, pointer, start);
        TouchMove(list, window, pointer, halfway);
        await SettleAsync(window);
        Require(shell.CurrentRoute == AppRoute.Messages && names.SequenceEqual(shell.VisibleNames) &&
            shell.GetVisualDescendants().OfType<TextBox>().Any(t => t.IsEffectivelyVisible && t.PlaceholderText == "Search friends"),
            "Dragging reveals Friends without changing the active chat list.");
        Require(new[] { "Aya", "Kai", "Mira", "Ren" }.All(name => shell.GetVisualDescendants().OfType<Button>()
                .Any(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b)?.StartsWith(name + ", @", StringComparison.Ordinal) == true)),
            "The incoming Friends page has its rows while it is still being dragged in.");
        Require(shell.TabIndicatorPosition is > 0.25 and < 0.75,
            "The active tab pill follows the swipe instead of waiting for navigation.");
        Capture(window, captures, "root-drag.png");
        TouchMove(list, window, pointer, start);
        TouchRelease(list, window, pointer, start);
        await Task.Delay(300);
        Require(shell.CurrentRoute == AppRoute.Messages && !shell.GetVisualDescendants().OfType<TextBox>()
            .Any(t => t.PlaceholderText == "Search friends"), "Reversing a swipe discards the neighboring page.");
        Require(shell.TabIndicatorPosition < 0.05, "The active tab pill returns when a swipe reverses.");
        var shortDrag = start - new Vector(90, 0);
        TouchPress(list, window, pointer, start);
        TouchMove(list, window, pointer, shortDrag);
        TouchRelease(list, window, pointer, shortDrag, timestamp: 400);
        await Task.Delay(320);
        Require(shell.CurrentRoute == AppRoute.Messages, "A pause before release cancels a short swipe.");
        bool NeighborShown() => shell.GetVisualDescendants().OfType<TextBox>().Any(t => t.PlaceholderText == "Search friends");
        void CommitFlick()
        {
            var flick = new Finger(window);
            flick.Press(start);
            flick.Move(shortDrag, 80);
            flick.Release(shortDrag, 105);
        }
        // The incoming page arrives from the right, so the right side is where a
        // finger meets it.
        CommitFlick();
        await Task.Delay(60);
        var incoming = start + new Vector(40, 0);
        var catching = new Finger(window);
        catching.Press(incoming);
        await Task.Delay(350);
        Require(shell.CurrentRoute == AppRoute.Messages, "A finger on the incoming page holds it.");
        catching.Move(incoming + new Vector(70, 0), 200);
        catching.Move(incoming + new Vector(330, 0), 400);
        catching.Release(incoming + new Vector(330, 0), 600);
        await Task.Delay(350);
        Require(shell.CurrentRoute == AppRoute.Messages && !NeighborShown(), "Dragging a caught page back cancels the change.");
        var lost = new Finger(window);
        lost.Press(start);
        lost.Move(halfway, 80);
        lost.Lose();
        Require(NeighborShown(), "Losing the touch animates the page back instead of snapping it.");
        await Task.Delay(350);
        Require(shell.CurrentRoute == AppRoute.Messages && !NeighborShown(), "A lost touch returns to the current page.");
        CommitFlick();
        await Task.Delay(60);
        var tap = new Finger(window);
        tap.Press(incoming);
        tap.Release(incoming, 40);
        await Task.Delay(350);
        Require(shell.CurrentRoute == AppRoute.Friends && shell.GetVisualDescendants().OfType<TextBox>()
            .Count(t => t.PlaceholderText == "Search friends") == 1, "Release activates a single Friends page.");
        Require(Math.Abs(shell.TabIndicatorPosition - 1) < 0.02, "The active tab pill settles on Friends.");
        shell.SetPlatformMotionPreference(true);
        var friends = shell.GetVisualDescendants().OfType<ScrollViewer>()
            .First(s => s.IsEffectivelyVisible && s.Content is ItemsControl && s.Bounds.Height > 250);
        TouchPress(friends, window, pointer, start);
        TouchMove(friends, window, pointer, halfway);
        Require(shell.CurrentRoute == AppRoute.Friends, "Reduced motion still waits for release.");
        TouchRelease(friends, window, pointer, halfway);
        Require(shell.CurrentRoute == AppRoute.Settings, "Reduced motion skips the settle animation.");
        Require(Math.Abs(shell.TabIndicatorPosition - 2) < 0.02, "Reduced motion moves the active tab pill immediately.");
        shell.SetConnectionState(false, immediate: true);
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                t.IsEffectivelyVisible && t.Text == "Offline"),
            "Losing the connection shows a clean single Offline banner.");
        shell.SetConnectionState(false, atCapacity: true);
        Require(shell.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.Text is "Offline" or "Service busy").Select(t => t.Text)
                .SequenceEqual(["Service busy"]),
            "A service backoff replaces the offline banner.");
        shell.SetConnectionState(false);
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "Offline"),
            "A lost connection after a service backoff shows Offline again.");
        shell.SetConnectionState(true);
        Require(!shell.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                t.IsEffectivelyVisible && t.Text == "Offline"),
            "Reconnecting clears the Offline banner.");
        window.Width = 1040;
        window.Height = 720;
    }

    private static async Task ExerciseMediaLibraryAsync(MainWindow window, string? captures)
    {
        var pane = new ChatPane();
        pane.SetMessagingAccess(true, false, true);
        var draftA = new AttachmentDraft(Guid.NewGuid(), new AttachmentInfo("existing.png", AttachmentKind.Image, 2048), false);
        var chat = MakeChat("mira", "Mira", []) with
        {
            PeerAccountId = new string('a', 64),
            AttachmentDrafts = [draftA]
        };
        window.Width = 410;
        window.Height = 780;
        window.SetView(pane);
        await SettleAsync(window);
        pane.LoadConversation(chat, "Keep this draft", null, true);
        pane.MediaLibrary = new FixtureMediaLibrary();
        IReadOnlyList<MediaLibrarySelection>? selections = null;
        MediaLibraryAction? requestedAction = null;
        int actionCount = 0;
        pane.MediaLibraryActionRequested += (_, items, action) =>
        {
            selections = items;
            requestedAction = action;
            actionCount++;
        };
        IReadOnlyList<Guid>? discarded = null;
        pane.AttachmentDraftsDiscardRequested += (_, ids) => discarded = ids;
        Control? sources = null;
        pane.TouchActionsRequested += body => sources = body;
        async Task OpenLibraryAsync()
        {
            pane.ShowAttachmentSources();
            ((Grid)sources!).Children.OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Photos and videos")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 40 && !pane.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.IsEffectivelyVisible && t.Text == "Photos & videos"); i++)
                await Task.Delay(20);
            await SettleAsync(window);
        }
        await OpenLibraryAsync();
        Require(pane.GetVisualDescendants().OfType<Image>()
                .Count(i => i.IsEffectivelyVisible && i.Source is not null) >= 2,
            "The media library loads bounded thumbnails for its items.");
        var clip = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Clip.mp4");
        var beach = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Beach.png");
        clip.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        beach.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Button Named(string name) => pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == name);
        var preview = Named("Review 2 selected media");
        var send = Named("Send 2 selected media");
        var caption = pane.GetVisualDescendants().OfType<TextBox>()
            .Single(t => AutomationProperties.GetName(t) == "Caption for selected media");
        Require(preview.IsEnabled && send.IsEnabled && caption.IsEnabled,
            "Selecting media enables the preview, caption and direct Send actions in the picker.");
        Require(!pane.GetVisualDescendants().OfType<Button>().Any(b =>
                AutomationProperties.GetName(b) == "Add selected media"),
            "The picker has no intermediate Add step.");
        Require(pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "1") &&
                pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "2"),
            "Selected media tiles keep their ordered numbered badges.");
        caption.Text = "  Launch clip  ";
        await SettleAsync(window);
        Capture(window, captures, "media-library-picker.png");
        var gallery = clip.GetVisualAncestors().OfType<ScrollViewer>().First();
        foreach (var (scale, columns) in new[] { (1.35, 3), (2.0, 2), (1.0, 4) })
        {
            gallery.RaiseEvent(new PinchEventArgs(scale, new Point(80, 40)) { RoutedEvent = InputElement.PinchEvent });
            await SettleAsync(window);
            Require(caption.Text == "  Launch clip  " && Named("Send 2 selected media").IsEnabled,
                "Resizing the gallery keeps the caption and selection.");
            Require(Named("Clip.mp4, selected 1").GetVisualAncestors().OfType<Avalonia.Controls.Primitives.UniformGrid>()
                .First().Columns == columns, "A continuous pinch resizes the photo grid.");
            if (columns == 2) Capture(window, captures, "media-library-large.png");
        }
        gallery.RaiseEvent(new PinchEndedEventArgs { RoutedEvent = InputElement.PinchEndedEvent });
        preview.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(requestedAction == MediaLibraryAction.Preview && selections?.Count == 2 &&
                selections[0].Item.Name == "Clip.mp4" && selections[1].Item.Name == "Beach.png" &&
                selections[0].Caption == "Launch clip" && selections[1].Caption == "Launch clip",
            "Preview requests the ordered selection with the shared picker caption on every selected item.");
        Require(selections!.All(item => item.DraftId is null),
            "A fresh picker selection has no staged draft identity yet.");
        pane.CompleteMediaLibraryAction(chat.Id,
            [new MediaLibraryStagedItem("video:2", null), new MediaLibraryStagedItem("image:1", null)],
            MediaLibraryAction.Preview, false);
        Require(Named("Send 2 selected media").IsEnabled &&
                pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "Photos & videos"),
            "A failed staging attempt keeps the picker selection recoverable.");
        actionCount = 0;
        var sendAgain = Named("Send 2 selected media");
        sendAgain.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        sendAgain.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(actionCount == 1 && requestedAction == MediaLibraryAction.Send,
            "Rapid Send taps dispatch only one picker send action.");
        var draftId = Guid.NewGuid();
        pane.CompleteMediaLibraryAction(chat.Id,
            [new MediaLibraryStagedItem("video:2", draftId, Sent: true),
             new MediaLibraryStagedItem("image:1", Guid.NewGuid(), Sent: true)],
            MediaLibraryAction.Send, true);
        Require(!pane.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.IsEffectivelyVisible && t.Text == "Photos & videos"),
            "Completed direct Send closes the picker.");
        Require(pane.CurrentDraft == "Keep this draft",
            "Picker Send preserves the unrelated typed chat draft.");
        pane.LoadConversation(chat with { AttachmentDrafts = [draftA] }, "Keep this draft", null, true);
        await SettleAsync(window);
        await OpenLibraryAsync();
        Require(!Named("Review selected media").IsEnabled && !Named("Send selected media").IsEnabled,
            "Reopening the picker starts with a cleared selection and disabled actions.");
        clip = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Clip.mp4");
        clip.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(Named("Send 1 selected media").IsEnabled,
            "The direct Send action names the selected count.");
        discarded = null;
        Require(pane.CloseTransientSearch(),
            "Android Back handler consumes the open picker before the chat.");
        Require(!pane.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.IsEffectivelyVisible && t.Text == "Photos & videos") && discarded is null,
            "Canceling an unstaged picker selection returns to the chat without touching existing drafts.");
        Require(pane.CurrentDraft == "Keep this draft",
            "Canceling the picker keeps the typed chat draft.");
        // Staging a session item and canceling later must discard only that session draft.
        await OpenLibraryAsync();
        pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Beach.png")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        caption = pane.GetVisualDescendants().OfType<TextBox>()
            .Single(t => AutomationProperties.GetName(t) == "Caption for selected media");
        caption.Text = "Session caption";
        await SettleAsync(window);
        var sessionDraft = Guid.NewGuid();
        pane.CompleteMediaLibraryAction(chat.Id,
            [new MediaLibraryStagedItem("image:1", sessionDraft)],
            MediaLibraryAction.Preview, false);
        Require(pane.CloseTransientSearch(), "Back cancels the picker session.");
        Require(discarded?.SequenceEqual([sessionDraft]) == true,
            "Canceling the picker discards only draft identities staged in this picker session.");
        Require(!(discarded?.Contains(draftA.Id) == true),
            "Canceling the picker does not discard unrelated draft attachments.");

        var existingDrafts = Enumerable.Range(0, 5).Select(i =>
            new AttachmentDraft(Guid.NewGuid(), new AttachmentInfo($"existing-{i}.png", AttachmentKind.Image, 2048), false)).ToArray();
        pane.LoadConversation(chat with { AttachmentDrafts = existingDrafts }, "", null, true);
        await SettleAsync(window);
        await OpenLibraryAsync();
        pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Beach.png")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Clip.mp4")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(Named("Send 1 selected media").IsEnabled,
            "The picker caps selection to the remaining attachment slots.");
        Require(pane.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.IsEffectivelyVisible && t.Text == "Choose up to 1 item."),
            "Selecting past the remaining slot explains the limit.");
        Require(pane.CloseTransientSearch(), "Back closes the remaining-slot picker session.");
        Require(pane.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => !t.IsEffectivelyVisible || t.Text != "Photos & videos") &&
                existingDrafts.All(d => d.Id != Guid.Empty),
            "Existing chat attachments survive picker cancellation.");
        window.Width = 1040;
        window.Height = 720;
    }
    private static async Task ExerciseMediaLibraryAlbumsAsync(MainWindow window, string? captures)
    {
        var pane = new ChatPane();
        pane.SetMessagingAccess(true, false, true);
        var chat = MakeChat("mira", "Mira", []) with { PeerAccountId = new string('a', 64) };
        window.Width = 410;
        window.Height = 780;
        window.SetView(pane);
        await SettleAsync(window);
        pane.LoadConversation(chat, "", null, true);
        pane.MediaLibrary = new FixtureMediaLibrary(withAlbums: true);
        IReadOnlyList<MediaLibrarySelection>? selections = null;
        MediaLibraryAction? requestedAction = null;
        pane.MediaLibraryActionRequested += (_, items, action) =>
        {
            selections = items;
            requestedAction = action;
        };
        Control? sources = null;
        pane.TouchActionsRequested += body => sources = body;
        async Task OpenLibraryAsync()
        {
            pane.ShowAttachmentSources();
            ((Grid)sources!).Children.OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Photos and videos")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 40 && !pane.GetVisualDescendants().OfType<ComboBox>()
                .Any(c => c.IsEffectivelyVisible && AutomationProperties.GetName(c) == "Photo album"); i++)
                await Task.Delay(20);
            await SettleAsync(window);
        }
        Button Named(string name) => pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == name);
        Button Tile(string name) => pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Tag is MediaLibraryItem item && item.Name == name);
        bool HasTile(string name) => pane.GetVisualDescendants().OfType<Button>()
            .Any(b => b.IsEffectivelyVisible && b.Tag is MediaLibraryItem item && item.Name == name);
        ComboBox AlbumBox() => pane.GetVisualDescendants().OfType<ComboBox>()
            .Single(c => c.IsEffectivelyVisible && AutomationProperties.GetName(c) == "Photo album");
        TextBox CaptionBox() => pane.GetVisualDescendants().OfType<TextBox>()
            .Single(t => AutomationProperties.GetName(t) == "Caption for selected media");
        async Task SwitchAlbumAsync(int index)
        {
            AlbumBox().SelectedIndex = index;
            await SettleAsync(window);
        }
        void Click(Button button) =>
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

        await OpenLibraryAsync();
        var albumBox = AlbumBox();
        Require(albumBox.SelectedItem is MediaLibraryAlbum { Id: null, Name: "Recents" },
            "The picker opens on Recents with the album switcher visible.");
        Require(albumBox.Items.OfType<MediaLibraryAlbum>().Select(album => album.Count).SequenceEqual([3, 2, 1]),
            "Album counts come from the library.");
        Click(Tile("Beach.png"));
        CaptionBox().Text = "Launch clip";
        await SettleAsync(window);
        Capture(window, captures, "album-picker.png");
        Require(Named("Send 1 selected media").IsEnabled,
            "Selecting in Recents enables the picker actions.");

        await SwitchAlbumAsync(1);
        Require(HasTile("Beach.png") && HasTile("Sunset.png") && !HasTile("Clip.mp4"),
            "Switching albums replaces the grid with that album only.");
        Require(AutomationProperties.GetName(Tile("Beach.png")) == "Beach.png, selected 1",
            "A selection carries its number into another album.");
        Require(Named("Send 1 selected media").IsEnabled && CaptionBox().Text == "Launch clip",
            "Switching albums keeps the selection and caption.");
        Click(Tile("Sunset.png"));
        Require(Named("Send 2 selected media").IsEnabled,
            "Items from the new album join the same selection.");

        await SwitchAlbumAsync(2);
        Require(HasTile("Screenshot.png") && !HasTile("Beach.png"),
            "The third album shows only its own items.");
        Require(Named("Send 2 selected media").IsEnabled,
            "Selections from other albums stay counted.");
        Click(Named("Review 2 selected media"));
        Require(requestedAction == MediaLibraryAction.Preview && selections?.Count == 2 &&
                selections[0].Item.Id == "image:1" && selections[1].Item.Id == "image:3" &&
                selections[0].Caption == "Launch clip" && selections[1].Caption == "Launch clip",
            "Preview resolves selections made in other albums, in order, with the caption.");
        pane.CompleteMediaLibraryAction(chat.Id,
            [new MediaLibraryStagedItem("image:1", null), new MediaLibraryStagedItem("image:3", null)],
            MediaLibraryAction.Preview, false);

        await SwitchAlbumAsync(0);
        Require(HasTile("Clip.mp4") && AutomationProperties.GetName(Tile("Beach.png")) == "Beach.png, selected 1" &&
                Named("Send 2 selected media").IsEnabled,
            "Switching back to Recents restores its grid with the selection intact.");
        Require(pane.CloseTransientSearch(), "Back closes the album picker session.");

        pane.MediaLibrary = new FixtureMediaLibrary(withAlbums: true, limited: true);
        await OpenLibraryAsync();
        Require(pane.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.IsEffectivelyVisible && t.Text == "Only items you selected are shown"),
            "Limited access still shows its notice when albums are listed.");
        Require(AlbumBox().IsEffectivelyVisible,
            "Granted albums still switch under limited access.");
        Require(pane.CloseTransientSearch(), "Back closes the limited album session.");

        pane.MediaLibrary = new FixtureMediaLibrary();
        await OpenLibraryAsync();
        Require(!pane.GetVisualDescendants().OfType<ComboBox>()
                .Any(c => c.IsEffectivelyVisible && AutomationProperties.GetName(c) == "Photo album"),
            "A single album library hides the album switcher.");
        Require(HasTile("Beach.png"), "A single album library still loads Recents.");
        Require(pane.CloseTransientSearch(), "Back closes the single album session.");
        window.Width = 1040;
        window.Height = 720;
    }
    private static async Task ExercisePickerCaptionStateAsync(MainWindow window, string? captures)
    {
        var baseChat = MakeChat("mira", "Mira", []) with { PeerAccountId = new string('a', 64) };
        var pane = new ChatPane();
        pane.SetMessagingAccess(true, false, true);
        window.Width = 410;
        window.Height = 780;
        window.SetView(pane);
        await SettleAsync(window);
        pane.LoadConversation(baseChat, "", null, true);
        pane.MediaLibrary = new FixtureMediaLibrary();
        IReadOnlyList<MediaLibrarySelection>? selections = null;
        MediaLibraryAction? requestedAction = null;
        pane.MediaLibraryActionRequested += (_, items, action) =>
        {
            selections = items;
            requestedAction = action;
        };
        IReadOnlyList<Guid>? discarded = null;
        pane.AttachmentDraftsDiscardRequested += (_, ids) => discarded = ids;
        string? attachmentError = null;
        pane.AttachmentError += message => attachmentError = message;
        Control? sources = null;
        pane.TouchActionsRequested += body => sources = body;
        Button Named(string name) => pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == name);
        Button Tile(string name) => pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Tag is MediaLibraryItem item && item.Name == name);
        Button ReviewButton(string name) => pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == name &&
                b.GetVisualAncestors().OfType<Border>().Any(a => a.ZIndex == 2));
        TextBox CaptionBox() => pane.GetVisualDescendants().OfType<TextBox>()
            .Single(t => AutomationProperties.GetName(t) == "Caption for selected media");
        bool PickerLimitNoteVisible(string text) => CaptionBox().GetVisualAncestors().OfType<StackPanel>()
            .First().GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.IsEffectivelyVisible && t.Text == text);
        TextBox ReviewCaption(string name) => pane.GetVisualDescendants().OfType<TextBox>()
            .Single(t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == $"Caption for {name}" &&
                t.GetVisualAncestors().OfType<Border>().Any(a => a.ZIndex == 2));
        async Task ClickAsync(Button button)
        {
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
        }
        async Task<IReadOnlyList<MediaLibrarySelection>> RequestPreviewAsync(int count)
        {
            selections = null;
            requestedAction = null;
            await ClickAsync(Named($"Review {count} selected media"));
            Require(requestedAction == MediaLibraryAction.Preview && selections?.Count == count,
                $"Review requests the {count} selected items and their current captions.");
            return selections!;
        }
        async Task OpenReviewAsync(IReadOnlyList<Guid> ordered)
        {
            pane.ShowMobileAttachmentReviewFromPickerForPreview(baseChat.Id, ordered, ordered[0]);
            await SettleAsync(window);
        }

        pane.ShowAttachmentSources();
        await ClickAsync(((Grid)sources!).Children.OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Photos and videos"));
        for (int i = 0; i < 40 && !pane.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.IsEffectivelyVisible && t.Text == "Photos & videos"); i++)
            await Task.Delay(20);
        await SettleAsync(window);
        await ClickAsync(Tile("Clip.mp4"));
        await ClickAsync(Tile("Beach.png"));
        var box = CaptionBox();
        Require(box.IsEnabled && Named("Review 2 selected media").IsEnabled,
            "Selecting two library items enables the shared caption field and review action.");
        box.Text = "  Shared caption  ";
        await SettleAsync(window);
        Require(box.Text == "  Shared caption  " && box.PlaceholderText == "Caption for all selected",
            "The picker footer caption applies to every selected item while multiple items are selected.");
        Capture(window, captures, "picker-caption-shared.png");

        var first = await RequestPreviewAsync(2);
        Require(first[0].Item.Name == "Clip.mp4" && first[1].Item.Name == "Beach.png" &&
                first[0].Caption == "Shared caption" && first[1].Caption == "Shared caption",
            "Preview requests the normalized shared caption on every selected item.");
        var clipDraft = new AttachmentDraft(Guid.NewGuid(),
            new AttachmentInfo("Clip.mp4", AttachmentKind.Video, 8192, "Shared caption"), false);
        var beachDraft = new AttachmentDraft(Guid.NewGuid(),
            new AttachmentInfo("Beach.png", AttachmentKind.Image, 2048, "Shared caption"), false);
        pane.LoadConversation(baseChat with { AttachmentDrafts = [clipDraft, beachDraft] }, "", null, true);
        await SettleAsync(window);
        pane.CompleteMediaLibraryAction(baseChat.Id,
            [new MediaLibraryStagedItem("video:2", clipDraft.Id), new MediaLibraryStagedItem("image:1", beachDraft.Id)],
            MediaLibraryAction.Preview, true);
        await SettleAsync(window);
        await OpenReviewAsync([clipDraft.Id, beachDraft.Id]);
        Require(ReviewCaption("Clip.mp4").Text == "Shared caption",
            "Review starts with the shared picker caption on the first staged item.");
        pane.SetMessagingAccess(true, true, true);
        await SettleAsync(window);
        var reviewHost = ReviewButton("Back").GetVisualAncestors().OfType<Border>().First(a => a.ZIndex == 2);
        Require(reviewHost.IsEnabled &&
                !pane.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible &&
                    AutomationProperties.GetName(b) == "Send 2 to Mira" && b.IsEnabled),
            "A busy workspace leaves the local review stage enabled for browsing while Send stays disabled.");
        pane.SetMessagingAccess(true, false, true);
        await SettleAsync(window);
        Require(reviewHost.IsEnabled && pane.GetVisualDescendants().OfType<Button>().Any(b =>
                b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Send 2 to Mira" && b.IsEnabled),
            "Review browsing and Send recover when the workspace is no longer busy.");
        await ClickAsync(ReviewButton("Beach.png"));
        Require(ReviewCaption("Beach.png").Text == "Shared caption",
            "Review keeps the shared picker caption on the second staged item.");
        await ClickAsync(ReviewButton("Back"));
        box = CaptionBox();
        Require(box.Text == "Shared caption" && box.PlaceholderText == "Caption for all selected",
            "Returning from review with equal captions shows the common caption in the picker footer.");

        var second = await RequestPreviewAsync(2);
        Require(second[0].Caption == "Shared caption" && second[1].Caption == "Shared caption",
            "A second review keeps the shared caption on both items.");
        pane.CompleteMediaLibraryAction(baseChat.Id,
            [new MediaLibraryStagedItem("video:2", clipDraft.Id), new MediaLibraryStagedItem("image:1", beachDraft.Id)],
            MediaLibraryAction.Preview, true);
        await SettleAsync(window);
        await OpenReviewAsync([clipDraft.Id, beachDraft.Id]);
        ReviewCaption("Clip.mp4").Text = "Alpha";
        await SettleAsync(window);
        await ClickAsync(ReviewButton("Beach.png"));
        ReviewCaption("Beach.png").Text = "Beta";
        await SettleAsync(window);
        await ClickAsync(ReviewButton("Back"));
        box = CaptionBox();
        Require(string.IsNullOrEmpty(box.Text) && box.PlaceholderText == "Captions differ. Type to replace all.",
            "Returning from review with per-item captions clears the shared field and explains how to replace them.");
        Capture(window, captures, "picker-caption-mixed.png");

        var mixed = await RequestPreviewAsync(2);
        Require(mixed[0].Caption == "Alpha" && mixed[1].Caption == "Beta",
            "Reviewing mixed captions again preserves each item's caption.");
        pane.CompleteMediaLibraryAction(baseChat.Id,
            [new MediaLibraryStagedItem("video:2", clipDraft.Id), new MediaLibraryStagedItem("image:1", beachDraft.Id)],
            MediaLibraryAction.Preview, false);
        await SettleAsync(window);
        box = CaptionBox();
        Require(string.IsNullOrEmpty(box.Text) && box.PlaceholderText == "Captions differ. Type to replace all.",
            "A declined preview keeps the mixed caption state and the shared field empty.");

        discarded = null;
        await ClickAsync(Tile("Clip.mp4"));
        box = CaptionBox();
        Require(discarded?.SequenceEqual([clipDraft.Id]) == true && box.Text == "Beta" &&
                box.PlaceholderText == "Add a caption" && Named("Review 1 selected media").IsEnabled,
            "Deselecting one item from mixed captions keeps the remaining item's own caption.");
        pane.LoadConversation(baseChat with { AttachmentDrafts = [beachDraft] }, "", null, true);
        await SettleAsync(window);
        await ClickAsync(Tile("Clip.mp4"));
        box = CaptionBox();
        Require(box.Text == "Beta" && box.PlaceholderText == "Caption for all selected",
            "Reselecting an item applies the current shared caption to it instead of reviving a discarded caption.");

        box.Text = "Fresh";
        await SettleAsync(window);
        Require(box.Text == "Fresh" && box.PlaceholderText == "Caption for all selected",
            "Typing in the picker footer updates the shared caption for the new selection.");
        var fresh = await RequestPreviewAsync(2);
        Require(fresh[0].Item.Name == "Beach.png" && fresh[1].Item.Name == "Clip.mp4" &&
                fresh[0].Caption == "Fresh" && fresh[1].Caption == "Fresh",
            "The shared footer caption reaches every item in the current selection order.");
        var clipDraftAgain = new AttachmentDraft(Guid.NewGuid(),
            new AttachmentInfo("Clip.mp4", AttachmentKind.Video, 8192, "Fresh"), false);
        pane.LoadConversation(baseChat with { AttachmentDrafts = [beachDraft, clipDraftAgain] }, "", null, true);
        await SettleAsync(window);
        pane.CompleteMediaLibraryAction(baseChat.Id,
            [new MediaLibraryStagedItem("image:1", beachDraft.Id), new MediaLibraryStagedItem("video:2", clipDraftAgain.Id)],
            MediaLibraryAction.Preview, true);
        await SettleAsync(window);
        await OpenReviewAsync([beachDraft.Id, clipDraftAgain.Id]);
        ReviewCaption("Beach.png").Text = new string('x', AttachmentDraft.MaxCaptionBytes + 1);
        await SettleAsync(window);
        await ClickAsync(ReviewButton("Clip.mp4"));
        ReviewCaption("Clip.mp4").Text = "Omega";
        await SettleAsync(window);
        await ClickAsync(ReviewButton("Back"));
        box = CaptionBox();
        Require(string.IsNullOrEmpty(box.Text) && box.PlaceholderText == "Captions differ. Type to replace all.",
            "Review edits can make captions differ again after an earlier shared caption.");
        Require(PickerLimitNoteVisible("1 byte over limit"),
            "An overlong per-item caption shows inline in the picker while captions are mixed.");
        box.Text = "Final";
        await SettleAsync(window);
        Require(box.Text == "Final" && box.PlaceholderText == "Caption for all selected",
            "Typing in the shared field replaces mixed per-item captions.");
        Require(!PickerLimitNoteVisible("1 byte over limit"),
            "Replacing mixed captions with an in-limit shared caption hides the picker note.");
        var final = await RequestPreviewAsync(2);
        Require(final[0].Item.Name == "Beach.png" && final[1].Item.Name == "Clip.mp4" &&
                final[0].Caption == "Final" && final[1].Caption == "Final",
            "Replacing mixed captions sends the new shared caption for every selected item.");
        pane.CompleteMediaLibraryAction(baseChat.Id,
            [new MediaLibraryStagedItem("image:1", beachDraft.Id), new MediaLibraryStagedItem("video:2", clipDraftAgain.Id)],
            MediaLibraryAction.Preview, true);
        await SettleAsync(window);
        await OpenReviewAsync([beachDraft.Id, clipDraftAgain.Id]);
        Require(ReviewCaption("Beach.png").Text == "Final",
            "Reopening review shows the replacement caption on the first item.");
        await ClickAsync(ReviewButton("Clip.mp4"));
        Require(ReviewCaption("Clip.mp4").Text == "Final",
            "Reopening review shows the replacement caption on the second item.");
        await ClickAsync(ReviewButton("Back"));
        box = CaptionBox();
        Require(box.Text == "Final" && box.PlaceholderText == "Caption for all selected",
            "Returning from review with equal replacement captions shows the shared caption.");

        selections = null;
        requestedAction = null;
        await ClickAsync(Named("Send 2 selected media"));
        Require(requestedAction == MediaLibraryAction.Send && selections?.Count == 2 &&
                selections[0].Caption == "Final" && selections[1].Caption == "Final",
            "Direct Send applies the shared caption to every selected item.");
        pane.CompleteMediaLibraryAction(baseChat.Id,
            [new MediaLibraryStagedItem("image:1", beachDraft.Id), new MediaLibraryStagedItem("video:2", clipDraftAgain.Id)],
            MediaLibraryAction.Send, false);
        await SettleAsync(window);
        box = CaptionBox();
        box.Text = "  Padded  ";
        await SettleAsync(window);
        Require(box.Text == "  Padded  " && box.PlaceholderText == "Caption for all selected",
            "A padded shared caption stays editable while the selection is active.");
        var padded = await RequestPreviewAsync(2);
        Require(padded[0].Caption == "Padded" && padded[1].Caption == "Padded",
            "Preview trims the padded shared caption before staging.");
        pane.CompleteMediaLibraryAction(baseChat.Id,
            [new MediaLibraryStagedItem("image:1", beachDraft.Id), new MediaLibraryStagedItem("video:2", clipDraftAgain.Id)],
            MediaLibraryAction.Preview, true);
        await SettleAsync(window);
        await OpenReviewAsync([beachDraft.Id, clipDraftAgain.Id]);
        Require(ReviewCaption("Beach.png").Text == "Padded",
            "Review shows the normalized footer caption on the first item.");
        await ClickAsync(ReviewButton("Clip.mp4"));
        Require(ReviewCaption("Clip.mp4").Text == "Padded",
            "Review shows the normalized footer caption on the second item.");
        await ClickAsync(ReviewButton("Back"));
        box = CaptionBox();
        Require(box.Text == "Padded" && box.PlaceholderText == "Caption for all selected",
            "Returning from review shows the normalized common caption instead of raw padding.");
        box.Text = new string('x', AttachmentDraft.MaxCaptionBytes + 1);
        await SettleAsync(window);
        Require(PickerLimitNoteVisible("1 byte over limit"),
            "An overlong picker caption shows the excess inline while typing.");
        Require(Math.Abs(Named("Review 2 selected media").Bounds.Height - 48) < 0.5 &&
                Math.Abs(Named("Send 2 selected media").Bounds.Height - 48) < 0.5,
            "The picker footer buttons keep their height while the excess note is visible.");
        Capture(window, captures, "picker-caption-overlimit.png");
        box.Text = "Final";
        await SettleAsync(window);
        Require(!PickerLimitNoteVisible("1 byte over limit"),
            "Shortening the picker caption within the limit hides the inline excess note.");
        box.Text = new string('x', AttachmentDraft.MaxCaptionBytes + 1);
        await SettleAsync(window);
        selections = null;
        requestedAction = null;
        attachmentError = null;
        await ClickAsync(Named("Review 2 selected media"));
        Require(requestedAction is null && attachmentError == "That caption is too long." &&
                Named("Review 2 selected media").IsEnabled,
            "An overlong picker caption is rejected before requesting review or staging anything.");
        selections = null;
        requestedAction = null;
        attachmentError = null;
        await ClickAsync(Named("Send 2 selected media"));
        Require(requestedAction is null && attachmentError == "That caption is too long." &&
                Named("Send 2 selected media").IsEnabled,
            "An overlong picker caption is rejected before requesting Send.");
        Require(pane.CloseTransientSearch(), "Back closes the picker after the caption checks.");
        pane.ClearPrivateText();
        window.Width = 1040;
        window.Height = 720;
    }
    private static async Task ExerciseReviewAndProfileActionsAsync(MainWindow window, string? captures)
    {
        window.Width = 410;
        window.Height = 780;
        var host = new Grid { Width = 360, Height = 480, Background = Brushes.Black, ClipToBounds = true };
        var page = new Border { Background = Brushes.DarkSlateBlue, Child = new TextBlock { Text = "Song" } };
        var currentOffset = new TranslateTransform();
        page.RenderTransform = currentOffset;
        var peekOffset = new TranslateTransform();
        var peek = new Border
        {
            IsHitTestVisible = false, IsVisible = false, ClipToBounds = true, RenderTransform = peekOffset
        };
        int? committed = null;
        var pager = new HorizontalSwipePager(host, peek, currentOffset, peekOffset, 2, 3,
            () => true, null,
            index => new Border { Background = Brushes.DarkSlateGray, Child = new TextBlock { Text = $"Page {index}" } },
            direction => committed = direction, reduceMotion: false);
        window.SetView(host);
        await SettleAsync(window);
        var pointer = new Pointer(401, PointerType.Touch, true);
        var start = host.TranslatePoint(new Point(80, 240), window)!.Value;
        TouchPress(host, window, pointer, start);
        Require(pager.IsInteracting, "A pager press marks the control as interacting before movement.");
        TouchMove(host, window, pointer, start + new Vector(140, 0));
        Require(pager.IsDragging && currentOffset.X > 100 && pager.IsPeeking && pager.PeekContent is Border,
            "Dragging right from the audio page follows the finger and reveals the adjacent photo.");
        TouchRelease(host, window, pointer, start + new Vector(140, 0));
        for (int i = 0; i < 40 && committed is null; i++) await Task.Delay(20);
        Require(committed == -1 && !pager.IsInteracting,
            "The reverse swipe from audio commits to the previous item and releases interaction state.");
        committed = null;
        var cancelPointer = new Pointer(402, PointerType.Touch, true);
        TouchPress(host, window, cancelPointer, start);
        TouchMove(host, window, cancelPointer, start - new Vector(140, 0));
        TouchMove(host, window, cancelPointer, start - new Vector(18, 0));
        TouchRelease(host, window, cancelPointer, start - new Vector(18, 0));
        await Task.Delay(260);
        Require(committed is null && Math.Abs(currentOffset.X) < 0.5 && !pager.IsPeeking && !pager.IsInteracting,
            "A reversed short pager drag cancels and settles without switching pages.");
        var flickPointer = new Pointer(404, PointerType.Touch, true);
        TouchPress(host, window, flickPointer, start);
        TouchMove(host, window, flickPointer, start + new Vector(44, 0), timestamp: 80);
        TouchRelease(host, window, flickPointer, start + new Vector(44, 0), timestamp: 105);
        for (int i = 0; i < 40 && committed is null; i++) await Task.Delay(20);
        Require(committed == -1, "A fast short flick commits using release velocity.");
        committed = null;
        currentOffset.X = 0;
        var catchPointer = new Pointer(405, PointerType.Touch, true);
        TouchPress(host, window, catchPointer, start);
        TouchMove(host, window, catchPointer, start - new Vector(140, 0));
        TouchMove(host, window, catchPointer, start - new Vector(18, 0));
        TouchRelease(host, window, catchPointer, start - new Vector(18, 0));
        var tapPointer = new Pointer(406, PointerType.Touch, true);
        TouchPress(host, window, tapPointer, start);
        TouchRelease(host, window, tapPointer, start);
        await Task.Delay(260);
        Require(committed is null && Math.Abs(currentOffset.X) < 0.5 && !pager.IsInteracting,
            "A tap that catches a settle-back returns the page home instead of stranding it off-centre.");

        var reducedHost = new Grid { Width = 360, Height = 480, Background = Brushes.Black };
        var reducedPage = new Border { Background = Brushes.DarkSlateBlue };
        var reducedCurrent = new TranslateTransform();
        reducedPage.RenderTransform = reducedCurrent;
        var reducedPeek = new Border { IsHitTestVisible = false, RenderTransform = new TranslateTransform() };
        int? reducedCommit = null;
        var reducedPager = new HorizontalSwipePager(reducedHost, reducedPeek, reducedCurrent,
            (TranslateTransform)reducedPeek.RenderTransform, 2, 3, () => true, null, _ => new Border(),
            direction => reducedCommit = direction, reduceMotion: true);
        window.SetView(reducedHost);
        await SettleAsync(window);
        var reducedPointer = new Pointer(403, PointerType.Touch, true);
        var reducedStart = reducedHost.TranslatePoint(new Point(80, 240), window)!.Value;
        TouchPress(reducedHost, window, reducedPointer, reducedStart);
        TouchMove(reducedHost, window, reducedPointer, reducedStart + new Vector(120, 0));
        Require(Math.Abs(reducedCurrent.X) < 0.01 && !reducedPager.IsPeeking,
            "Reduced motion skips drag translation and adjacent preview movement.");
        TouchRelease(reducedHost, window, reducedPointer, reducedStart + new Vector(120, 0));
        Require(reducedCommit == -1 && !reducedPager.IsInteracting,
            "Reduced motion switches pages immediately on release without a settling phase.");

        string peerId = new string('b', 64);
        var friend = new FriendEntry(peerId, "Mira", "mira", "M", FriendTrustState.Verified,
            "fixture-fingerprint", null, true);
        var profileChat = MakeChat("mira", "Mira", []) with { PeerAccountId = peerId };
        var inspector = new ContactInspectorView();
        string? voiceCall = null, videoCall = null;
        inspector.CallRequested += id => voiceCall = id;
        inspector.VideoCallRequested += id => videoCall = id;
        inspector.ShowContact(friend, profileChat);
        inspector.SetCallAccess(true, video: true);
        window.SetView(inspector);
        await SettleAsync(window);
        var darkAvatar = inspector.GetVisualDescendants().OfType<Border>()
            .Single(b => AutomationProperties.GetName(b) == "Mira avatar");
        Color stableColor = ((ISolidColorBrush)darkAvatar.Background!).Color;
        Capture(window, captures, "profile-call-actions.png");
        UiTheme.Apply(UiTheme.Snow);
        window.SetView(inspector);
        await SettleAsync(window);
        var snowAvatar = inspector.GetVisualDescendants().OfType<Border>()
            .Single(b => AutomationProperties.GetName(b) == "Mira avatar");
        Require(((ISolidColorBrush)snowAvatar.Background!).Color == stableColor,
            "Avatar colour stays tied to account identity across a live theme switch.");
        Capture(window, captures, "profile-call-actions-snow.png");
        UiTheme.Apply(UiTheme.Obsidian);
        window.SetView(inspector);
        await SettleAsync(window);
        var voiceButton = inspector.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Voice call");
        var videoButton = inspector.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Video call");
        Require(voiceButton.Width == 48 && voiceButton.Height == 48 && videoButton.Width == 48 &&
                videoButton.Height == 48 && voiceButton.CornerRadius == new CornerRadius(14) &&
                videoButton.CornerRadius == new CornerRadius(14),
            "Profile voice and video actions are matching larger rounded-square buttons.");
        var voiceX = voiceButton.TranslatePoint(default, inspector)!.Value.X;
        var videoX = videoButton.TranslatePoint(default, inspector)!.Value.X;
        Require(videoX > voiceX, "Profile voice and video buttons sit side by side.");
        voiceButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        videoButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(voiceCall == profileChat.Id && videoCall == profileChat.Id,
            "Profile call buttons raise their exact call actions.");
        inspector.SetCallAccess(true, video: false);
        Require(inspector.GetVisualDescendants().OfType<Button>()
                .Any(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Voice call") &&
                !inspector.GetVisualDescendants().OfType<Button>()
                    .Any(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Video call"),
            "A host without video capture exposes voice only instead of a fake camera action.");

        inspector.ShowContact(friend, profileChat);
        var avatar = inspector.GetVisualDescendants().OfType<Border>()
            .Single(b => AutomationProperties.GetName(b) == "Mira avatar");
        Require(avatar.Width >= 96 && avatar.Height >= 96 && avatar.Background is ISolidColorBrush,
            "The profile avatar is large including its initials fallback.");
        Color avatarInk = ((ISolidColorBrush)AvatarVisual.Foreground(friend.Id)).Color;
        Require(ContrastRatio(stableColor, avatarInk) >= 4.5,
            "The identity-derived avatar background keeps initials readable.");
        inspector.ShowContact(friend with { DisplayName = "Renamed Person" }, profileChat);
        avatar = inspector.GetVisualDescendants().OfType<Border>()
            .Single(b => AutomationProperties.GetName(b) == "Renamed Person avatar");
        Require(((ISolidColorBrush)avatar.Background!).Color == stableColor &&
                inspector.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "RP"),
            "Avatar colour stays tied to account identity across display-name changes and updates initials.");
        Require(AvatarVisual.Initials("😀 Mira", null) == "😀M" && AvatarVisual.Initials("e\u0301clair", null) == "E\u0301",
            "Avatar initials keep whole text elements for emoji and combining marks.");
        string? unblockedContact = null;
        inspector.UnblockRequested += id => unblockedContact = id;
        inspector.ShowContact(friend with { Trust = FriendTrustState.Blocked }, profileChat with { Trust = FriendTrustState.Blocked });
        var unblockButton = inspector.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Unblock");
        Require(unblockButton.IsEnabled &&
                !inspector.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Block"),
            "A blocked contact profile offers an enabled Unblock action instead of a dead Block row.");
        unblockButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(unblockedContact == peerId, "Unblock raises the unblock request for that contact.");
        inspector.ShowContact(friend, profileChat);

        var pane = new ChatPane();
        pane.SetMessagingAccess(true, false, true);
        window.SetView(pane);
        await SettleAsync(window);
        pane.LoadConversation(profileChat, "", null, true);
        pane.SetCallAccess(true, video: true);
        await SettleAsync(window);
        var headerVoice = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Voice call");
        var headerVideo = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Video call");
        Require(headerVoice.Width == 40 && headerVoice.Height == 40 && headerVideo.Width == 40 &&
                headerVoice.CornerRadius == new CornerRadius(8) && headerVideo.CornerRadius == new CornerRadius(8) &&
                headerVoice.Background is ISolidColorBrush voiceInk && voiceInk.Color.A == 0 &&
                headerVideo.Background is ISolidColorBrush videoInk && videoInk.Color.A == 0 &&
                !headerVoice.Classes.Contains("active") && !headerVideo.Classes.Contains("active"),
            "Chat header call actions stay quiet transparent icon buttons; only the profile uses filled call tiles.");
        Capture(window, captures, "chat-call-actions.png");
        ConversationEntry? requestedVideoChat = null;
        pane.VideoCallRequested += entry => requestedVideoChat = entry;
        headerVideo.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(requestedVideoChat?.Id == profileChat.Id, "The chat camera button requests a video call.");
        pane.SetCallAccess(true, video: false);
        Require(!pane.GetVisualDescendants().OfType<Button>()
                .Any(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Video call"),
            "The chat camera button hides when the host cannot start video.");
        pane.ClearPrivateText();
        window.Width = 1040;
        window.Height = 720;
        await SettleAsync(window);
    }
    private static async Task ExerciseAsync(MainWindow window, string? captures, string? focus = null)
    {
        if (focus is not null)
        {
            switch (focus)
            {
                case "devices":
                    await ExerciseDeviceLimitAsync(window, captures);
                    return;
                case "gestures":
                    await ExerciseChatSelectionAsync(window, captures);
                    await ExerciseChatSwipeBackAsync(window, captures);
                    await ExerciseTabSwipeAsync(window, captures);
                    await ExercisePagerCatchAsync(window);
                    await ExerciseMomentumCatchAsync(window);
                    await ExerciseSwipeDismissalAsync(window);
                    await ExerciseHistoryTouchAsync(window);
                    return;
                case "chat-navigation":
                    await ExerciseChatNavigationAsync(window, captures);
                    return;
                case "expired-session":
                    await ExerciseExpiredSessionAsync(window);
                    return;
                case "contacts":
                    await ExerciseContactsAsync(window, captures);
                    return;
                case "pin-gate":
                    await ExercisePinGateKeepsPromptsBehindItAsync(window);
                    return;
                case "mobile-mixed-review":
                    await ExerciseMobileMixedReviewPagingAsync(window, captures);
                    return;
                case "picker-captions":
                    await ExercisePickerCaptionStateAsync(window, captures);
                    return;
                case "gallery":
                    foreach (var theme in new[] { UiTheme.Snow, UiTheme.Obsidian })
                    {
                        UiTheme.Apply(theme);
                        await ExerciseMediaLibraryAsync(window, captures is null ? null : Path.Combine(captures, theme));
                    }
                    await ExerciseMediaLibraryAlbumsAsync(window, captures);
                    return;
                case "picker-albums":
                    await ExerciseMediaLibraryAlbumsAsync(window, captures);
                    return;
                case "attachment-previews":
                    await ExerciseAttachmentPreviewsAsync(window, captures);
                    return;
                case "list-search":
                    await ExerciseMessageSearchAsync(window);
                    await ExerciseLargeListAsync(window);
                    return;
                case "lazy-history":
                    await ExerciseLazyHistoryAsync(window, captures);
                    return;
                case "composer-input":
                    await ExerciseComposerInputAsync(window);
                    return;
                case "attachment-send-bridge":
                    await ExerciseAttachmentSendBridgeAsync(window);
                    return;
                case "viewer-state":
                    await ExerciseViewerStateAsync(window, captures);
                    await ExerciseViewerTextFollowsItemAsync(window);
                    await ExerciseViewerUncachedSwipeAsync(window);
                    await ExerciseViewerKeyboardAsync(window);
                    await ExerciseImagePreviewAsync(window, captures);
                    return;
                case "attachment-export":
                    await ExerciseHostLockExportAsync(window, captures);
                    return;
                case "mobile-audio-review":
                    await ExerciseMobileAudioReviewAsync(window, captures);
                    return;
                case "send-drafts":
                    await ExerciseSendDraftGuardsAsync(window);
                    return;
                case "sign-in":
                    await ExerciseSignInAsync(window, captures);
                    return;
                case "profile-recovery":
                    await ExerciseLocalProfileAndRecoveryAsync(window);
                    return;
                case "profile-save-state":
                    await ExerciseProfileOverlayDismissGuardAsync(window);
                    await ExerciseEditProfileSaveStateAsync(window);
                    return;
                case "enrollment-names":
                    await ExerciseEnrollmentNamesAsync(window, captures);
                    return;
                case "account-lifecycle":
                    await ExerciseMilestone1AccountLifecycleAsync(window, captures);
                    return;
                case "open-workspace-erase":
                    await ExerciseOpenWorkspaceEraseAsync(window);
                    return;
                case "contact-picture-bounds":
                    ExerciseContactPictureBounds();
                    return;
                case "observed-ui-polish":
                    await ExerciseObservedUiPolishAsync(window, captures);
                    return;
                case "qr-profile-ux":
                    await ExerciseQrProfileAndAuditAsync(window, captures);
                    return;
                case "chat-wallpaper":
                    await ExerciseChatWallpaperAsync(window, captures);
                    return;
                case "android-fullscreen":
                    await ExerciseAndroidFullscreenAsync(window, captures);
                    return;
                default:
                    throw new ArgumentException($"Unknown focused check '{focus}'.");
            }
        }
        await ExerciseChatSwipeBackAsync(window, captures);
        await ExerciseTabSwipeAsync(window, captures);
        await ExerciseQrProfileAndAuditAsync(window, captures);
        await ExerciseChatSelectionAsync(window, captures);
        await ExerciseChatWallpaperAsync(window, captures);
        await ExerciseAndroidFullscreenAsync(window, captures);
        await ExercisePagerCatchAsync(window);
        await ExerciseMomentumCatchAsync(window);
        await ExerciseSwipeDismissalAsync(window);
        await ExerciseHistoryTouchAsync(window);
        await ExerciseExpiredSessionAsync(window);
        await ExerciseContactsAsync(window, captures);
        await ExerciseEntryAsync(window, captures);
        await ExerciseSignInAsync(window, captures);
        await ExerciseEnrollmentNamesAsync(window, captures);
        await ExerciseReportFixesAsync(window, captures);
        await ExerciseCallSurfaceAsync(window, captures);
        await ExerciseCompactCallBannerAsync(window, captures);
        await ExerciseMediaBarAsync(window, captures);
        await ExerciseStatusBannerAsync(window, captures);
        await ExerciseAudioCardActionAsync(window, captures);
        await ExerciseAlbumBubblesAsync(window, captures);
        await ExerciseMixedMediaViewerAsync(window, captures);
        await ExerciseViewerStateAsync(window, captures);
        await ExerciseViewerTextFollowsItemAsync(window);
        await ExerciseViewerUncachedSwipeAsync(window);
        await ExerciseMessageSearchAsync(window);
        await ExerciseLargeListAsync(window);
        await ExerciseMobileAudioReviewAsync(window, captures);
        await ExerciseMobileMixedReviewPagingAsync(window, captures);
        await ExerciseAlbumAudioOrderingAsync(window, captures);
        await ExerciseLazyHistoryAsync(window, captures);
        await ExerciseChatNavigationAsync(window, captures);
        await ExerciseAttachmentPreviewsAsync(window, captures);
        await ExerciseAttachmentSendBridgeAsync(window);
        await ExerciseMediaLibraryAsync(window, captures);
        await ExercisePickerCaptionStateAsync(window, captures);
        await ExerciseMediaLibraryAlbumsAsync(window, captures);
        await ExerciseReviewAndProfileActionsAsync(window, captures);
        await ExerciseInteractionPolishAsync(window, captures);
        await ExerciseEmojiBubblesAsync(window, captures);
        await ExercisePendingSendsAsync(window, captures);
        await ExerciseNotificationsAsync(window, captures);
        await ExercisePrivacyAsync(window, captures);
        await ExerciseObservedUiPolishAsync(window, captures);
        await ExerciseVoiceNoteAsync(window, captures);
        await ExerciseImagePreviewAsync(window, captures);
        await ExerciseHostLockExportAsync(window, captures);
        await ExerciseSendDraftGuardsAsync(window);
        await ExerciseLocalProfileAndRecoveryAsync(window);
        await ExerciseProfileOverlayDismissGuardAsync(window);
        await ExerciseEditProfileSaveStateAsync(window);
        await ExerciseMilestone1AccountLifecycleAsync(window, captures);
        await ExercisePinGateKeepsPromptsBehindItAsync(window);
        await ExerciseOpenWorkspaceEraseAsync(window);
        ExerciseContactPictureBounds();
        await ExerciseThemeAsync(window, captures);
        var defaultPicker = new MediaPicker(_ => { }, 340);
        window.SetView(defaultPicker);
        await SettleAsync(window);
        Require(defaultPicker.GetVisualDescendants().OfType<TextBox>().Any(b => AutomationProperties.GetName(b) == "Search emoji"),
            "Emoji search is visible without preview features.");
        Require(!defaultPicker.GetVisualDescendants().OfType<Button>().Any(b =>
            AutomationProperties.GetName(b) is "GIFs" or "Stickers"),
            "The default picker only exposes available media.");
        window.Width = 1120;
        window.Height = 740;
        await SettleAsync(window);
        var messages = Enumerable.Range(0, 100_000).Select(i => new MessageEntry(
            $"message-{i}", i % 2 == 0 ? "Mira" : "You",
            i == 42 ? "A unique local search result" : $"Message {i}: " + new string('x', i % 150),
            "12:30", i % 2 != 0, false, MessageDeliveryState.Delivered, "16 December")).ToArray();
        var chat = MakeChat("mira", "Mira", messages);
        var other = MakeChat("ren", "Ren", []);
        var pane = new ChatPane();
        pane.SetLocalWorkspace();
        window.SetView(pane);
        await SettleAsync(window);

        var timer = Stopwatch.StartNew();
        pane.LoadConversation(chat, "First draft", null, false);
        await SettleAsync(window);
        timer.Stop();
        var list = pane.GetVisualDescendants().OfType<ItemsControl>()
            .Single(c => c.ItemsPanelRoot is VirtualizingStackPanel);
        Require(list.ItemCount == messages.Length, "Every message remains addressable.");
        Require(pane.CaptureHistoryPosition().FollowLatest && list.ContainerFromIndex(messages.Length - 1) is not null,
            "Opening a conversation follows its latest message.");
        int realized = list.GetRealizedContainers().Count();
        Require(realized > 0 && realized < 200, $"Virtualization realized {realized} controls.");
        Console.WriteLine($"100,000 messages: {realized} realized controls; fixture settle {timer.ElapsedMilliseconds} ms (includes 100 ms delay).");

        var composer = pane.GetVisualDescendants().OfType<TextBox>()
            .Single(b => AutomationProperties.GetName(b) == "Message");
        composer.SelectionStart = 0;
        composer.SelectionEnd = 5;
        pane.LoadConversation(chat with { StatusNote = "Checking connection" }, "First draft", pane.CaptureHistoryPosition(), false);
        Require(composer.SelectionStart == 0 && composer.SelectionEnd == 5, "Refresh must retain editor selection.");

        pane.ToggleSearch();
        var search = pane.GetVisualDescendants().OfType<TextBox>()
            .Single(b => AutomationProperties.GetName(b) == "Search in conversation");
        search.Text = "unique local search result";
        await SettleAsync(window);
        Require(list.ContainerFromIndex(42) is not null, "Search must realize an off-screen result.");
        var anchor = pane.CaptureHistoryPosition();
        var appended = chat with { Messages = [.. messages, new MessageEntry("new", "Mira", "New arrival", "12:31", false, false, MessageDeliveryState.Delivered, "16 December")] };
        pane.LoadConversation(appended, "First draft", anchor, false);
        await SettleAsync(window);
        Require(search.Text == "unique local search result", "Incoming message must not reset search.");
        Require(list.ContainerFromIndex(42) is not null, "Incoming message must not move away from the search result.");
        var restored = pane.CaptureHistoryPosition();
        Require(anchor.MessageId == restored.MessageId && Math.Abs(anchor.Top - restored.Top) <= 2,
            $"History anchor changed: {anchor} -> {restored}.");
        Console.WriteLine($"Append anchor: {anchor.MessageId}, residual {Math.Abs(anchor.Top - restored.Top):F2} units.");

        pane.LoadConversation(other, "Second draft", null, false);
        await SettleAsync(window);
        Require(composer.Text == "Second draft" && search.Text == "", "Switching chats must isolate text and search.");
        Require(!composer.CanUndo, "Undo must not expose another conversation's draft.");
        pane.ClearPrivateText();
        await SettleAsync(window);
        Require(string.IsNullOrEmpty(composer.Text) && list.ItemCount == 0, "Lock must clear timeline and editor.");

        pane.LoadConversation(other, "Keyboard draft", null, false);
        await SettleAsync(window);
        composer.CaretIndex = composer.Text!.Length;
        composer.SelectionStart = composer.SelectionEnd = composer.CaretIndex;
        var enter = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter };
        composer.RaiseEvent(enter);
        Require(enter.Handled && composer.Text == "Keyboard draft",
            "Enter reserves send even when sending is unavailable; never inserts a newline.");
        var shiftEnter = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = KeyModifiers.Shift
        };
        composer.RaiseEvent(shiftEnter);
        Require(composer.Text!.EndsWith("\n", StringComparison.Ordinal), "Shift+Enter inserts a newline.");

        pane.LoadConversation(other, "hello world", null, false);
        await SettleAsync(window);
        var emojiButton = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Insert emoji");
        composer.SelectionStart = 6;
        composer.SelectionEnd = 11;
        var picker = (Flyout)emojiButton.Flyout!;
        var pickerTimer = Stopwatch.StartNew();
        picker.ShowAt(emojiButton);
        await SettleAsync(window);
        Require(composer.SelectionStart == 6 && composer.SelectionEnd == 11,
            "Opening the emoji picker restores the composer selection captured before focus moved.");
        pickerTimer.Stop();
        Require(MediaPicker.CatalogCount == 4495, "Entire pinned OpenMoji repertoire is indexed.");
        Console.WriteLine($"OpenMoji picker first open: {pickerTimer.ElapsedMilliseconds} ms including 100 ms fixture delay.");
        var media = (MediaPicker)picker.Content!;
        var all = media.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "All emoji");
        all.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        var emojiRows = media.GetVisualDescendants().OfType<ItemsControl>()
            .Single(c => c.ItemsPanelRoot is VirtualizingStackPanel);
        int emojiRealized = emojiRows.GetRealizedContainers().Count();
        Require(emojiRows.ItemCount < 643 && emojiRealized > 0 && emojiRealized < 20,
            "The wide picker fits more columns and realizes only visible rows.");
        var presenter = media.GetVisualAncestors().OfType<FlyoutPresenter>().First();
        var gridRight = media.TranslatePoint(new Point(media.Bounds.Width, 0), presenter)!.Value.X;
        Require(gridRight <= presenter.Bounds.Width + 0.5, "The picker fits within its flyout.");
        Console.WriteLine($"OpenMoji: {MediaPicker.CatalogCount} catalog entries, {emojiRows.ItemCount} virtual rows, {emojiRealized} realized.");
        var emojiSearch = media.GetVisualDescendants().OfType<TextBox>().Single(b => AutomationProperties.GetName(b) == "Search emoji");
        emojiSearch.Focus();
        emojiSearch.Text = "goldfish";
        await SettleAsync(window);
        var extra = media.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Goldfish");
        extra.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(composer.Text == "hello world", "Private-use icons cannot be sent as text.");
        emojiSearch.Text = "grinning face";
        await SettleAsync(window);
        Require(media.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Grinning face"), "Full-catalog search works.");
        emojiSearch.Text = "";
        media.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Smileys")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        for (int i = 0; i < 40 && !((Control)picker.Content!).GetVisualDescendants().OfType<Button>()
            .Any(b => AutomationProperties.GetName(b) == "Grinning face"); i++)
            await Task.Delay(20);
        CaptureControl((Control)picker.Content!, captures, "emoji-picker.png");
        var smile = ((Control)picker.Content!).GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Grinning face");
        smile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(composer.Text == "hello 😀", $"Emoji replaces the draft selection after using search. Draft was '{composer.Text}'.");
        Require(picker.IsOpen, "Picker remains open after insertion.");
        smile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(composer.Text == "hello 😀😀" && picker.IsOpen && composer.IsFocused,
            "Repeated emoji insertion keeps the picker open and the composer focused.");
        // The glyph goes in exactly where the caret is, and typing continues after it.
        composer.CaretIndex = 5;
        composer.SelectionStart = composer.SelectionEnd = 5;
        await SettleAsync(window);
        smile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(composer.Text == "hello\U0001F600 \U0001F600\U0001F600" && composer.CaretIndex == 7,
            $"An emoji lands at the caret. Draft was '{composer.Text}', caret {composer.CaretIndex}.");
        Require(composer.IsFocused && picker.IsOpen, "Inserting at the caret leaves the picker open with the composer focused.");
        media.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Recent")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(emojiRows.ItemCount == 1 && media.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Grinning face"), "Successful emoji insertion creates a unique recent entry.");
        composer.Text = new string('a', 8191);
        composer.CaretIndex = composer.Text.Length;
        composer.SelectionStart = composer.SelectionEnd = composer.CaretIndex;
        await SettleAsync(window);
        smile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(composer.Text.Length == 8191, "Emoji must respect UTF-8 budget.");
        pane.LoadConversation(chat, "Separate draft", null, false);
        smile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(composer.Text == "Separate draft", "Stale emoji choice cannot change another draft.");
        pane.SetMessagingAccess(true, false, true);
        pane.LoadConversation(other with { PeerAccountId = new string('a', 64) }, "Send 😀", null, false);
        string? sentEmojiDraft = null;
        pane.SendRequested += (_, text, _) => sentEmojiDraft = text;
        picker.ShowAt(emojiButton);
        composer.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Require(sentEmojiDraft == "Send 😀" && picker.IsOpen && composer.IsFocused, "Enter sends the draft and keeps the picker open with the caret in the input.");
        pane.ClearPrivateText();

        var states = other with { Messages =
        [
            new MessageEntry("edited", "Ren", "Corrected text", "12:32", false, false,
                MessageDeliveryState.Delivered, IsEdited: true, Reactions: ["👍", "👍", "🤍"]),
            new MessageEntry("withdrawn", "Ren", "Must never be displayed", "12:33", false, false,
                MessageDeliveryState.Delivered, IsWithdrawn: true)
        ] };
        pane.LoadConversation(states, "", null, false);
        await SettleAsync(window);
        var stateText = pane.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
        Require(stateText.Contains("Edited · 12:32") && stateText.Contains("👍") && stateText.Contains("🤍") && stateText.Contains("3"),
            "Authoritative edited and reaction states render.");
        Require(stateText.Contains("Message deleted") && !stateText.Contains("Must never be displayed"),
            "A withdrawn message shows the same wording as the chat list and does not render its body.");
        var withdrawn = pane.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Tag is MessageEntry m && m.Id == "withdrawn");
        Require(!(AutomationProperties.GetName(withdrawn) ?? "").Contains("Must never be displayed"), "Withdrawn content must not enter accessibility name.");
        Require(!withdrawn.ContextMenu!.Items.OfType<MenuItem>().Any(m => Equals(m.Header, "Copy")), "Withdrawn content cannot be copied.");
        var editedBubble = pane.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Tag is MessageEntry m && m.Id == "edited");
        var reactionBadge = pane.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, "edited"));
        var timestamp = editedBubble.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Edited · 12:32");
        Require(reactionBadge.TranslatePoint(default, pane)!.Value.Y > timestamp.TranslatePoint(default, pane)!.Value.Y,
            "The badge sits below the timestamp.");
        Capture(window, captures, "message-states.png");
        var reacted = states with { Messages = [states.Messages[0] with
        {
            Reactions = ["👍", "👍", "🤍", "❤️"],
            OwnReaction = "❤️"
        }, states.Messages[1]] };
        pane.LoadConversation(reacted, "", pane.CaptureHistoryPosition(), false);
        await SettleAsync(window);
        Require(withdrawn.IsAttachedToVisualTree(), "A reaction update keeps the neighboring bubble attached.");
        var updatedBadge = pane.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, "edited"));
        Require(AutomationProperties.GetName(updatedBadge) == "4 reactions", "The updated reaction count renders.");
        pane.LoadConversation(reacted with { Messages = [reacted.Messages[0] with
        {
            Reactions = reacted.Messages[0].Reactions!.ToArray()
        }, reacted.Messages[1]] }, "", pane.CaptureHistoryPosition(), false);
        await SettleAsync(window);
        Require(updatedBadge.IsAttachedToVisualTree(), "Reading the same reactions again keeps the badge attached.");
        pane.LoadConversation(states, "", pane.CaptureHistoryPosition(), false);
        await SettleAsync(window);
        editedBubble = pane.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Tag is MessageEntry m && m.Id == "edited");
        var touchTarget = editedBubble.TranslatePoint(new Point(20, editedBubble.Bounds.Height / 2), window)!.Value;
        var verticalPointer = new Pointer(102, PointerType.Touch, true);
        TouchPress(editedBubble, window, verticalPointer, touchTarget);
        TouchMove(editedBubble, window, verticalPointer, touchTarget + new Vector(2, 80));
        TouchRelease(editedBubble, window, verticalPointer, touchTarget + new Vector(2, 80));
        Require(!pane.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible &&
            AutomationProperties.GetName(b) == "Cancel reply"), "Vertical movement does not trigger reply.");
        var replyPointer = new Pointer(103, PointerType.Touch, true);
        TouchPress(editedBubble, window, replyPointer, touchTarget);
        TouchMove(editedBubble, window, replyPointer, touchTarget + new Vector(-80, 2));
        var captured = replyPointer.Captured as Control ?? editedBubble;
        TouchRelease(captured, window, replyPointer, touchTarget + new Vector(-80, 2));
        await SettleAsync(window);
        Require(pane.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible &&
            AutomationProperties.GetName(b) == "Cancel reply"), "Reply composer opens for a valid message.");
        Capture(window, captures, "reply-composer.png");
        pane.LoadConversation(chat, "", null, false);
        await SettleAsync(window);
        Require(!pane.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible &&
            AutomationProperties.GetName(b) == "Cancel reply"), "Other chat cannot inherit reply selection.");
        pane.LoadConversation(states, "", null, false);
        await SettleAsync(window);
        Require(pane.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible &&
            AutomationProperties.GetName(b) == "Cancel reply"), "Returning to chat preserves its reply selection.");
        var invalidated = states with { Messages = [states.Messages[0] with { IsWithdrawn = true, Body = "Should not be visible" }, states.Messages[1]] };
        pane.LoadConversation(invalidated, "", null, false);
        await SettleAsync(window);
        Require(pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
            t.Text == "Message unavailable"), "Withdrawn reply target is explicitly invalidated.");
        pane.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Cancel reply")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(!pane.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible &&
            AutomationProperties.GetName(b) == "Cancel reply"), "Reply cancel clears unavailable target.");
        pane.LoadConversation(states, "", null, false);
        await SettleAsync(window);
        foreach (string id in new[] { "edited", "withdrawn" })
        {
            var message = pane.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Tag is MessageEntry m && m.Id == id);
            message.ContextMenu!.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Select messages"))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        }
        IReadOnlyList<string>? selectedIds = null;
        pane.DeleteMessagesRequested += (_, ids) => selectedIds = ids;
        var selectionDelete = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Delete for me"));
        var selectionText = pane.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.IsEffectivelyVisible && t.Text == "2 selected");
        var selectionDeleteCenter = selectionDelete.TranslatePoint(default, pane)!.Value.Y + selectionDelete.Bounds.Height / 2;
        var selectionTextCenter = selectionText.TranslatePoint(default, pane)!.Value.Y + selectionText.Bounds.Height / 2;
        Require(Math.Abs(selectionDeleteCenter - selectionTextCenter) <= 12 && selectionDelete.Classes.Contains("danger"),
            "Selection bar stays on one compact row with a distinct destructive action.");
        selectionDelete.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(selectedIds?.Order().SequenceEqual(new[] { "edited", "withdrawn" }) == true, "Selection keeps message IDs in the current chat.");
        Require(pane.CloseTransientSearch(), "Back exits message selection.");
        Require(!pane.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && Equals(b.Content, "Delete for me")),
            "Selection controls close after cancel.");
        var savable = states with { Messages = [states.Messages[0] with { CanSave = true }, states.Messages[1]] };
        pane.LoadConversation(savable, "", null, false);
        await SettleAsync(window);
        var saveBubble = pane.GetVisualDescendants().OfType<Border>().Single(b => b.Tag is MessageEntry m && m.Id == "edited");
        bool saveRequested = false;
        pane.SaveMessageRequested += (_, m) => saveRequested = m.Id == "edited";
        saveBubble.ContextMenu!.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Save to Saved messages"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Require(saveRequested, "Saving a message requests a copy in Saved Messages.");
        var linkChat = states with { Messages =
        [
            new MessageEntry("safe-link", "Ren", "Read https://example.com/page", "12:34", false, false, MessageDeliveryState.Delivered),
            new MessageEntry("unsafe-link", "Ren", "https://localhost/", "12:35", false, false, MessageDeliveryState.Delivered)
        ] };
        pane.LoadConversation(linkChat, "", null, false);
        await SettleAsync(window);
        IReadOnlyList<Uri>? reviewedLinks = null;
        pane.ReviewLinksRequested += links => reviewedLinks = links;
        var reviewLink = pane.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Review link"));
        reviewLink.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(reviewedLinks?.Single().AbsoluteUri == "https://example.com/page", "Only reviewed HTTPS links reach the confirmation flow.");
        var cursor = new MessageCursor(100, 5, "history-current");
        var olderCursor = new MessageCursor(90, 1, "history-older");
        var historyChat = states with
        {
            Messages = [new MessageEntry("history-current", "Ren", "Current", "12:34", false, false,
                MessageDeliveryState.Delivered, Cursor: cursor)], HasOlderMessages = true
        };
        MessageCursor? requestedPage = null, requestedMatch = null;
        string? searched = null;
        void Page(string _, MessageCursor c, bool older) { if (older) requestedPage = c; }
        void Search(string _, string term) => searched = term;
        void Target(string _, MessageCursor c) => requestedMatch = c;
        pane.HistoryPageRequested += Page;
        pane.HistorySearchRequested += Search;
        pane.SearchTargetRequested += Target;
        pane.LoadConversation(historyChat, "", null, false);
        await SettleAsync(window);
        Require(requestedPage == cursor, "A short history page requests older messages from the edge.");
        Require(!pane.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && b.Content is string label &&
            label.StartsWith("Load ", StringComparison.Ordinal)), "History paging has no manual load buttons.");
        Require(pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "Loading earlier messages"),
            "History paging shows an inline loading indicator.");
        var loadingPill = pane.GetVisualDescendants().OfType<Border>().Last(b => b.IsEffectivelyVisible && !b.IsHitTestVisible &&
            b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Loading earlier messages"));
        var pageLayers = ((Panel)loadingPill.Parent!).Children;
        Require(pageLayers.IndexOf(loadingPill) > pageLayers.IndexOf(pageLayers.OfType<ScrollViewer>().Single()),
            "The loading indicator is drawn above the messages it covers.");
        Capture(window, captures, "history-loading-indicator.png");
        pane.LoadConversation(historyChat with { HasOlderMessages = false }, "", null, false);
        pane.CompleteHistoryPage(historyChat.Id);
        await SettleAsync(window);
        Require(!pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "Loading earlier messages"),
            "The history loading indicator clears when the page completes.");
        pane.ToggleSearch();
        pane.GetVisualDescendants().OfType<TextBox>().Single(b => AutomationProperties.GetName(b) == "Search in conversation").Text = "Earlier";
        await SettleAsync(window);
        Require(searched == "Earlier", "History search requests the whole conversation.");
        pane.SetHistorySearchResults(historyChat.Id, "Earlier", new MessageSearchResults([olderCursor], false));
        Require(requestedMatch == olderCursor, "Search can navigate to a message outside the resident window.");
        pane.ToggleSearch();
        pane.HistoryPageRequested -= Page;
        pane.HistorySearchRequested -= Search;
        pane.SearchTargetRequested -= Target;
        var mixed = MediaPicker.TextRuns("hello 😀 世界 🌙").ToArray();
        Require(mixed.Count(r => r.Emoji) == 2 && string.Concat(mixed.Select(r => r.Text)) == "hello 😀 世界 🌙",
            "OpenMoji shaping preserves ordinary text and full Unicode sequences.");

        window.Width = 410;
        window.Height = 780;
        pane.ApplyPreferences(1.3, true);
        var crowded = other with { Messages =
        [
            new MessageEntry("crowded", "Ren", "Many reactions", "12:35", true, false,
                MessageDeliveryState.Delivered, IsEdited: true,
                Reactions: [.. Enumerable.Repeat("👍", 25), "🤍", "😂", "🔥", "🎉", "🙏"]),
            new MessageEntry("long", "Ren", "A longer message that wraps cleanly at larger text sizes.\nSecond line. 中文 العربية", "12:36", false, false,
                MessageDeliveryState.Delivered)
        ] };
        pane.LoadConversation(crowded, "", null, true);
        await SettleAsync(window);
        var crowdedBubble = pane.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Tag is MessageEntry m && m.Id == "crowded");
        var crowdedBadge = pane.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, "crowded"));
        var countText = crowdedBadge.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "30");
        Require(countText.Bounds.Width > 0 && crowdedBadge.Bounds.Width < crowdedBubble.Bounds.Width,
            "Reaction count fits at compact width with large text.");
        var marks = crowdedBadge.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
        Require(marks.Contains("👍") && marks.Contains("🤍") && !marks.Contains("😂") && !marks.Contains("🔥"),
            "A crowded badge shows two glyphs and the total.");
        Capture(window, captures, "compact-reactions-large-text.png");
        var attachmentChat = other with { PeerAccountId = new string('a', 64) };
        pane.SetMessagingAccess(true, false, true);
        pane.LoadConversation(attachmentChat, "draft", null, false);
        composer.SelectionStart = composer.SelectionEnd = 5;
        var plainClip = new DataTransfer();
        plainClip.Add(DataTransferItem.Create(DataFormat.Text, " 🙂"));
        await pane.PasteIntoComposerAsync(() => Task.FromResult<IAsyncDataTransfer?>(plainClip));
        Require(composer.Text == "draft 🙂", "Text paste inserts at the composer selection.");
        string? pastedText = null;
        pane.PastedTextRequested += (_, text) => pastedText = text;
        string largePaste = new('p', 1200);
        var largeClip = new DataTransfer();
        largeClip.Add(DataTransferItem.Create(DataFormat.Text, largePaste));
        await pane.PasteIntoComposerAsync(() => Task.FromResult<IAsyncDataTransfer?>(largeClip));
        Require(pastedText == largePaste && composer.Text == "draft 🙂", "Large pastes remain separate from the message draft.");

        string clipboardPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(clipboardPath, "Clipboard test file");
            var clipboardFile = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(clipboardPath))
                ?? throw new InvalidOperationException("Couldn't open the clipboard fixture.");
            string? pastedName = null;
            void AcceptFiles(ConversationEntry chat, IReadOnlyList<Avalonia.Platform.Storage.IStorageFile> files, IDisposable? transfer)
            {
                if (chat.Id == attachmentChat.Id) pastedName = files.Single().Name;
                foreach (var file in files) file.Dispose();
                transfer?.Dispose();
            }
            pane.FilesSelected += AcceptFiles;
            try
            {
                var fileClip = new DataTransfer();
                fileClip.Add(DataTransferItem.Create(DataFormat.File, clipboardFile));
                await pane.PasteIntoComposerAsync(() => Task.FromResult<IAsyncDataTransfer?>(fileClip));
                Require(pastedName == Path.GetFileName(clipboardPath) && composer.Text == "draft 🙂",
                    "A copied file enters review and preserves the composer text.");
            }
            finally { pane.FilesSelected -= AcceptFiles; }
        }
        finally { File.Delete(clipboardPath); }

        string oversized = new('x', 9000);
        string? reviewed = null;
        pane.TextAttachmentReviewRequested += (_, text) => reviewed = text;
        pane.LoadConversation(attachmentChat, oversized, null, false);
        await SettleAsync(window);
        composer.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Require(reviewed is null && composer.Text == oversized, "Enter does not convert an oversized draft.");
        var limit = pane.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.Text == $"{oversized.Length - AuthenticatedAppEvent.MaxBodyUtf8Bytes:N0} bytes over limit");
        Require(limit.TranslatePoint(default, pane)!.Value.Y >=
            composer.TranslatePoint(default, pane)!.Value.Y + composer.Bounds.Height, "The limit sits below the text field.");
        Capture(window, captures, "over-limit-composer.png");
        Require(!pane.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Review as text file")),
            "Typed messages are never offered as text files.");
        var attachment = new AttachmentDraft(Guid.NewGuid(), new AttachmentInfo("Message.txt", AttachmentKind.Text, 9000), true);
        pane.LoadConversation(attachmentChat with { AttachmentDrafts = [attachment] }, oversized, null, false);
        await SettleAsync(window);
        Require(composer.IsEffectivelyVisible, "The editor remains visible alongside the reviewed long draft.");
        Capture(window, captures, "attachment-draft.png");
        Require(!pane.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && Equals(b.Content, "Show in text field")),
            "Only pasted text can be inserted into the editor.");
        pane.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Review changed text")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(reviewed == oversized, "A legacy text attachment must be reviewed after reopening.");
        pane.LoadConversation(attachmentChat, oversized, null, false);
        pane.LoadConversation(attachmentChat with { AttachmentDrafts = [attachment] }, oversized, null, false);
        await SettleAsync(window);
        var sendFile = pane.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Send as text file");
        string? sentDraft = null;
        pane.AttachmentSendRequested += (_, _, text, _) => sentDraft = text;
        sendFile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(sentDraft == oversized, "The reviewed draft is passed to the authenticated send path.");
        pane.LoadConversation(attachmentChat with { AttachmentDrafts = [attachment] }, oversized + "y", null, false);
        await SettleAsync(window);
        Require(pane.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Review changed text"),
            "Changed text must be reviewed again.");
        var pasteDraft = new AttachmentDraft(Guid.NewGuid(), new AttachmentInfo("Pasted text.txt", AttachmentKind.Text, 1200),
            false, IsPastedText: true);
        var ordinaryText = new AttachmentDraft(Guid.NewGuid(), new AttachmentInfo("Pasted text.txt", AttachmentKind.Text, 1200), false);
        pane.LoadConversation(attachmentChat with { AttachmentDrafts = [pasteDraft, ordinaryText] }, "draft", null, false);
        await SettleAsync(window);
        Require(pane.GetVisualDescendants().OfType<Button>().Count(b => b.IsEffectivelyVisible && Equals(b.Content, "Show in text field")) == 1,
            "A pasted draft has an insert action and a file with the same name does not.");
        composer.SelectionStart = composer.SelectionEnd = 5;
        Require(pane.InsertPastedText(attachmentChat.Id, pasteDraft.Id, largePaste) && composer.Text == "draft" + largePaste,
            "Pasted text can be inserted when the complete message fits.");
        pane.LoadConversation(attachmentChat with { AttachmentDrafts = [pasteDraft] }, oversized, null, false);
        Require(!pane.InsertPastedText(attachmentChat.Id, pasteDraft.Id, largePaste), "Insertion cannot exceed the message limit.");
        AttachmentDraft[] selectedFiles =
        [
            new(Guid.NewGuid(), new("notes.pdf", AttachmentKind.File, 42000), false),
            new(Guid.NewGuid(), new("song.wav", AttachmentKind.Audio, 85000), false),
            .. Enumerable.Range(1, 4).Select(i => new AttachmentDraft(Guid.NewGuid(), new($"photo-{i}.png", AttachmentKind.Image, 2048), false))
        ];
        pane.LoadConversation(attachmentChat with { AttachmentDrafts = selectedFiles }, "Keep this draft", null, true);
        var thumbnailColors = new[] { SKColors.DarkSlateGray, SKColors.DarkSlateBlue, SKColors.Sienna, SKColors.DarkOliveGreen };
        for (int i = 0; i < thumbnailColors.Length; i++)
        {
            using var source = new SKBitmap(320, 200);
            using var canvas = new SKCanvas(source);
            using var paint = new SKPaint { Color = SKColors.LightGray, IsAntialias = true };
            canvas.Clear(thumbnailColors[i]);
            canvas.DrawCircle(110 + 30 * i, 95, 50, paint);
            using var image = SKImage.FromBitmap(source);
            using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            using var decoded = AttachmentImageDecoder.DecodeThumbnail(png.ToArray(), default);
            Require(decoded.Width == 160 && decoded.Height == 100, "Tray previews are bounded and preserve their aspect ratio.");
            var bitmap = AttachmentBitmap.Create(decoded);
            bool displayed = pane.SetFileThumbnail(attachmentChat.Id, selectedFiles[i + 2].Id, bitmap);
            if (!displayed) AttachmentBitmap.ClearAndDispose(bitmap);
            Require(displayed, "Each preview belongs to its staged file in the active conversation.");
        }
        await SettleAsync(window);
        Require(AttachmentPresentation.IsPreviewableImage(new AttachmentInfo("anim.gif", AttachmentKind.Image, 2048)),
            "GIF attachments pass the preview gate used by tiles, gallery and review.");
        using (var still = AttachmentImageDecoder.Decode(GifBytes(2, new[] { 1, 1, 1, 1 }), default, "still.gif"))
            Require(still.Width == 2 && still.Pixels[1] == 0 && still.Pixels[2] == 255 && still.Pixels[3] == 255,
                "A still GIF decodes to its bounded still preview.");
        using (var animated = AttachmentImageDecoder.Decode(GifBytes(2, new[] { 1, 1, 1, 1 }, new[] { 2, 2, 2, 2 }), default, "anim.gif"))
            Require(animated.Pixels[1] == 0 && animated.Pixels[2] == 255,
                "An animated GIF previews its first frame, not a later one.");
        using (var thumb = AttachmentImageDecoder.DecodeThumbnail(
                   GifBytes(2, new[] { 1, 1, 1, 1 }, new[] { 2, 2, 2, 2 }), default, 160, "anim.gif"))
            Require(thumb.Width <= 160 && thumb.Pixels[2] == 255,
                "Animated GIF thumbnails decode through the same first-frame path.");
        using (var scaled = AttachmentImageDecoder.DecodeThumbnail(
                   GifBytes(64, Enumerable.Repeat(1, 64 * 64).ToArray()), default, 16, "big.gif"))
            Require(scaled.Width == 16 && scaled.Height == 16 && scaled.Pixels[2] == 255,
                "A large GIF scales through the bounded decode tiers.");
        bool truncatedRejected = false;
        try { AttachmentImageDecoder.Decode(GifBytes(2, new[] { 1, 1, 1, 1 })[..20], default, "cut.gif"); }
        catch (InvalidDataException) { truncatedRejected = true; }
        Require(truncatedRejected, "A truncated GIF is rejected instead of partially previewed.");
        bool mismatchedRejected = false;
        try { AttachmentImageDecoder.Decode(GifBytes(2, new[] { 1, 1, 1, 1 }), default, "still.png"); }
        catch (InvalidDataException) { mismatchedRejected = true; }
        Require(mismatchedRejected, "GIF bytes under a PNG name are rejected by the container budget.");
        Button RemoveTile(string name) => pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == $"Remove {name}");
        Require(RemoveTile("notes.pdf").TranslatePoint(default, pane)!.Value.X <
            RemoveTile("song.wav").TranslatePoint(default, pane)!.Value.X, "The compact strip preserves send order.");
        Require(pane.GetVisualDescendants().OfType<TextBox>().Count(b => (AutomationProperties.GetName(b) ?? "").StartsWith("Caption for ", StringComparison.Ordinal)) == 1,
            "Desktop tray shows one clean caption field for the selected file.");
        Capture(window, captures, "compact-attachment-tray.png");

        bool cancelUpload = false;
        pane.AttachmentTransferCancelRequested += () => cancelUpload = true;
        pane.SetMessagingAccess(true, true, true);
        pane.ShowAttachmentProgress(new AttachmentProgress(AttachmentPhase.Uploading, 1024, 4096), "photo-1.png", 3, 6);
        await SettleAsync(window);
        var uploadStatus = pane.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t =>
            t.IsEffectivelyVisible && t.Text is not null && t.Text.StartsWith("Uploading 3/6", StringComparison.Ordinal));
        Require(uploadStatus is not null,
            "Attachment upload reports progress inside the conversation instead of the composer bar.");
        Require(!pane.GetVisualDescendants().OfType<Button>().Any(b =>
                b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Review 6 attachments"),
            "The composer attachment summary hides while the in-chat upload bubble is active.");
        Require(pane.GetVisualDescendants().OfType<Image>().Any(i => i.IsEffectivelyVisible && i.Source is not null),
            "The pending upload bubble keeps the staged thumbnail visible while uploading.");
        var cancelUploadButton = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Cancel upload");
        cancelUploadButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(cancelUpload, "The pending upload bubble exposes a working cancel action.");
        Capture(window, captures, "pending-upload-bubble.png");
        pane.SetMessagingAccess(true, false, true);
        await SettleAsync(window);
        AttachmentDraft? removed = null;
        pane.AttachmentRemoveRequested += (_, file) => removed = file;
        pane.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Remove photo-2.png")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(removed == selectedFiles[3], "Each file tray tile removes its exact draft.");
        var captionButton = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Add emoji to caption");
        var captionBox = pane.GetVisualDescendants().OfType<TextBox>()
            .Single(b => AutomationProperties.GetName(b)?.StartsWith("Caption for ", StringComparison.Ordinal) == true);
        var captionPicker = (Flyout)captionButton.Flyout!;
        string? originalCaption = captionBox.Text;
        captionBox.CaretIndex = (originalCaption ?? "").Length;
        captionBox.SelectionStart = captionBox.SelectionEnd = captionBox.CaretIndex;
        captionPicker.ShowAt(captionButton);
        var captionMedia = (MediaPicker)captionPicker.Content!;
        captionMedia.GetVisualDescendants().OfType<TextBox>()
            .Single(b => AutomationProperties.GetName(b) == "Search emoji").Text = "grinning face";
        await SettleAsync(window);
        var captionEmoji = captionMedia.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Grinning face");
        captionEmoji.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        captionEmoji.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(captionPicker.IsOpen && captionBox.IsFocused && captionBox.Text == originalCaption + "😀😀",
            "Picking consecutive emoji keeps the caption editor focused and its picker open.");
        // A caption emoji goes in at the caret too, not at the end of the caption.
        captionBox.CaretIndex = 0;
        captionBox.SelectionStart = captionBox.SelectionEnd = 0;
        captionEmoji.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(captionBox.Text == "\U0001F600" + (originalCaption ?? "") + "\U0001F600\U0001F600" && captionBox.CaretIndex == 2,
            $"A caption emoji lands at the caret. Caption was '{captionBox.Text}', caret {captionBox.CaretIndex}.");
        Require(captionPicker.IsOpen && captionBox.IsFocused, "A caption emoji leaves the picker open with the caption focused.");
        // A thumbnail landing refreshes the tray; the caption editor for
        // the same draft must stay mounted so focus and caret survive it.
        captionBox.CaretIndex = 1;
        captionBox.SelectionStart = captionBox.SelectionEnd = 1;
        var keepAliveBitmap = new WriteableBitmap(new PixelSize(16, 16), new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
        if (!pane.SetFileThumbnail(attachmentChat.Id, selectedFiles[0].Id, keepAliveBitmap))
            AttachmentBitmap.ClearAndDispose(keepAliveBitmap);
        await SettleAsync(window);
        var keptCaptionBox = pane.GetVisualDescendants().OfType<TextBox>()
            .Single(b => AutomationProperties.GetName(b)?.StartsWith("Caption for ", StringComparison.Ordinal) == true);
        Require(ReferenceEquals(keptCaptionBox, captionBox) && captionBox.IsFocused && captionBox.CaretIndex == 1,
            "A tray refresh keeps the focused caption editor and its caret for the same draft.");
        captionBox.Text = originalCaption;
        await SettleAsync(window);
        captionPicker.Hide();
        IReadOnlyList<AttachmentDraft>? sentFiles = null;
        bool separateText = false;
        string? sentText = null;
        pane.AttachmentSendRequested += (_, files, text, sendText) =>
        {
            sentFiles = files;
            sentText = text;
            separateText = sendText;
        };
        Require(pane.GetVisualDescendants().OfType<Button>().Count(b => b.IsEffectivelyVisible &&
            AutomationProperties.GetName(b) is "Send 6 attachments" or "Send message") == 1, "Only one send action is visible.");
        composer.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Require(sentFiles?.SequenceEqual(selectedFiles) == true && separateText && sentText is null &&
                composer.Text == "Keep this draft",
            "Enter requests normal text-plus-attachment sending without a popup and keeps the draft until accepted.");
        window.Width = 1000;
        await SettleAsync(window);
        Require(Math.Abs(RemoveTile("notes.pdf").TranslatePoint(default, pane)!.Value.Y -
            RemoveTile("photo-4.png").TranslatePoint(default, pane)!.Value.Y) < 1, "The wide tray stays one row.");
        Capture(window, captures, "wide-attachment-tray.png");
        window.Width = 410;
        var fileMessage = new MessageEntry("file", "Ren", "notes.txt", "12:35", false, false,
            MessageDeliveryState.Delivered, Attachment: new AttachmentInfo("notes.txt", AttachmentKind.Text, 42));
        var imageMessage = fileMessage with { Id = "image", Attachment = new AttachmentInfo("photo.png", AttachmentKind.Image, 2048) };
        pane.LoadConversation(attachmentChat with { Messages = [fileMessage, imageMessage] }, "", null, false);
        await SettleAsync(window);
        MessageEntry? openedAttachment = null;
        pane.AttachmentOpenRequested += (_, message) => openedAttachment = message;
        pane.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Open notes.txt")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(openedAttachment == fileMessage, "Attachment cards open the selected message.");
        SharedAttachmentEntry[] sharedItems = [new(fileMessage.Id, fileMessage.Attachment!, 1), new(imageMessage.Id, imageMessage.Attachment!, 2)];
        var shared = new SharedAttachmentsView((filter, offset, count, ct) => sharedItems
            .Where(m => filter == SharedAttachmentFilter.All || filter == SharedAttachmentFilter.Media && m.Info.Kind == AttachmentKind.Image ||
                filter == SharedAttachmentFilter.Files && m.Info.Kind == AttachmentKind.File).Skip(offset).Take(count).ToArray());
        window.SetView(shared);
        await SettleAsync(window);
        shared.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Media shared items")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(shared.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Open photo.png") &&
            !shared.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Open notes.txt"),
            "Shared media filters exclude other files.");
        window.SetView(pane);
        pane.SetMessagingAccess(false, false);
        pane.ClearPrivateText();
        window.Width = 1120;
        window.Height = 740;
        await SettleAsync(window);

        var sample = chat with { Messages = messages.Take(16).Select((m, i) => m with
        {
            Body = i % 3 == 0 ? "The notes are ready. I'll send the rest tomorrow." : "That works for me.",
            Timestamp = $"12:{30 + i:D2}"
        }).ToArray(), LastPreview = "That works for me.", LastTime = "12:45", PeerAccountId = new string('a', 64) };
        var snapshot = WorkspaceSnapshot.Empty with
        {
            AccountHandle = "fixture",
            Devices =
            [
                new DeviceEntry("one", "Windows", true, true, "16 December", "Today"),
                new DeviceEntry("two", "Samsung Galaxy A52", false, false, "15 December", "Yesterday"),
                new DeviceEntry("three", "Another device", false, false, "10 December", "Yesterday", true)
            ],
            Conversations = [sample, other],
            Friends = [new FriendEntry(sample.ContactId, "Mira", "mira", "M", FriendTrustState.Verified, "fixture", null, true)]
        };
        var shell = new AppShellView(snapshot);
        window.SetView(shell);
        shell.SetPreviewMessagingAccess(true);
        shell.SelectConversation("mira");
        await SettleAsync(window);
        shell.WriteDraft("A draft that stays with this chat.");
        await SettleAsync(window);
        Require(shell.ChatVisible && shell.ListVisible, "Desktop split view.");
        Capture(window, captures, "desktop-chat.png");
        string lastMessageId = sample.Messages[^1].Id;
        var sampleBubble = shell.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Tag is MessageEntry m && m.Id == lastMessageId);
        Require(!sampleBubble.ContextMenu!.Items.OfType<MenuItem>().Any(m => Equals(m.Header, "React")),
            "Desktop context menu does not duplicate a React item.");
        var quickReact = ((Visual)sampleBubble.Parent!).GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "React to message");
        Require(quickReact.Opacity == 0, "Hover trigger stays hidden until hover or focus.");
        quickReact.Focus();
        await SettleAsync(window);
        Require(quickReact.Opacity > 0.5,
            "Focusing the hover trigger reveals the reaction button.");
        Capture(window, captures, "desktop-reaction-bar.png");
        sampleBubble.ContextMenu!.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Info"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        await SettleAsync(window);
        Require(!shell.SheetVisible && shell.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible &&
            AutomationProperties.GetName(b) == "Hide message info"),
            "Message info expands inline below the message without a modal window.");
        Capture(window, captures, "desktop-message-info.png");
        shell.Back();
        await SettleAsync(window);
        Require(!shell.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible &&
            AutomationProperties.GetName(b) == "Hide message info"),
            "Back collapses inline message info.");
        shell.GetVisualDescendants().OfType<TextBox>().First(t => t.Text == "A draft that stays with this chat.").Focus();
        await SettleAsync(window);
        shell.SetPreviewMessagingAccess(false);

        shell.OpenContactDetails();
        await SettleAsync(window);
        var inspector = shell.GetVisualDescendants().OfType<ContactInspectorView>().Single();
        Require(shell.InspectorVisible && shell.ChatVisible, "The profile overlays the mounted conversation.");
        Require(!inspector.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text is "Identity verified" or "Not verified yet"),
            "The profile carries no verified or not verified label.");
        Require(!inspector.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Not in your contacts"),
            "Verified contacts in the friend list do not show an unknown-contact warning.");
        Capture(window, captures, "desktop-contact-clean.png");
        shell.Back();
        shell.Navigate(AppRoute.Settings);
        shell.SelectSettings(SettingsSection.Appearance);
        await SettleAsync(window);
        await Task.Delay(500);
        Capture(window, captures, "desktop-settings-clean.png");
        var appearance = shell.GetVisualDescendants().OfType<SettingsPane>().Single();
        appearance.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "130%"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(appearance.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Appearance" && t.FontSize > 16.5),
            "Appearance changes text across the settings chrome, not only the composer.");
        appearance.GetVisualDescendants().OfType<ToggleSwitch>()
            .Single(b => AutomationProperties.GetName(b) == "Reduce motion").IsChecked = true;
        shell.SelectConversation("mira");
        await SettleAsync(window);
        var scaledComposer = shell.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Message");
        Require(Math.Abs(scaledComposer.FontSize - 19.5) < 0.1, "Appearance changes the actual composer text size.");
        var scaledChat = shell.GetVisualDescendants().OfType<ChatPane>().Single();
        Require(scaledChat.GetVisualAncestors().OfType<Border>().All(b => b.RenderTransform is null),
            "Reduced motion skips the conversation transition.");
        shell.SetPreferences(1, true, false);
        shell.Navigate(AppRoute.Settings);
        shell.SelectSettings(SettingsSection.Devices);
        await SettleAsync(window);
        var devicePane = shell.GetVisualDescendants().OfType<SettingsPane>().Single();
        var deviceText = devicePane.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
        Require(deviceText.Contains("Windows") && deviceText.Contains("Samsung Galaxy A52") &&
            deviceText.Contains("Removal pending"), "Device states are represented without fabricating authorization.");
        Require(!devicePane.GetVisualDescendants().OfType<Button>().Any(b =>
            (AutomationProperties.GetName(b) ?? "").StartsWith("Remove ", StringComparison.Ordinal)),
            "Unqualified device removal remains unavailable.");
        Capture(window, captures, "desktop-devices-clean.png");
        Require(deviceText.Contains("Added 15 December"), "Device times appear without expanding a row.");
        UiTheme.Apply(UiTheme.Snow);
        await SettleAsync(window);
        Capture(window, captures, "desktop-devices-snow.png");
        UiTheme.Apply(UiTheme.Obsidian);
        window.Width = 410;
        window.Height = 780;
        await SettleAsync(window);
        Capture(window, captures, "compact-devices-clean.png");
        window.Width = 1120;
        window.Height = 740;
        await SettleAsync(window);
        shell.Navigate(AppRoute.Messages);
        await Task.Delay(500);
        shell.SelectConversation("mira");
        await SettleAsync(window);
        window.Width = 410;
        window.Height = 780;
        await SettleAsync(window);
        for (int i = 0; i < 50 && !(shell.Compact && shell.ChatVisible && !shell.ListVisible); i++)
            await Task.Delay(40);
        Require(shell.Compact && shell.ChatVisible && !shell.ListVisible, "Compact chat projection.");
        Require(shell.Draft == "A draft that stays with this chat.", "Resize must preserve draft.");
        var compactPane = shell.GetVisualDescendants().OfType<ChatPane>().Single();
        Require(compactPane.CaptureHistoryPosition().FollowLatest, "Resize retains latest-message follow mode.");
        Capture(window, captures, "compact-chat.png");
        Require(shell.TryBack(), "Back must consume compact conversation navigation.");
        await SettleAsync(window);
        Require(shell.ListVisible && !shell.ChatVisible, "Back returns to the list.");
        Require(!shell.TryBack(), "Back at the message root remains available to the OS.");
        var settingsTab = shell.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Classes.Contains("nav-btn") && AutomationProperties.GetName(b) == "Settings");
        Require(settingsTab.TranslatePoint(default, shell) is { } position && position.Y > shell.Bounds.Height - 55 &&
            settingsTab.Content is StackPanel { Orientation: Orientation.Horizontal },
            "Narrow Windows uses icon-and-label navigation at the bottom.");
        Capture(window, captures, "compact-list.png");
        shell.SelectConversation("mira");
        Require(shell.Draft == "A draft that stays with this chat.", "Return retains draft.");
        shell.SelectConversation("ren");
        Require(shell.Draft == "", "Drafts are conversation scoped.");
        shell.SelectConversation("mira");
        Require(shell.Draft == "A draft that stays with this chat.", "Switching back restores draft.");
        window.Width = 1120;
        window.Height = 740;
        await SettleAsync(window);
        var chatRow = shell.GetVisualDescendants().OfType<Button>()
            .First(b => AutomationProperties.GetName(b) == "Mira");
        chatRow.RaiseEvent(new ContextRequestedEventArgs());
        Require(chatRow.ContextMenu is not null, "Requesting context menu builds it lazily.");
        var delete = chatRow.ContextMenu!.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Delete chat"));
        delete.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        await SettleAsync(window);
        Require(shell.SheetVisible, "Delete opens a confirmation.");
        var confirm = shell.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Delete"));
        Capture(window, captures, "delete-chat-clean.png");
        window.Width = 410;
        window.Height = 520;
        await SettleAsync(window);
        Capture(window, captures, "compact-delete-chat-clean.png");
        var confirmAtSmallSize = confirm.TranslatePoint(default, shell);
        Require(confirmAtSmallSize is { } confirmPosition && confirmPosition.Y >= 0 &&
            confirmPosition.Y + confirm.Bounds.Height <= shell.Bounds.Height,
            "Short-window confirmation keeps its action within the visible shell.");
        window.Width = 1120;
        window.Height = 740;
        await SettleAsync(window);
        shell.Back();
        Require(!shell.SheetVisible && shell.Draft == "A draft that stays with this chat.", "Cancel preserves the draft.");
        delete.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        await SettleAsync(window);
        confirm = shell.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Delete"));
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(!shell.SheetVisible && !shell.ChatVisible && !shell.VisibleNames.Contains("Mira"), "Sample deletion clears selected conversation.");

    }


    private static async Task ExerciseChatSelectionAsync(MainWindow window, string? captures)
    {
        var width = window.Width;
        var height = window.Height;
        window.Width = 390;
        window.Height = 720;
        var direct = MakeChat("direct", "Mira", [new MessageEntry("a", "Mira", "Hello", "12:30", false, false, MessageDeliveryState.Delivered)]);
        var group = direct with { Id = "group", DisplayName = "Study group", Kind = ConversationKind.Group };
        var shell = new AppShellView(WorkspaceSnapshot.Empty with { Conversations = [direct, group] });
        window.SetView(shell);
        await SettleAsync(window);
        var toggle = typeof(AppShellView).GetMethod("ToggleChatSelection",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        foreach (var theme in new[] { UiTheme.Snow, UiTheme.Obsidian })
        {
            shell.SetPreferences(1, true, true, theme);
            toggle.Invoke(shell, [direct.Id]);
            toggle.Invoke(shell, [group.Id]);
            await SettleAsync(window);
            var close = shell.GetVisualDescendants().OfType<Button>().Single(b =>
                b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Cancel selection");
            var toolbar = (Grid)close.Parent!;
            Require(toolbar.Children.OfType<Button>().All(b => b.Bounds.Right <= toolbar.Bounds.Width),
                "The selection toolbar fits a compact chat list.");
            Capture(window, captures, $"selection-{theme}.png");
            toolbar.Children.OfType<Button>().Single(b => AutomationProperties.GetName(b) == "More actions")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            shell.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible &&
                AutomationProperties.GetName(b) == "Delete chats").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
                t.Text == "Delete 1 chat and clear history in 1 group?"), "Mixed confirmation gives both counts.");
            Require(shell.TryBack() && toolbar.IsAttachedToVisualTree(), "Cancel keeps the current selection.");
            Require(shell.TryBack(), "Back cancels selection.");
            Require(!toolbar.IsAttachedToVisualTree(), "The original header returns.");
        }
        window.Width = width;
        window.Height = height;
    }

    private static async Task ExerciseEnrollmentNamesAsync(MainWindow window, string? captures)
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-enrollment-");
        using var protector = new TestVaultProtector();
        using var vaultProtector = new TestVaultProtector(qualified: false);
        using var deviceProtector = new TestDeviceProtector();
        AccountAvailability.SetDebugOverride(true);
        var host = new AccountHost(new LoginView(), directory.FullName, new Uri("https://yinwyr.test"), _ => null, true,
            deviceKeyProtector: () => deviceProtector,
            debugHooks: new AccountHost.DebugHooks
            {
                OverrideProtector = purpose => purpose == "vault" ? vaultProtector : protector,
                CreateWitness = () => null,
                CreateWireHandler = () => new SignupConflictHandler(),
                AutoConfirmRecovery = true
            });
        try
        {
            window.Width = 410;
            window.Height = 780;
            window.SetView(host);
            await SettleAsync(window);
            TextBox Field(string name) => host.GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.IsEffectivelyVisible && AutomationProperties.GetName(box) == name);
            async Task ClickAsync(string name)
            {
                host.GetVisualDescendants().OfType<Button>().Single(button => button.IsEffectivelyVisible &&
                    (Equals(button.Content, name) || AutomationProperties.GetName(button) == name))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await SettleAsync(window);
            }
            async Task EnterPasswordAsync()
            {
                const string password = "A disposable password for UI testing";
                Field("Password").Text = password;
                Field("Confirm password").Text = password;
                await ClickAsync("Continue");
            }

            await ClickAsync("Create account");
            Field("Username").Text = "mrjohnsmith";
            await ClickAsync("Continue");
            await EnterPasswordAsync();
            Require(Field("Display name").Text == "John Smith", "Enrollment suggests a name from the accepted username.");
            RadioButton PrivacyChoice(string label) => host.GetVisualDescendants().OfType<RadioButton>()
                .Single(button => AutomationProperties.GetName(button) == label);
            Require(PrivacyChoice("Normal user").IsChecked != true && PrivacyChoice("High risk user").IsChecked != true,
                "Signup requires an explicit privacy choice.");
            PrivacyChoice("High risk user").IsChecked = true;
            Require(host.GetVisualDescendants().OfType<TextBlock>().Any(text =>
                text.IsEffectivelyVisible && text.Text == "High risk setup is unavailable."),
                "Signup explains why the High risk choice is unavailable.");
            var create = host.GetVisualDescendants().OfType<Button>()
                .Single(button => button.IsEffectivelyVisible && Equals(button.Content, "Create account"));
            Require(!create.IsEnabled, "High risk signup cannot continue to a device-unlock vault.");
            await ClickAsync("Create account");
            Require(!Directory.EnumerateFiles(directory.FullName, "vault.*", SearchOption.AllDirectories).Any(),
                "A blocked High risk signup leaves no vault.");
            await ClickAsync("Suggest another name");
            Require(Field("Display name").Text == "Mr. Smith", "Shuffle can use the title in the username.");
            Capture(window, captures, "enrollment-name-suggestion.png");
            UiTheme.Apply(UiTheme.Snow);
            await SettleAsync(window);
            Capture(window, captures, "enrollment-snow.png");
            UiTheme.Apply(UiTheme.Obsidian);

            Field("Display name").Text = "Nadia";
            await ClickAsync("Back");
            await ClickAsync("Back");
            Field("Username").Text = "alexsmith";
            await ClickAsync("Continue");
            await EnterPasswordAsync();
            Require(Field("Display name").Text == "Nadia", "Changing a username preserves a manually edited display name.");
            Require(PrivacyChoice("High risk user").IsChecked == true, "Going back preserves the privacy choice.");
            PrivacyChoice("Normal user").IsChecked = true;
            await ClickAsync("Create account");
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromSeconds(10) && !ShowsConflict())
                await SettleAsync(window);
            Require(ShowsConflict() && Field("Username").Text == "alexsmith",
                "A signup conflict returns to the username step with the attempted handle and an inline error.");
            Capture(window, captures, "enrollment-username-conflict.png");
            Field("Username").Text = "alex";
            await ClickAsync("Continue");
            Require(string.IsNullOrEmpty(Field("Password").Text), "Retrying enrollment starts with an empty password field.");
            await EnterPasswordAsync();
            Require(Field("Display name").Text == "Nadia", "Retrying enrollment preserves a manually chosen display name.");
            Require(PrivacyChoice("Normal user").IsChecked == true, "A username conflict keeps the privacy choice.");

            bool ShowsConflict() => host.GetVisualDescendants().OfType<TextBlock>().Any(text =>
                text.IsEffectivelyVisible && text.Text == "That username is taken. Choose another.");
        }
        finally
        {
            AccountAvailability.SetDebugOverride(false);
            await host.StopAsync();
            directory.Delete(recursive: true);
            window.Width = 1120;
            window.Height = 740;
        }
    }

    private static async Task ExerciseSignInAsync(MainWindow window, string? captures)
    {
        window.Width = 1120;
        window.Height = 740;
        var login = new LoginView();
        var hero = login.FindControl<Image>("Hero")!;
        Require(hero.Source is null, "Creating the login view leaves the artwork decode until it is shown.");
        login.SetAvailability(false, false, true, "", canLink: true, canRecover: true);
        window.SetView(login);
        await SettleAsync(window);
        for (int i = 0; i < 30 && hero.Source is null; i++) await Task.Delay(20);
        Require(hero.Source is Bitmap { PixelSize.Height: 1024 }, "The wide sign-in view loads the wide artwork.");
        var heading = login.FindControl<TextBlock>("Heading")!;
        var available = login.GetVisualDescendants().OfType<Button>().ToArray();
        Require(string.Concat(heading.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text)) == "Do you believe in security?", "Signed-out guest sees the inline believe tagline.");
        Require(available.Any(b => Equals(b.Content, "Create account") && b.IsVisible) &&
            available.Any(b => Equals(b.Content, "Link this device") && b.IsVisible),
            "Guest screen offers Create account and Link this device cleanly.");
        Require(!login.FindControl<Button>("RecoveryButton")!.IsVisible,
            "Recovery link stays off the minimal guest screen and lives inside Connect this device.");

        var create = login.FindControl<Button>("CreateButton")!;
        var link = login.FindControl<Button>("LinkButton")!;
        Require(link.Classes.Contains("primary") && create.Classes.Contains("secondary") &&
            link.Bounds.Y < create.Bounds.Y, "Existing users can link first on a fresh installation.");
        Capture(window, captures, "guest-link-obsidian.png");
        UiTheme.Apply(UiTheme.Snow);
        await SettleAsync(window);
        Capture(window, captures, "guest-link-snow.png");
        UiTheme.Apply(UiTheme.Obsidian);
        login.SetAvailability(false, false, true, "");
        Require(create.Classes.Contains("primary") && !create.Classes.Contains("secondary"),
            "Create account stays primary when it is the only option.");
        Require(create.IsEffectivelyVisible && !link.IsEffectivelyVisible,
            "A guest can see only the enrollment action when linking is held.");
        login.SetAvailability(false, false, false, "", canLink: true);
        Require(!create.IsEffectivelyVisible && link.IsEffectivelyVisible,
            "A guest can see only the linking action when enrollment is held.");
        login.SetAvailability(false, false, false, "Account access is unavailable.");
        await SettleAsync(window);
        var accessNotice = login.FindControl<TextBlock>("AccessNotice")!;
        Require(!create.IsEffectivelyVisible && !link.IsEffectivelyVisible && accessNotice.IsEffectivelyVisible,
            "The guest entry shows the unavailable notice with both actions held.");
        Capture(window, captures, "guest-held-obsidian.png");

        login.SetAvailability(true, true, false, "", showAccountName: true, accountHandle: "alice_w");
        await SettleAsync(window);
        var username = login.FindControl<TextBox>("UsernameBox")!;
        var password = login.FindControl<TextBox>("PasswordBox")!;
        var signIn = login.FindControl<Button>("SignInButton")!;
        var reveal = login.FindControl<Button>("RevealButton")!;
        Require(heading.Text == "Sign in" && username.IsEffectivelyVisible && password.IsEffectivelyVisible && signIn.IsEnabled,
            "Signed-out local account with opt-in username shows a usable username and password form.");
        Require(!password.RevealPassword && AutomationProperties.GetName(reveal) == "Show password" &&
            reveal.Content is not string, "Password reveal is an icon button, not a text toggle.");
        Require(!reveal.Focusable, "Password reveal does not take focus from the field.");
        password.Text = "secret";
        password.Focus();
        await SettleAsync(window);
        reveal.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(password.RevealPassword && AutomationProperties.GetName(reveal) == "Hide password",
            "Password reveal appears when the eye button is activated.");
        username.Focus();
        await SettleAsync(window);
        Require(!password.RevealPassword && AutomationProperties.GetName(reveal) == "Show password",
            "Leaving the password field hides the value and restores the open-eye icon.");
        password.Focus();
        await SettleAsync(window);
        reveal.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        reveal.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(!password.RevealPassword && AutomationProperties.GetName(reveal) == "Show password",
            "Password reveal toggles back after repeated presses.");
        password.Text = "";
        var inputField = new PasswordInput("Password", AccountPassword.MaxLength, "Password", "password");
        var otherControl = new Button { Content = "Other" };
        var inputPanel = new StackPanel { Children = { inputField, otherControl } };
        window.SetView(inputPanel);
        await SettleAsync(window);
        var inputBox = inputField.GetVisualDescendants().OfType<TextBox>().Single();
        var inputReveal = inputField.GetVisualDescendants().OfType<Button>().Single();
        Require(!inputReveal.Focusable, "Inline password reveal does not take focus from the field.");
        inputField.Text = "secret";
        inputField.FocusInput();
        await SettleAsync(window);
        inputReveal.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(inputBox.RevealPassword && AutomationProperties.GetName(inputReveal) == "Hide password",
            "Inline password fields toggle visibility with a matching icon.");
        otherControl.Focus();
        await SettleAsync(window);
        Require(!inputBox.RevealPassword && AutomationProperties.GetName(inputReveal) == "Show password",
            "Leaving an inline password field hides the value and restores the open-eye icon.");
        inputField.FocusInput();
        await SettleAsync(window);
        inputReveal.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        inputReveal.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(!inputBox.RevealPassword && AutomationProperties.GetName(inputReveal) == "Show password",
            "Inline password reveal toggles back after repeated presses.");
        inputField.Clear();
        window.SetView(login);
        await SettleAsync(window);
        string resetRoot = Path.Combine(Path.GetTempPath(), "yinwyr-product-reset-entry-" + Guid.NewGuid().ToString("N"));
        using var resetProtector = new TestVaultProtector();
        AccountAvailability.SetDebugOverride(true);
        try
        {
            var resetStore = new ProtectedVault(resetRoot, resetProtector);
            using (await resetStore.CreateAsync()) { }
            Require(!resetStore.IsSignedOut, "Entry reset test starts without a signed-out marker.");
            var resetLogin = new LoginView();
            var resetHost = new AccountHost(resetLogin, resetRoot, new Uri("https://yinwyr.test"), _ => null, true,
                debugHooks: new AccountHost.DebugHooks { OverrideProtector = _ => resetProtector });
            window.SetView(resetHost);
            await SettleAsync(window);
            var resetButton = resetLogin.FindControl<Button>("ResetPasswordButton")!;
            Require(resetButton.IsEffectivelyVisible && resetButton.IsEnabled,
                "Local account entry exposes recovery-key reset without an explicit sign-out marker.");
            resetButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            Require(resetHost.GetVisualDescendants().OfType<TextBox>().Any(b => AutomationProperties.GetName(b) == "Recovery key"),
                "Forgot password opens the recovery-key reset form from the entry screen.");
            await resetHost.StopAsync();
        }
        finally
        {
            AccountAvailability.SetDebugOverride(false);
            if (Directory.Exists(resetRoot)) Directory.Delete(resetRoot, true);
        }
        window.SetView(login);
        await SettleAsync(window);
        var forgot = login.FindControl<Button>("ResetPasswordButton")!;
        bool forgotRequested = false;
        login.ResetPasswordRequested += () => forgotRequested = true;
        Require(forgot.IsEffectivelyVisible && forgot.IsEnabled, "Signed-out local account offers recovery-key password reset.");
        forgot.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(forgotRequested, "Forgot password opens the recovery-key reset flow.");
        string? submittedUser = null, submittedPassword = null;
        login.SignInRequested += (user, secret) => { submittedUser = user; submittedPassword = secret; };
        username.Text = "alice_w";
        password.Text = "correct horse battery staple";
        Capture(window, captures, "signin-form.png");
        signIn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(submittedUser == "alice_w" && submittedPassword == "correct horse battery staple",
            "Sign in submits the entered username and password once.");
        window.Width = 410;
        window.Height = 780;
        login.SetAvailability(true, true, false, "");
        await SettleAsync(window);
        for (int i = 0; i < 30 && hero.Source is not Bitmap { PixelSize.Height: 520 }; i++) await Task.Delay(20);
        Require(hero.Source is Bitmap { PixelSize.Height: 520 }, "Narrow sign-in loads the compact artwork after resize.");
        Capture(window, captures, "signin-compact.png");
        window.Width = 1120;
        window.Height = 740;

        string record = "YINWYR-RK1-AAAA-BBBB-CCCC-DDDD-EEEE-FFFF-GGGG-HHHH";
        var host = new AccountHost(new LoginView(), Path.Combine(Path.GetTempPath(), "yinwyr-recovery-ui-" + Guid.NewGuid().ToString("N")), null, _ => null, false);
        await ExerciseLinkExpiryAsync(window, host, captures);
        await ExerciseDeviceLimitAsync(window);
        window.SetView(host);
        await SettleAsync(window);
        Task<bool> savedTask = host.DebugConfirmRecoveryAsync(record);
        await SettleAsync(window);
        var keyBox = host.GetVisualDescendants().OfType<TextBox>().Single(b => AutomationProperties.GetName(b) == "Recovery key");
        Require(keyBox.IsReadOnly && keyBox.Text == record, "Recovery key is shown once in a selectable read-only field.");
        Require(host.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Copy recovery key")),
            "Recovery key page offers a copy action.");
        var continueButton = host.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Continue"));
        Require(!continueButton.IsEnabled, "Continuing requires confirming the recovery key was saved.");
        Capture(window, captures, "recovery-key-save.png");
        var savedCheck = host.GetVisualDescendants().OfType<CheckBox>().Single(c =>
            AutomationProperties.GetName(c) == "I saved my recovery key somewhere safe.");
        savedCheck.IsChecked = true;
        await SettleAsync(window);
        Require(continueButton.IsEnabled, "Checking the saved confirmation enables Continue.");
        continueButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(await savedTask, "Saving the recovery key completes enrollment confirmation.");
        await host.StopAsync();
        window.Width = 1120;
        window.Height = 740;
    }

    private static async Task ExerciseDeviceLimitAsync(MainWindow window, string? captures = null)
    {
        await ExerciseAdministratorVerificationAsync();
        var pane = new SettingsPane();
        window.SetView(pane);
        AccountAvailability.SetDebugOverride(true);
        try
        {
            pane.SetServiceAccess(true, true);
            var owner = new DeviceEntry("owner", "Laptop", true, true, "Today", "Today");
            var phone = new DeviceEntry("phone", "Phone", false, false, "Today", "Today");
            var tablet = new DeviceEntry("tablet", "Tablet", false, false, "Today", "Today");
            async Task ShowAsync(params DeviceEntry[] devices)
            {
                pane.ShowSection(SettingsSection.Devices, WorkspaceSnapshot.Empty with { Devices = devices },
                    true, 1, true, true, UiTheme.Obsidian);
                await SettleAsync(window);
            }
            bool CanLink() => pane.GetVisualDescendants().OfType<Button>()
                .Any(b => AutomationProperties.GetName(b) == "Link a device");
            bool Shows(string text) => pane.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.Text?.Contains(text, StringComparison.Ordinal) == true);
            await ShowAsync(owner, phone, tablet);
            Require(!CanLink() && Shows("Remove a device to link another"), "A full device list explains how to make room.");
            await ShowAsync(owner, phone, tablet with { PendingRemoval = true });
            Require(!CanLink() && Shows("Device removal in progress"), "Pending removal does not free a slot.");
            await ShowAsync(owner, phone);
            Require(CanLink(), "Linking returns after removal completes.");
            if (captures is null) return;
            foreach (var theme in new[] { UiTheme.Snow, UiTheme.Obsidian })
            {
                UiTheme.Apply(theme);
                pane.ShowSection(SettingsSection.Devices, WorkspaceSnapshot.Empty with
                {
                    Devices = [phone with { IsCurrentDevice = true }, owner with { IsCurrentDevice = false }],
                    SyncEnabled = true
                }, true, 1, true, true, theme);
                await SettleAsync(window);
                Require(!CanLink() && !pane.GetVisualDescendants().OfType<ToggleSwitch>().Any(),
                    "Linked device settings have no pairing or sync controls.");
                Capture(window, captures, $"devices-{theme}.png");
            }
        }
        finally { AccountAvailability.SetDebugOverride(false); }
    }

    private static async Task ExerciseLinkExpiryAsync(MainWindow window, AccountHost host, string? captures)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var build = typeof(AccountHost).GetMethod("BuildQrAndCodePanel", flags)!;
        var expire = typeof(AccountHost).GetField("expireApproverPanel", flags)!;
        foreach (var theme in new[] { UiTheme.Snow, UiTheme.Obsidian })
        {
            int requests = 0;
            var status = new TextBlock { Text = "Waiting for new device" };
            var panel = (Control)build.Invoke(host, [new QrCodeView { Payload = "test" }, "ABCDE-FGHIJ",
                DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds(), status, (Action)(() => requests++)])!;
            panel.Width = 272;
            panel.VerticalAlignment = VerticalAlignment.Center;
            window.SetView(panel);
            await SettleAsync(window);
            UiTheme.Apply(theme);
            var copy = panel.GetVisualDescendants().OfType<Button>().Single();
            Require(AutomationProperties.GetName(copy) == "Copy code", "An active link offers Copy.");
            status.Text = "Code expired.";
            ((Action)expire.GetValue(host)!)();
            await SettleAsync(window);
            Require(ReferenceEquals(copy, panel.GetVisualDescendants().OfType<Button>().Single()) &&
                Equals(copy.Content, "New code") && copy.Bounds.Right <= ((Grid)copy.Parent!).Bounds.Width &&
                !panel.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "ABCDE-FGHIJ"),
                "The expired code leaves room for the same button to regenerate it.");
            Require(UiTheme.Current == theme, "Expiry leaves the selected theme in place.");
            CaptureControl(panel, captures, theme == UiTheme.Snow ? "expired-snow.png" : "expired-obsidian.png");
            copy.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(requests == 1 && !copy.IsEnabled, "Regeneration starts once and disables the button.");
        }
    }

    private static async Task ExerciseReportFixesAsync(MainWindow window, string? captures)
    {
        var chat = MakeChat("mira", "Mira",
        [
            new MessageEntry("own-long", "You", new string('a', 120), "12:30", true, false, MessageDeliveryState.Delivered),
            new MessageEntry("in-long", "Mira", new string('b', 120), "12:31", false, false,
                MessageDeliveryState.Delivered, Reactions: ["👍"]),
            new MessageEntry("own-reacted", "You", "Reaction target", "12:32", true, false,
                MessageDeliveryState.Delivered, Reactions: ["❤️"])
        ]) with { PeerAccountId = new string('a', 64) };
        var pane = new ChatPane();
        pane.SetLocalWorkspace();
        pane.SetMessagingAccess(true, false);
        window.Width = 1120;
        window.Height = 740;
        window.SetView(pane);
        await SettleAsync(window);
        pane.LoadConversation(chat, "", null, false);
        await SettleAsync(window);

        Border Bubble(string id) => pane.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Tag is MessageEntry m && m.Id == id);
        Button Trigger(string id) => ((Visual)Bubble(id).Parent!).GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "React to message");

        var ownBubble = Bubble("own-long");
        var glyphHost = ownBubble.GetVisualDescendants().OfType<Label>()
            .SingleOrDefault(l => AutomationProperties.GetName(l) == "Delivered");
        Require(glyphHost is not null, "Delivered message glyph has a peer-backed accessible host.");
        Require(glyphHost!.GetVisualDescendants().OfType<Viewbox>().Any(),
            "Delivered state host still contains the drawn double-check glyph.");
        Require(AutomationProperties.GetAccessibilityView(glyphHost!) == AccessibilityView.Content,
            "Delivered glyph is exposed to automation as content.");
        var glyphPeer = ControlAutomationPeer.CreatePeerForElement(glyphHost!);
        Require(glyphPeer is not null && glyphPeer.GetName() == "Delivered",
            "Delivered glyph automation peer exposes its state.");

        ownBubble.Focus(NavigationMethod.Tab);
        await SettleAsync(window);
        Require(ownBubble.IsFocused, "Message bubble accepts keyboard focus.");
        Require(ReferenceEquals(ownBubble.BorderBrush, Palette.Primary),
            "Keyboard focus draws the message focus ring.");
        ownBubble.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.Apps, Source = window });
        await SettleAsync(window);
        Require(ownBubble.ContextMenu?.IsOpen == true, "Keyboard context key opens the message menu.");
        ownBubble.ContextMenu!.Close();
        await SettleAsync(window);
        Capture(window, captures, "report-fixes-keyboard-focus.png");
        var composerBox = pane.GetVisualDescendants().OfType<TextBox>()
            .Single(b => AutomationProperties.GetName(b) == "Message");
        composerBox.Focus();
        ownBubble.Focus(NavigationMethod.Pointer);
        await SettleAsync(window);
        Require(!ReferenceEquals(ownBubble.BorderBrush, Palette.Primary),
            "Pointer focus does not draw the keyboard focus ring.");

        var ownTrigger = Trigger("own-long");
        var ownBridge = ownTrigger.Parent as Border;
        Require(ownBridge is not null, "Reaction trigger has a hover bridge.");
        var bubbleOrigin = ownBubble.TranslatePoint(default, window)!.Value;
        var triggerOrigin = ownTrigger.TranslatePoint(default, window)!.Value;
        var gapWidth = bubbleOrigin.X - (triggerOrigin.X + ownTrigger.Bounds.Width);
        Require(Math.Abs(gapWidth - 6) < 1.5, $"Bubble-to-trigger gap is {gapWidth:F2} units.");
        var gapPoint = new Point((bubbleOrigin.X + triggerOrigin.X + ownTrigger.Bounds.Width) / 2,
            triggerOrigin.Y + ownTrigger.Bounds.Height / 2);
        var hiddenHit = window.InputHitTest(gapPoint);
        Require(!ReferenceEquals(hiddenHit, ownBridge), "Hidden trigger bridge does not intercept the gap.");
        ownTrigger.Focus();
        await SettleAsync(window);
        Require(ownTrigger.Opacity > 0.5, "Focused reaction trigger is visible.");
        var shownHit = window.InputHitTest(gapPoint);
        Require(ReferenceEquals(shownHit, ownBridge),
            $"Gap hit test resolved to {shownHit?.GetType().Name ?? "null"} instead of the bridge.");
        Capture(window, captures, "report-fixes-hover-trigger.png");

        window.Width = 410;
        window.Height = 780;
        await SettleAsync(window);
        var list = pane.GetVisualDescendants().OfType<ItemsControl>()
            .Single(c => c.ItemsPanelRoot is VirtualizingStackPanel);
        var timelineScroll = list.GetVisualAncestors().OfType<ScrollViewer>().First();
        foreach (string id in new[] { "own-long", "in-long" })
        {
            var trigger = Trigger(id);
            trigger.Focus();
            await SettleAsync(window);
            var point = trigger.TranslatePoint(default, timelineScroll)!.Value;
            Require(point.X >= -0.5 && point.X + trigger.Bounds.Width <= timelineScroll.Bounds.Width + 0.5,
                $"{id} trigger is clipped at narrow width ({point.X:F1}, width {trigger.Bounds.Width:F1}, viewport {timelineScroll.Bounds.Width:F1}).");
            var bridge = (Border)trigger.Parent!;
            var bridgePoint = bridge.TranslatePoint(default, timelineScroll)!.Value;
            Require(bridgePoint.X >= -0.5 && bridgePoint.X + bridge.Bounds.Width <= timelineScroll.Bounds.Width + 0.5,
                $"{id} reaction bridge is clipped at narrow width.");
        }
        Capture(window, captures, "report-fixes-narrow-chat.png");

        window.Width = 1120;
        window.Height = 740;
        await SettleAsync(window);
        foreach (var (id, own) in new[] { ("in-long", false), ("own-reacted", true) })
        {
            var badge = pane.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, id));
            var flyout = (Flyout)badge.Flyout!;
            flyout.ShowAt(badge);
            await SettleAsync(window);
            var presenter = window.GetVisualDescendants().OfType<FlyoutPresenter>()
                .SingleOrDefault(p => p.IsEffectivelyVisible);
            Require(presenter is not null, $"Reaction breakdown for {id} renders inside the window overlay.");
            var presenterControl = presenter!;
            var breakdown = presenterControl.GetVisualDescendants().OfType<StackPanel>()
                .Single(s => Math.Abs(s.Spacing - 5) < 0.1);
            var breakdownOrigin = breakdown.TranslatePoint(default, presenterControl)!.Value;
            Require(breakdownOrigin.X >= 8 && breakdownOrigin.Y >= 4,
                "Reaction breakdown has inner padding inside its flyout.");
            var badgeOrigin = badge.TranslatePoint(default, window)!.Value;
            var popup = presenter!;
            var popupOrigin = popup.TranslatePoint(default, window)!.Value;
            Console.WriteLine($"Breakdown {id}: badge x={badgeOrigin.X:F1} y={badgeOrigin.Y:F1}; popup x={popupOrigin.X:F1} y={popupOrigin.Y:F1} w={popup.Bounds.Width:F1}.");
            Require(popupOrigin.X >= -0.5 && popupOrigin.X + popup.Bounds.Width <= window.Bounds.Width + 0.5,
                $"Reaction breakdown for {id} stays inside the window.");
            Require(popupOrigin.Y >= badgeOrigin.Y + badge.Bounds.Height - 1,
                "Reaction breakdown opens below its badge without covering the message.");
            if (own)
                Require(Math.Abs(popupOrigin.X + popup.Bounds.Width - (badgeOrigin.X + badge.Bounds.Width)) <= 2,
                    "Own reaction breakdown aligns its right edge with the badge.");
            else
                Require(Math.Abs(popupOrigin.X - badgeOrigin.X) <= 2,
                    "Incoming reaction breakdown aligns its left edge with the badge.");
            CaptureWindow(window, captures, $"report-fixes-breakdown-{id}.png");
            flyout.Hide();
            await SettleAsync(window);
        }

        foreach (var (id, own) in new[] { ("own-long", true), ("in-long", false) })
        {
            var trigger = Trigger(id);
            trigger.Focus();
            await SettleAsync(window);
            trigger.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            var presenter = window.GetVisualDescendants().OfType<FlyoutPresenter>()
                .SingleOrDefault(p => p.IsEffectivelyVisible);
            Require(presenter is not null, $"Reaction picker for {id} renders inside the window overlay.");
            var pickerBubble = Bubble(id);
            var pickerBubbleOrigin = pickerBubble.TranslatePoint(default, window)!.Value;
            var popup = presenter!;
            var popupOrigin = popup.TranslatePoint(default, window)!.Value;
            Console.WriteLine($"Picker {id}: bubble x={pickerBubbleOrigin.X:F1} y={pickerBubbleOrigin.Y:F1} w={pickerBubble.Bounds.Width:F1}; popup x={popupOrigin.X:F1} y={popupOrigin.Y:F1} w={popup.Bounds.Width:F1}.");
            Require(popupOrigin.X >= -0.5 && popupOrigin.X + popup.Bounds.Width <= window.Bounds.Width + 0.5,
                $"Reaction picker for {id} stays inside the window.");
            Require(popupOrigin.Y + popup.Bounds.Height <= pickerBubbleOrigin.Y + 1,
                "Reaction picker opens above the message without covering it.");
            if (own)
                Require(Math.Abs(popupOrigin.X + popup.Bounds.Width - (pickerBubbleOrigin.X + pickerBubble.Bounds.Width)) <= 2,
                    "Own message picker aligns its right edge with the bubble.");
            else
                Require(Math.Abs(popupOrigin.X - pickerBubbleOrigin.X) <= 2,
                    "Incoming message picker aligns its left edge with the bubble.");
            CaptureWindow(window, captures, $"report-fixes-picker-{id}.png");
            pane.LoadConversation(chat, "", null, false);
            await SettleAsync(window);
        }
        pane.ClearPrivateText();
    }

    private static async Task ExerciseMediaBarAsync(MainWindow window, string? captures)
    {
        window.Width = 1120;
        window.Height = 740;
        var shell = PreviewWorkspace.Create();
        shell.SetMediaPlaybackAvailable(true);
        window.SetView(shell);
        await SettleAsync(window);
        shell.SelectConversation("mira");
        await SettleAsync(window);
        int toggles = 0, closes = 0, previous = 0, next = 0, rates = 0, repeats = 0;
        int queuePick = -1;
        shell.MediaTogglePlaybackRequested += () => toggles++;
        shell.MediaCloseRequested += () => closes++;
        shell.MediaPreviousRequested += () => previous++;
        shell.MediaNextRequested += () => next++;
        shell.MediaPlaybackRateRequested += () => rates++;
        shell.MediaRepeatRequested += () => repeats++;
        shell.MediaQueueIndexRequested += index => queuePick = index;
        shell.ShowMediaBar("Night track", TimeSpan.FromMinutes(3), hasPrevious: true, hasNext: true,
            playbackRate: 1.25, repeat: MediaRepeatMode.One, volume: 0.7, detail: "2 of 5 · 4.2 MB");
        shell.UpdateMediaBar(TimeSpan.FromSeconds(42), TimeSpan.FromMinutes(3), playing: true);
        await SettleAsync(window);
        Require(shell.MediaBarVisible, "The now-playing bar appears for audio.");
        shell.UpdateMediaQueue([
            new AudioPlaybackItem("one", "one.mp3", "Opening", 1_000_000),
            new AudioPlaybackItem("two", "two.mp3", "Night track", 4_400_000),
            new AudioPlaybackItem("three", "three.mp3", "Encore", 3_000_000)
        ], 1);
        await SettleAsync(window);
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Night track") &&
            shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "0:42 / 3:00") &&
            shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "1.25×"),
            "The now-playing bar exposes title, elapsed/total time and real playback speed.");
        var seekStrip = shell.GetVisualDescendants().OfType<Border>()
            .Single(b => AutomationProperties.GetName(b) == "Seek audio");
        Require(seekStrip.Bounds.Height >= 32 && seekStrip.IsHitTestVisible,
            "The docked bar has a tall seek target in place of the dead progress line.");
        var dockedPause = shell.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Pause audio");
        Require(dockedPause.GetVisualDescendants().OfType<Image>().Any(i => AutomationProperties.GetName(i) == "Now playing artwork"),
            "Cover art belongs inside the docked play control.");
        var playGlyph = ((Control)dockedPause.Content!).GetVisualDescendants().OfType<ContentControl>().Single().Content;
        var seekStart = seekStrip.TranslatePoint(new Point(seekStrip.Bounds.Width * 0.25, 8), window)!.Value;
        var seekEnd = seekStrip.TranslatePoint(new Point(seekStrip.Bounds.Width * 0.75, 8), window)!.Value;
        var seekPointer = new Pointer(104, PointerType.Touch, true);
        TimeSpan? seeked = null;
        shell.MediaSeekRequested += position => seeked = position;
        TouchPress(seekStrip, window, seekPointer, seekStart);
        TouchMove(seekStrip, window, seekPointer, seekEnd);
        shell.UpdateMediaBar(TimeSpan.FromSeconds(43), TimeSpan.FromMinutes(3), playing: true);
        Require(seeked is null && shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "2:15 / 3:00"),
            "A playback tick does not interrupt the drag preview or trigger a seek.");
        Require(ReferenceEquals(playGlyph, ((Control)dockedPause.Content!).GetVisualDescendants().OfType<ContentControl>().Single().Content),
            "Playback ticks leave the transport icon attached.");
        TouchRelease(seekStrip, window, seekPointer, seekEnd);
        Require(seeked is { } position && Math.Abs(position.TotalSeconds - 135) < 0.01,
            "Releasing the seek strip commits the previewed position.");
        shell.UpdateMediaBar(TimeSpan.FromSeconds(42), TimeSpan.FromMinutes(3), playing: true);
        var chatPane = shell.GetVisualDescendants().OfType<ChatPane>().Single();
        var bar = shell.GetVisualDescendants().OfType<Border>()
            .Single(b => AutomationProperties.GetName(b) == "Audio player");
        var chatOrigin = chatPane.TranslatePoint(default, window)!.Value;
        var barOrigin = bar.TranslatePoint(default, window)!.Value;
        Require(barOrigin.Y > chatOrigin.Y && barOrigin.Y < chatOrigin.Y + 90,
            "The now-playing bar sits below the chat header instead of floating over the app.");
        Require(barOrigin.X >= chatOrigin.X - 0.5 &&
            barOrigin.X + bar.Bounds.Width <= chatOrigin.X + chatPane.Bounds.Width + 0.5,
            "The now-playing bar spans its chat pane.");
        Capture(window, captures, "now-playing-bar.png");
        var pause = shell.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Pause audio");
        var close = shell.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Close audio player");
        var previousButton = shell.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Previous track");
        var nextButton = shell.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Next track");
        var speed = shell.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Playback speed 1.25×");
        var repeat = shell.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Repeat one");
        Require(previousButton.IsEnabled && nextButton.IsEnabled,
            "Queue navigation is available only when the track has neighbours.");
        previousButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        nextButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        speed.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        repeat.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(previous == 1 && next == 1 && rates == 1 && repeats == 1,
            "Queue, speed and repeat controls raise playback actions.");
        shell.SetMediaRepeat(MediaRepeatMode.All);
        await SettleAsync(window);
        var repeatAll = shell.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Repeat all");
        Require(repeatAll.Background is ISolidColorBrush allRepeatBrush &&
            allRepeatBrush.Color == ((ISolidColorBrush)Palette.Selected).Color,
            "Repeat all shows its active state.");
        shell.SetMediaRepeat(MediaRepeatMode.One);
        await SettleAsync(window);
        Require(shell.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Repeat one") &&
            Icons.RepeatOne != Icons.Repeat, "Repeat one has its own marked icon.");
        shell.SetMediaRepeat(MediaRepeatMode.Off);
        await SettleAsync(window);
        var repeatOff = shell.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Repeat off");
        Require(ReferenceEquals(repeatOff.Background, Brushes.Transparent),
            "Repeat off clears the active background.");
        var openPlayer = shell.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Open audio player");
        Require(openPlayer.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Night track") &&
                openPlayer.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "0:42 / 3:00"),
            "The whole track-info button, including its elapsed/total time, opens the full player.");
        openPlayer.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(shell.FullMediaPlayerVisible, "Opening the bar shows the full audio player.");
        var fullCover = shell.GetVisualDescendants().OfType<Border>()
            .Single(b => AutomationProperties.GetName(b) == "Album artwork");
        Require(fullCover.Width >= 240 && fullCover.Height == fullCover.Width,
            $"The desktop full player scales cover art up instead of keeping a tiny fixed square ({fullCover.Width}x{fullCover.Height}, bounds {fullCover.Bounds.Width}x{fullCover.Bounds.Height}).");
        var fullPlay = shell.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) is "Full player play audio" or "Full player pause audio");
        Require(fullPlay.Width >= 68 && fullPlay.Height >= 68,
            "The full player uses a large primary transport target.");
        var fullSeek = shell.GetVisualDescendants().OfType<Slider>()
            .Single(s => AutomationProperties.GetName(s) == "Seek audio in full player");
        Require(fullSeek.IsEnabled, "The full player seek slider becomes interactive once duration is known.");
        seeked = null;
        var fullSeekPoint = fullSeek.TranslatePoint(new Point(fullSeek.Bounds.Width * 0.5, fullSeek.Bounds.Height * 0.5), window)!.Value;
        var fullSeekPointer = new Pointer(105, PointerType.Touch, true);
        TouchPress(fullSeek, window, fullSeekPointer, fullSeekPoint);
        fullSeek.Value = 90;
        TouchRelease(fullSeek, window, fullSeekPointer, fullSeekPoint);
        Require(seeked is { } fullSeekPosition && Math.Abs(fullSeekPosition.TotalSeconds - 90) < 0.1,
            $"The full player seek slider commits its dragged value (got {seeked?.TotalSeconds:F1}s).");
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "2 of 5 · 4.2 MB") &&
            shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "3:00"),
            "The full player shows queue position, file size and total duration.");
        var openQueue = shell.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Open audio queue");
        Require(openQueue.IsVisible && openQueue.IsEffectivelyVisible, "The full player exposes the chat audio queue.");
        openQueue.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Audio in this chat") &&
            shell.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Current track Night track") &&
            shell.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Play Encore from queue"),
            "The queue panel lists every audio item in the conversation and highlights the current one.");
        Capture(window, captures, "now-playing-queue.png");
        shell.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Play Encore from queue")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(queuePick == 2, "Choosing a queue row jumps directly to that track.");
        await SettleAsync(window);
        Capture(window, captures, "now-playing-full.png");
        openQueue.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        shell.UpdateMediaQueue(Enumerable.Range(0, 240)
            .Select(i => new AudioPlaybackItem($"track-{i}", $"track-{i}.mp3", $"Track {i + 1}", 2_000_000))
            .ToArray(), 0);
        await SettleAsync(window);
        int visibleQueueRows = shell.GetVisualDescendants().OfType<Button>()
            .Count(b => AutomationProperties.GetName(b)?.EndsWith(" from queue", StringComparison.Ordinal) == true);
        Require(visibleQueueRows is > 0 and < 60,
            $"A large audio queue virtualizes off-screen rows, rendered {visibleQueueRows} of 240.");
        shell.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Back to player")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        shell.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Close full player")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(!shell.FullMediaPlayerVisible && shell.MediaBarVisible,
            "Closing the full player returns to the docked bar without stopping audio.");
        pause.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        close.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(toggles == 1 && closes == 1, "Now-playing controls raise playback actions.");
        shell.HideMediaBar();
        Require(!shell.MediaBarVisible, "Closing the player hides the now-playing bar.");
        window.Width = 420;
        window.Height = 760;
        await SettleAsync(window);
        shell.SelectConversation("mira");
        await SettleAsync(window);
        shell.ShowMediaBar("Night track", TimeSpan.FromMinutes(3), hasPrevious: true, hasNext: true,
            playbackRate: 1, repeat: MediaRepeatMode.Off, volume: 0.7, detail: "2 of 5 · 4.2 MB");
        shell.UpdateMediaBar(TimeSpan.FromSeconds(19), TimeSpan.FromMinutes(3), playing: true);
        await SettleAsync(window);
        var narrowBar = shell.GetVisualDescendants().OfType<Border>()
            .Single(b => AutomationProperties.GetName(b) == "Audio player");
        var narrowOrigin = narrowBar.TranslatePoint(default, window)!.Value;
        Require(narrowBar.IsVisible && narrowOrigin.X >= -0.5 &&
            narrowOrigin.X + narrowBar.Bounds.Width <= window.Bounds.Width + 0.5,
            "The compact player fits the narrow chat width without clipping.");
        Require(shell.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Playback speed 1×")
            .IsEffectivelyVisible,
            "Compact playback keeps the speed control reachable.");
        Capture(window, captures, "now-playing-bar-narrow.png");
        shell.Back();
        await SettleAsync(window);
        var listBar = shell.GetVisualDescendants().OfType<Border>()
            .Single(b => AutomationProperties.GetName(b) == "Audio player");
        Require(listBar.IsVisible && !listBar.GetVisualAncestors().OfType<ChatPane>().Any(),
            "Leaving a compact chat keeps the audio bar docked on the Messages list.");
        Capture(window, captures, "now-playing-messages-list.png");
        shell.SelectConversation("mira");
        await SettleAsync(window);
        shell.HideMediaBar();
        int retries = 0;
        shell.MediaRetryRequested += () => retries++;
        shell.ShowMediaLoading("Night track", hasPrevious: true, hasNext: true, playbackRate: 1,
            repeat: MediaRepeatMode.Off, volume: 0.7, detail: "2 of 5 · 4.2 MB");
        shell.UpdateMediaLoadingProgress(1024 * 1024, 4 * 1024 * 1024);
        shell.UpdateMediaBar(TimeSpan.FromSeconds(46), TimeSpan.FromMinutes(3), playing: true);
        await SettleAsync(window);
        var downloadProgress = shell.GetVisualDescendants().OfType<ProgressBar>()
            .Single(p => p.IsEffectivelyVisible && p.Bounds.Width > 100);
        Require(!downloadProgress.IsIndeterminate && Math.Abs(downloadProgress.Value - 1024 * 1024) < 1,
            "A remote audio download shows determinate byte progress.");
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Downloading 1 MB of 4 MB"),
            "The full player shows downloaded bytes while fetching audio.");
        Require(!shell.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Play audio").IsEnabled,
            "Playback stays disabled until the audio has downloaded and opened.");
        Capture(window, captures, "now-playing-downloading.png");
        shell.MarkMediaOpening();
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Opening audio…"),
            "The player reports the decode step after downloading finishes.");
        shell.ShowMediaError("Night track", "Couldn't download this audio. Check your connection and try again.");
        await SettleAsync(window);
        var retryAudio = shell.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Retry audio");
        Require(retryAudio.IsEnabled && shell.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text == "Couldn't download this audio. Check your connection and try again."),
            "A failed download leaves a retry action instead of silently dropping the player.");
        Capture(window, captures, "now-playing-error.png");
        retryAudio.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(retries == 1, "Retry asks the host to load the same queued track again.");
        shell.UpdateMediaQueue([new AudioPlaybackItem("voice", "note", "Voice message", 24000, IsVoice: true)], 0);
        shell.ShowMediaBar("Voice message", TimeSpan.FromSeconds(12));
        await SettleAsync(window);
        var previousTrack = shell.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Previous track");
        Require(!previousTrack.IsVisible, "A voice note has no previous track control.");
        Capture(window, captures, "voice-transport.png");
        shell.UpdateMediaQueue([new AudioPlaybackItem("one", "one.mp3", "Night track", 1_000_000)], 0);
        shell.ShowMediaBar("Night track", TimeSpan.FromMinutes(3));
        await SettleAsync(window);
        Require(!previousTrack.IsVisible,
            "A single-song queue hides unusable previous/next controls instead of showing dead buttons.");
        shell.UpdateMediaQueue([new AudioPlaybackItem("one", "one.mp3", "Night track", 1_000_000),
            new AudioPlaybackItem("two", "two.mp3", "Next track", 1_000_000)], 0);
        await SettleAsync(window);
        Require(previousTrack.IsVisible, "Returning to a multi-track queue restores navigation controls.");
        shell.Navigate(AppRoute.Friends);
        await SettleAsync(window);
        var rootBar = shell.GetVisualDescendants().OfType<Border>()
            .Single(b => AutomationProperties.GetName(b) == "Audio player");
        Require(shell.MediaBarVisible && rootBar.IsEffectivelyVisible,
            "Playback stays docked on non-Messages root screens.");
        shell.Navigate(AppRoute.Messages);
        await SettleAsync(window);
        shell.HideMediaBar();
        shell.SetMediaPlaybackAvailable(false);
        shell.ShowMediaBar("Should hide", TimeSpan.FromSeconds(10));
        Require(!shell.MediaBarVisible, "Unavailable playback hides the now-playing bar.");
    }

    private static async Task ExerciseStatusBannerAsync(MainWindow window, string? captures)
    {
        window.Width = 1120;
        window.Height = 740;
        var shell = PreviewWorkspace.Create();
        window.SetView(shell);
        await SettleAsync(window);
        shell.ShowOperationError("Couldn't save this setting.");
        await SettleAsync(window);
        var banner = shell.GetVisualDescendants().OfType<Border>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Status");
        Require(!shell.SheetVisible && banner.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.Text == "Couldn't save this setting."),
            "Recoverable failures use a non-blocking status banner instead of a modal sheet.");
        Capture(window, captures, "status-banner.png");
        banner.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Dismiss")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(!banner.IsVisible, "The status banner dismisses without blocking the workspace.");
    }

    private static async Task ExerciseAudioCardActionAsync(MainWindow window, string? captures)
    {
        var audio = new MessageEntry("aud", "You", "", "12:33", true, false, MessageDeliveryState.Delivered,
            Attachment: new AttachmentInfo("Night walk.m4a", AttachmentKind.Audio, 2400000));
        var chat = MakeChat("mira", "Mira", [audio]) with { PeerAccountId = new string('a', 64) };
        var snapshot = WorkspaceSnapshot.Empty with
        {
            AccountHandle = "preview",
            AccountDisplayName = "Layout preview",
            Conversations = [chat],
            Friends = [new FriendEntry(chat.ContactId, "Mira", chat.Handle, "M", FriendTrustState.Verified,
                "fixture", null, true)]
        };
        var shell = new AppShellView(snapshot);
        shell.SetPreviewMessagingAccess(true);
        shell.SetMediaPlaybackAvailable(true);
        window.Width = 1120;
        window.Height = 740;
        window.SetView(shell);
        await SettleAsync(window);
        shell.SelectConversation("mira");
        await SettleAsync(window);
        shell.DebugChatPane.SetMessagingAccess(true, false, true);
        await SettleAsync(window);
        int toggles = 0, queueStarts = 0;
        shell.MediaTogglePlaybackRequested += () => toggles++;
        shell.AudioQueueRequested += (_, _, _) => queueStarts++;
        shell.UpdateMediaQueue([new AudioPlaybackItem("aud", "Night walk.m4a", "Night walk", 2400000)], 0);
        shell.ShowMediaBar("Night walk", TimeSpan.FromSeconds(290), detail: "4:50 · 2.3 MB");
        shell.UpdateMediaBar(TimeSpan.FromSeconds(42), TimeSpan.FromSeconds(290), playing: true);
        await SettleAsync(window);
        var pauseCard = shell.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Pause Night walk.m4a");
        pauseCard.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(toggles == 1 && queueStarts == 0,
            "Clicking the active audio card pauses instead of restarting its queue.");
        shell.UpdateMediaBar(TimeSpan.FromSeconds(42), TimeSpan.FromSeconds(290), playing: false);
        await SettleAsync(window);
        var playCard = shell.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Play Night walk.m4a");
        playCard.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(toggles == 2 && queueStarts == 0,
            "Clicking a paused audio card resumes instead of starting another queue.");
        UiTheme.Apply(UiTheme.Snow);
        await SettleAsync(window);
        Capture(window, captures, "audio-card-snow.png");
        var openSnowPlayer = shell.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Open audio player");
        openSnowPlayer.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Capture(window, captures, "now-playing-full-snow.png");
        shell.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Close full player")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        UiTheme.Apply(UiTheme.Obsidian);
        await SettleAsync(window);
        shell.SetPreviewMessagingAccess(false);
        shell.HideMediaBar();
    }
    private static async Task ExerciseAlbumAudioOrderingAsync(MainWindow window, string? captures)
    {
        var albumId = Guid.NewGuid();
        var messages = new[]
        {
            new MessageEntry("album-a", "You", "", "14:28", true, false, MessageDeliveryState.Delivered,
                Album: new AttachmentAlbumItem(albumId, 0, 2),
                Attachment: new AttachmentInfo("a.jpg", AttachmentKind.Image, 1000)),
            new MessageEntry("album-song", "You", "", "14:28", true, false, MessageDeliveryState.Delivered,
                Attachment: new AttachmentInfo("song.m4a", AttachmentKind.Audio, 1000)),
            new MessageEntry("album-b", "You", "", "14:28", true, false, MessageDeliveryState.Delivered,
                Album: new AttachmentAlbumItem(albumId, 1, 2),
                Attachment: new AttachmentInfo("b.jpg", AttachmentKind.Image, 1000))
        };
        var pane = new ChatPane();
        pane.SetMessagingAccess(true, false, true);
        window.Width = 1120;
        window.Height = 740;
        window.SetView(pane);
        await SettleAsync(window);
        pane.LoadConversation(MakeChat("mira", "Mira", messages), "", null, false);
        await SettleAsync(window);
        var audioButton = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Play song.m4a");
        Require(audioButton.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "14:28"),
            "A song before a collapsed album member still shows its timestamp on the compact second line.");
        pane.ClearPrivateText();
    }
    private static async Task ExerciseMobileAudioReviewAsync(MainWindow window, string? captures)
    {
        using var image = new SKBitmap(96, 96);
        using (var canvas = new SKCanvas(image))
        {
            canvas.Clear(new SKColor(0x36, 0x46, 0x54));
            using var paint = new SKPaint { Color = new SKColor(0xF2, 0xD7, 0x8A), IsAntialias = true };
            canvas.DrawCircle(48, 48, 24, paint);
        }
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 90);
        byte[] artwork = encoded.ToArray();
        var draft = new AttachmentDraft(Guid.NewGuid(), new AttachmentInfo("Night walk.m4a", AttachmentKind.Audio, 2400000), false);
        var chat = MakeChat("mira", "Mira", []) with
        {
            PeerAccountId = new string('a', 64),
            AttachmentDrafts = [draft]
        };
        var pane = new ChatPane();
        pane.SetMessagingAccess(true, false, true);
        window.Width = 410;
        window.Height = 780;
        window.SetView(pane);
        await SettleAsync(window);
        pane.LoadConversation(chat, "Keep caption", null, true);
        await SettleAsync(window);
        Guid? previewDraft = null;
        pane.MediaDraftReviewRequested += (entry, selected) =>
        {
            if (entry.Id == chat.Id) previewDraft = selected.Id;
        };
        pane.ShowMobileAttachmentReviewForPreview(chat.Id);
        await SettleAsync(window);
        var playPreview = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Play audio preview");
        Require(playPreview.Width == 64 && playPreview.Height == 64, "Audio review exposes a large play target.");
        var square = pane.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Width == 240 && b.Height == 240 && b.Child is Grid);
        Require(square.CornerRadius.TopLeft >= 18 && square.ClipToBounds,
            "Audio review replaces the stretched horizontal band with a square clipped artwork tile.");
        var activeTile = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Remove Night walk.m4a" &&
                b.GetVisualAncestors().OfType<Border>().Any(a => a.ZIndex == 2));
        Require(activeTile.GetVisualDescendants().OfType<Border>().All(b =>
                b.BorderThickness.Left < 2 && b.BorderThickness.Top < 2 && b.BorderThickness.Right < 2 && b.BorderThickness.Bottom < 2),
            "The active review thumbnail has no pale outer border over its rounded clip.");
        playPreview.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(previewDraft == draft.Id, "The audio review play action asks the host to preview this exact draft.");
        using (var decoded = AttachmentImageDecoder.DecodeThumbnail(artwork, default, 96))
        {
            var bitmap = AttachmentBitmap.Create(decoded);
            Require(pane.SetFileThumbnail(chat.Id, draft.Id, bitmap), "The staged audio artwork loads into its review tile.");
        }
        await SettleAsync(window);
        Require(pane.GetVisualDescendants().OfType<Border>()
                .Where(b => b.Width == 240 && b.Height == 240)
                .SelectMany(b => b.GetVisualDescendants().OfType<Image>())
                .Any(i => i.Source is not null),
            "Embedded cover art appears inside the audio review tile and filmstrip.");
        pane.UpdateAudioPlayback(ChatPane.DraftAudioEventId(draft.Id), TimeSpan.FromSeconds(12), TimeSpan.FromMinutes(3), true);
        await SettleAsync(window);
        Require(pane.GetVisualDescendants().OfType<Button>()
                .Any(b => AutomationProperties.GetName(b) == "Pause audio preview") &&
                pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "0:12 / 3:00"),
            "The audio review reflects live playback state and duration.");
        Capture(window, captures, "mobile-audio-review.png");
        var reviewCaption = pane.GetVisualDescendants().OfType<TextBox>()
            .Single(t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == "Caption for Night walk.m4a" &&
                t.GetVisualAncestors().OfType<Border>().Any(a => a.ZIndex == 2));
        reviewCaption.Text = new string('x', AttachmentDraft.MaxCaptionBytes + 1);
        await SettleAsync(window);
        Require(pane.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                t.IsEffectivelyVisible && t.Text == "1 byte over limit" &&
                t.GetVisualAncestors().OfType<Border>().Any(a => a.ZIndex == 2)),
            "An overlong review caption shows the excess inline before Send.");
        Capture(window, captures, "mobile-audio-review-overlimit.png");
        Require(pane.CloseTransientSearch(), "Back closes the mobile audio review.");
        await SettleAsync(window);
        Require(!pane.GetVisualDescendants().OfType<Button>()
                .Any(b => AutomationProperties.GetName(b) is "Play audio preview" or "Pause audio preview") &&
                pane.CurrentDraft == "Keep caption",
            "Leaving audio review returns to the chat and preserves the typed draft.");
        bool sendRequested = false;
        string? sendError = null;
        pane.AttachmentSendRequested += (_, _, _, _) => sendRequested = true;
        pane.AttachmentError += message => sendError = message;
        var sendDraft = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Send attachment");
        sendDraft.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(!sendRequested && sendError == "That caption is too long.",
            "Direct chat Send rejects an overlong pending caption before requesting any attachment transaction.");
        pane.ClearPrivateText();
    }
    private static async Task ExerciseMobileMixedReviewPagingAsync(MainWindow window, string? captures)
    {
        using var image = new SKBitmap(240, 180);
        using (var canvas = new SKCanvas(image))
        {
            canvas.Clear(new SKColor(0x30, 0x42, 0x52));
            using var paint = new SKPaint { Color = new SKColor(0xE8, 0xCF, 0x8A), IsAntialias = true };
            canvas.DrawCircle(120, 90, 58, paint);
        }
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 90);
        byte[] png = encoded.ToArray();
        WriteableBitmap Thumbnail() => AttachmentBitmap.Create(AttachmentImageDecoder.DecodeThumbnail(png, default, 96));
        var photoOne = new AttachmentDraft(Guid.NewGuid(), new("Photo one.png", AttachmentKind.Image, png.Length), false);
        var photoTwo = new AttachmentDraft(Guid.NewGuid(), new("Photo two.png", AttachmentKind.Image, png.Length), false);
        var song = new AttachmentDraft(Guid.NewGuid(), new("Long song.mp3", AttachmentKind.Audio, 2400000), false);
        var chat = MakeChat("mira", "Mira", []) with
        {
            PeerAccountId = new string('a', 64),
            AttachmentDrafts = [photoOne, photoTwo, song]
        };
        AccountAvailability.SetDebugOverride(true);
        var pane = new ChatPane();
        pane.DebugSetMobileFilesPreview(true);
        pane.SetMessagingAccess(true, false, true);
        window.Width = 410;
        window.Height = 780;
        window.SetView(pane);
        await SettleAsync(window);
        pane.LoadConversation(chat, "", null, true);
        await SettleAsync(window);
        var firstThumb = Thumbnail();
        var secondThumb = Thumbnail();
        Require(pane.SetFileThumbnail(chat.Id, photoOne.Id, firstThumb) &&
                pane.SetFileThumbnail(chat.Id, photoTwo.Id, secondThumb),
            "Mixed review fixtures stage ordered photo thumbnails.");
        Require(pane.GetVisualDescendants().OfType<Button>().Any(b =>
                b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Review 3 attachments") &&
                pane.GetVisualDescendants().OfType<Button>().Any(b =>
                b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Send 3 attachments"),
            "Staged drafts keep a separate Review chip and name the composer action Send, not Review.");
        var composerSend = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Send 3 attachments");
        var sendGlyph = composerSend.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().FirstOrDefault();
        Require(sendGlyph is not null &&
                string.Equals(sendGlyph.Data?.ToString(),
                    StreamGeometry.Parse(Icons.Send).ToString(), StringComparison.Ordinal),
            "The composer action beside the Review chip keeps the paper-plane Send glyph.");
        pane.ShowMobileAttachmentReviewForPreview(chat.Id);
        await SettleAsync(window);
        bool ActiveTile(string name) => pane.GetVisualDescendants().OfType<Button>()
            .Any(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == $"Remove {name}" &&
                b.GetVisualAncestors().OfType<Border>().Any(a => a.ZIndex == 2));
        DraftImagePreview VisiblePreview() => pane.GetVisualDescendants().OfType<DraftImagePreview>()
            .Single(p => p.IsEffectivelyVisible);
        Grid AudioPagerHost() => pane.GetVisualDescendants().OfType<Grid>()
            .Single(g => g.IsEffectivelyVisible &&
                AutomationProperties.GetHelpText(g) == "Swipe sideways to switch attachments.");

        var preview = VisiblePreview();
        var forward = new Pointer(701, PointerType.Touch, true);
        var previewCenter = preview.TranslatePoint(new Point(preview.Bounds.Width / 2, preview.Bounds.Height / 2), window)!.Value;
        TouchPress(preview, window, forward, previewCenter);
        TouchMove(preview, window, forward, previewCenter - new Vector(150, 0));
        Require(preview.IsPeeking, "Swiping the first review photo reveals the second photo while dragging.");
        TouchRelease(preview, window, forward, previewCenter - new Vector(150, 0));
        for (int i = 0; i < 60 && !ActiveTile("Photo two.png"); i++) await Task.Delay(20);
        await SettleAsync(window);
        Require(ActiveTile("Photo two.png") && VisiblePreview().IsVisible,
            "The photo review pager advances to the second ordered image.");

        var audio = new Pointer(702, PointerType.Touch, true);
        preview = VisiblePreview();
        previewCenter = preview.TranslatePoint(new Point(preview.Bounds.Width / 2, preview.Bounds.Height / 2), window)!.Value;
        TouchPress(preview, window, audio, previewCenter);
        TouchMove(preview, window, audio, previewCenter - new Vector(150, 0));
        TouchRelease(preview, window, audio, previewCenter - new Vector(150, 0));
        for (int i = 0; i < 80 && !ActiveTile("Long song.mp3"); i++) await Task.Delay(20);
        string visibleActions = string.Join(", ", pane.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible)
            .Select(b => AutomationProperties.GetName(b))
            .Where(n => !string.IsNullOrEmpty(n) && (n.Contains("Remove ") || n.Contains("audio preview"))));
        Require(ActiveTile("Long song.mp3") &&
                pane.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible &&
                    AutomationProperties.GetName(b) == "Play audio preview"),
            $"The mixed review pager opens the song page without a black stage ({visibleActions}).");
        await SettleAsync(window);

        var audioHost = AudioPagerHost();
        int previews = 0;
        pane.MediaDraftReviewRequested += (_, _) => previews++;
        var reverse = new Finger(window);
        var audioCenter = audioHost.TranslatePoint(new Point(audioHost.Bounds.Width / 2, audioHost.Bounds.Height / 2), window)!.Value;
        var playButton = pane.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible &&
            AutomationProperties.GetName(b) == "Play audio preview");
        audioCenter = playButton.TranslatePoint(new Point(playButton.Bounds.Width / 2, playButton.Bounds.Height / 2), window)!.Value;
        reverse.Press(audioCenter);
        Require(reverse.Hit?.GetSelfAndVisualAncestors().OfType<Button>().Any(b =>
            AutomationProperties.GetName(b) == "Play audio preview") == true, "The swipe starts on the song's play button.");
        reverse.Move(audioCenter + new Vector(60, 0), 60);
        reverse.Move(audioCenter + new Vector(150, 0), 120);
        Require(pane.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.IsEffectivelyVisible && t.Text == "Photo two.png"),
            "Swiping back from the song reveals the previous photo while the finger is down.");
        var artwork = Thumbnail();
        Require(pane.SetFileThumbnail(chat.Id, song.Id, artwork),
            "Song artwork arriving mid-swipe is accepted without losing the active review page.");
        Require(ReferenceEquals(audioHost, AudioPagerHost()),
            "A thumbnail update during a swipe keeps the active review pager attached.");
        reverse.Release(audioCenter + new Vector(150, 0), 160);
        Require(previews == 0, "A swipe that starts on the play button does not play the song.");
        for (int i = 0; i < 80 && !ActiveTile("Photo two.png"); i++) await Task.Delay(20);
        Require(ActiveTile("Photo two.png") && VisiblePreview().IsVisible,
            "Swipe back from the song commits to the previous photo after a mid-drag thumbnail update.");
        var removeTile = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Remove Photo two.png");
        var stripContent = (Grid)((Border)removeTile.Content!).Child!;
        var trashDisc = (Border)stripContent.Children.OfType<Border>().Single(b => b.Child is Border).Child!;
        Require(ReferenceEquals(trashDisc.Background, Palette.VoicePlayScrim),
            "The active review tile trash disc uses the shared media scrim token.");
        Capture(window, captures, "mobile-review-mixed-photo.png");

        preview = VisiblePreview();
        var cancel = new Pointer(704, PointerType.Touch, true);
        previewCenter = preview.TranslatePoint(new Point(preview.Bounds.Width / 2, preview.Bounds.Height / 2), window)!.Value;
        TouchPress(preview, window, cancel, previewCenter, 1000);
        TouchMove(preview, window, cancel, previewCenter - new Vector(36, 0), 1200);
        var replacement = Thumbnail();
        Require(pane.SetFileThumbnail(chat.Id, photoOne.Id, replacement) && ReferenceEquals(preview, VisiblePreview()),
            "A thumbnail update during a short drag does not replace the active photo pager.");
        TouchRelease(preview, window, cancel, previewCenter - new Vector(36, 0), 1310);
        await Task.Delay(360);
        Require(ActiveTile("Photo two.png") && VisiblePreview().IsVisible,
            "A canceled mixed-review swipe settles back to the same photo after deferred thumbnails refresh.");
        Capture(window, captures, "mobile-review-mixed-cancel.png");
        var backButton = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Back" &&
                b.GetVisualAncestors().OfType<Border>().Any(a => a.ZIndex == 2));
        backButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        var reviewChip = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Review 3 attachments");
        reviewChip.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(ActiveTile("Photo one.png"),
            "Back from review returns to the chat and the Review chip reopens the selection at the first item.");
        var clipDraft = new AttachmentDraft(Guid.NewGuid(), new AttachmentInfo("clip.mp4", AttachmentKind.Video, 8192), false);
        var clipChat = MakeChat("mira", "Mira", []) with
        {
            PeerAccountId = new string('a', 64),
            AttachmentDrafts = [clipDraft]
        };
        pane.LoadConversation(clipChat, "", null, true);
        await SettleAsync(window);
        pane.ShowMobileAttachmentReviewForPreview(clipChat.Id);
        await SettleAsync(window);
        var playDisc = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Preview video");
        Require(ReferenceEquals(playDisc.Background, Palette.VoicePlayScrim),
            "The mobile video review play disc uses the shared media scrim token.");
        pane.ClearPrivateText();
        AccountAvailability.SetDebugOverride(false);
        window.Width = 1040;
        window.Height = 720;
    }
    private static async Task ExerciseMixedMediaViewerAsync(MainWindow window, string? captures)
    {
        using var image = new SKBitmap(320, 240);
        using (var canvas = new SKCanvas(image))
        {
            canvas.Clear(new SKColor(0x2B, 0x3D, 0x52));
            using var paint = new SKPaint { Color = new SKColor(0xE0, 0xC9, 0x8A), IsAntialias = true };
            canvas.DrawCircle(160, 120, 70, paint);
        }
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 90);
        byte[] png = encoded.ToArray();
        var host = new FixtureVideoHost();
        int imageLoads = 0;
        AttachmentGalleryItem[] items =
        [
            new("a", "First photo", "First caption"),
            new("v", "clip.mp4", "Clip caption", AttachmentKind.Video),
            new("b", "Second photo", null)
        ];
        using var gallery = new AttachmentImageView(items, 1,
            (index, progress, ct) =>
            {
                Interlocked.Increment(ref imageLoads);
                return Task.FromResult<DecodedAttachmentImage?>(AttachmentImageDecoder.Decode(png, ct));
            },
            (index, ct) =>
            {
                using var thumbnail = AttachmentImageDecoder.DecodeThumbnail(png, ct, 64);
                return Task.FromResult<WriteableBitmap?>(AttachmentBitmap.Create(thumbnail));
            },
            cachedFrameLoader: (index, ct) => Task.FromResult<DecodedAttachmentImage?>(AttachmentImageDecoder.Decode(png, ct)),
            videoLoader: (index, progress, ct) => Task.FromResult<VideoPlayerView?>(
                new VideoPlayerView("clip.mp4", host, [1, 2, 3], ct, playOnOpen: true)));
        window.Width = 1120;
        window.Height = 740;
        window.SetView(gallery);
        await SettleAsync(window);
        for (int i = 0; i < 50 && (host.Sessions.Count == 0 || !host.Sessions[0].IsPlaying); i++) await Task.Delay(20);
        Require(host.Sessions.Count == 1 && host.Sessions[0].IsPlaying,
            "Opening a video page in the shared gallery starts playback automatically.");
        Require(AutomationProperties.GetName(gallery) == "Media gallery" &&
                gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "clip.mp4") &&
                gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "2 of 3") &&
                gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Clip caption"),
            "The shared viewer shows the video title, media-neutral counter and caption.");
        var seek = gallery.GetVisualDescendants().OfType<Border>()
            .Single(b => AutomationProperties.GetName(b) == "Seek video");
        Require(seek.Height >= 32 && gallery.GetVisualDescendants().OfType<Button>()
                .Any(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Pause video"),
            "The video page exposes a large seek hit target and an explicit Pause control.");
        gallery.EnableDownloads();
        var more = gallery.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "More options");
        var labels = ((MenuFlyout)more.Flyout!).Items.OfType<MenuItem>().Select(i => i.Header as string).ToArray();
        Require(labels.Contains("Download") && labels.Contains("Download all (3)"),
            "The shared menu offers Download and Download all across mixed photos and video.");
        var thumbs = gallery.GetVisualDescendants().OfType<Button>()
            .Where(b => AutomationProperties.GetName(b)?.StartsWith("View ", StringComparison.Ordinal) == true)
            .Select(b => AutomationProperties.GetName(b)).ToArray();
        Require(thumbs.Contains("View First photo") && thumbs.Contains("View video clip.mp4") && thumbs.Contains("View Second photo"),
            "Mixed filmstrip tiles name their media type.");
        var pause = gallery.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Pause video");
        pause.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(40);
        Require(!host.Sessions[0].IsPlaying && gallery.GetVisualDescendants().OfType<Button>()
                .Any(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Play video"),
            "Pausing the video exposes the centered Play action with fixed contrast.");
        var next = gallery.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Next item");
        next.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        for (int i = 0; i < 40 && !gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "3 of 3"); i++)
            await Task.Delay(20);
        Require(gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Second photo") &&
                gallery.GetVisualDescendants().OfType<Image>().Any(i => i.IsEffectivelyVisible && i.Source is not null) &&
                host.Sessions[0].Disposed,
            "Moving off a video page disposes its playback session and opens the next photo.");
        var previous = gallery.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Previous item");
        previous.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        for (int i = 0; i < 50 && (host.Sessions.Count < 2 || !host.Sessions[1].IsPlaying); i++) await Task.Delay(20);
        Require(host.Sessions.Count == 2 && host.Sessions[1].IsPlaying,
            "Returning to the video creates one fresh session and autoplays again.");
        gallery.PauseForBackground();
        Require(!host.Sessions[1].IsPlaying, "Backgrounding pauses the shared gallery video.");
        var closed = gallery.WaitForCloseAsync(default);
        gallery.Close();
        await closed.WaitAsync(TimeSpan.FromSeconds(1));
        Require(host.Sessions[1].Disposed, "Closing the shared gallery disposes the active video.");

        var lateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lateViewer = new AttachmentImageView(
            [new AttachmentGalleryItem("late", "late.mp4", null, AttachmentKind.Video)], 0,
            (_, _, _) => Task.FromResult<DecodedAttachmentImage?>(null),
            cachedFrameLoader: (_, _) => Task.FromResult<DecodedAttachmentImage?>(null),
            videoLoader: async (_, _, ct) =>
            {
                lateStarted.TrySetResult();
                await lateGate.Task.WaitAsync(ct);
                return new VideoPlayerView("late.mp4", host, [1, 2, 3], ct, playOnOpen: true);
            });
        window.SetView(lateViewer);
        await SettleAsync(window);
        await lateStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        lateViewer.PauseForBackground();
        lateGate.SetResult();
        for (int i = 0; i < 50 && host.Sessions.Count < 3; i++) await Task.Delay(20);
        Require(host.Sessions.Count == 3 && !host.Sessions[2].IsPlaying,
            "A video that finishes loading after background does not start playing.");
        var lateClosed = lateViewer.WaitForCloseAsync(default);
        lateViewer.Close();
        await lateClosed.WaitAsync(TimeSpan.FromSeconds(1));
        Require(host.Sessions[2].Disposed, "Closing a backgrounded late video disposes its session.");
        await using (var suppressed = new VideoPlayerView("background.mp4", host, [1, 2, 3], default,
            playOnOpen: true, canAutoplay: () => false))
        {
            await Task.Delay(40);
            Require(host.Sessions.Count == 4 && !host.Sessions[3].IsPlaying,
                "The player rechecks foreground authorization before starting autoplay.");
        }
        using (var titled = new AttachmentImageView(
            [new AttachmentGalleryItem("a", "Random name one.png", null),
             new AttachmentGalleryItem("b", "Random name two.png", null)], 0,
            (index, progress, ct) => Task.FromResult<DecodedAttachmentImage?>(AttachmentImageDecoder.Decode(png, ct)),
            albumTitle: "Mira"))
        {
            window.SetView(titled);
            await SettleAsync(window);
            Require(titled.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Mira") &&
                    !titled.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Random name one.png"),
                "A grouped viewer keeps the conversation title instead of flashing the first file name.");
            titled.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Next item")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 40 && !titled.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.Text == "2 of 2"); i++) await Task.Delay(20);
            Require(titled.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Mira") &&
                    !titled.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Random name two.png"),
                "Paging grouped media keeps one stable header title instead of swapping file names.");
        }
        Require(AccountHost.SignOutResultMessage(true, false).Contains("didn't confirm", StringComparison.Ordinal) &&
            AccountHost.SignOutResultMessage(true, true) == "Signed out.",
            "Sign-out copy distinguishes confirmed revocation from local-only completion.");
    }
    private static async Task ExerciseComposerInputAsync(MainWindow window)
    {
        var mira = MakeChat("mira", "Mira", [new("m1", "Mira", "Hello", "14:21", false, false, MessageDeliveryState.Delivered)])
            with { PeerAccountId = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" };
        var shell = new AppShellView(WorkspaceSnapshot.Empty with
        {
            AccountHandle = "preview",
            Conversations = [mira],
            Friends = [new FriendEntry(mira.ContactId, "Mira", "mira", "M", FriendTrustState.Verified, "fp", null, true)]
        });
        shell.SetPreviewMessagingAccess(true);
        window.Width = 1120;
        window.Height = 740;
        window.SetView(shell);
        await SettleAsync(window);
        shell.SelectConversation("mira");
        await SettleAsync(window);
        var composer = shell.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Message");
        Require(Avalonia.Input.TextInput.TextInputOptions.GetMultiline(composer) &&
                Avalonia.Input.TextInput.TextInputOptions.GetReturnKeyType(composer) == Avalonia.Input.TextInput.TextInputReturnKeyType.Return,
            "The composer asks the on-screen keyboard for a multiline field with a return key instead of Done.");
        composer.Text = "\n\nfirst line";
        await SettleAsync(window);
        Require(composer.Text == "first line", "Leading blank lines are dropped when the composer had no text before them.");
        composer.Text = "\n";
        await SettleAsync(window);
        Require(composer.Text == "", "Pressing Enter in an empty composer leaves the draft empty.");
        composer.Text = "line one\nline two";
        await SettleAsync(window);
        Require(composer.Text == "line one\nline two", "Newlines after typed text still stay in the draft.");
        composer.Text = "line one\n\n\n\n\nline two";
        await SettleAsync(window);
        Require(composer.Text == "line one\n\nline two", "Typing keeps one blank line and collapses a longer run of blank lines.");
        composer.Text = "line one\r\n\r\nline two";
        await SettleAsync(window);
        Require(composer.Text == "line one\n\nline two", "Pasted Windows line endings become line feeds.");
        composer.Text = " \n\n  ";
        await SettleAsync(window);
        Require(composer.Text == "", "Whitespace and blank lines alone do not stay in the composer.");
        composer.Text = "word ";
        await SettleAsync(window);
        Require(composer.Text == "word ", "A trailing space stays while typing so the next word can follow.");
        shell.SelectConversation("mira");
        await SettleAsync(window);
        Require(composer.Text == "word ", "A refresh keeps the space the user is typing.");
        var sent = new List<string>();
        shell.SendTextRequested += (_, _, text, _, _) => sent.Add(text);
        composer.Text = "   \n\n  padded  \n\n\n";
        await SettleAsync(window);
        var sendButton = shell.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Send message");
        Require(sendButton.IsEnabled, "Text with edge whitespace is still sendable.");
        sendButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(sent.SequenceEqual(["padded"]), "Sending trims edge whitespace and blank lines before handing the message over.");
        shell.WriteDraft("  first\n\n\n\n\nsecond  ");
        await SettleAsync(window);
        Require(composer.Text == "first\n\nsecond", "A stored draft is restored without edge whitespace or extra blank lines.");
        shell.WriteDraft("   \n\n  ");
        await SettleAsync(window);
        Require(composer.Text == "", "A whitespace-only draft restores as an empty composer.");
        composer.Text = "";
        await SettleAsync(window);
    }

    private static async Task ExerciseAttachmentSendBridgeAsync(MainWindow window)
    {
        var photo = new AttachmentDraft(Guid.NewGuid(),
            new AttachmentInfo("photo.jpg", AttachmentKind.Image, 128), false);
        var chat = MakeChat("mira", "Mira", []) with
        {
            PeerAccountId = new string('a', 64),
            AttachmentDrafts = [photo]
        };
        var shell = new AppShellView(WorkspaceSnapshot.Empty with
        {
            AccountHandle = "preview",
            Conversations = [chat],
            Friends = [new FriendEntry(chat.ContactId, "Mira", "mira", "M",
                FriendTrustState.Verified, "fixture", null, true)]
        });
        shell.SetPreviewMessagingAccess(true);
        window.SetView(shell);
        await SettleAsync(window);
        shell.SelectConversation("mira");
        shell.DebugChatPane.SetMessagingAccess(true, false, attachmentsAllowed: true);
        await SettleAsync(window);

        string expectedText = "Keep this message with the photo.";
        var composer = shell.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Message");
        composer.Text = expectedText;
        await SettleAsync(window);
        string? sentText = null;
        long sentRevision = -1;
        shell.AttachmentSendRequested += (_, _, _, text, revision) =>
        {
            sentText = text;
            sentRevision = revision;
        };
        composer.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await SettleAsync(window);
        Require(sentText == expectedText && sentRevision >= 0 && composer.Text == expectedText && !shell.SheetVisible,
            "The app bridge sends the typed message with staged media, preserves the draft until accepted, and shows no confirmation.");
    }

    private static async Task ExerciseMessageSearchAsync(MainWindow window)
    {
        var mira = MakeChat("mira", "Mira", [new("m1", "Mira", "Hello", "14:21", false, false, MessageDeliveryState.Delivered)]);
        var ren = MakeChat("ren", "Ren", [new("r1", "Ren", "Later", "13:10", false, false, MessageDeliveryState.Delivered)]);
        var zoeId = new string('e', 64);
        var friends = new[]
        {
            new FriendEntry(mira.ContactId, "Mira", "mira", "M", FriendTrustState.Verified, "fp", null, true),
            new FriendEntry(ren.ContactId, "Ren", "ren", "R", FriendTrustState.Verified, "fp", null, true),
            new FriendEntry(zoeId, "Zoe", "zoe", "Z", FriendTrustState.Verified, "fp", null, false)
        };
        var shell = new AppShellView(WorkspaceSnapshot.Empty with
        {
            AccountHandle = "preview",
            Conversations = [mira, ren],
            Friends = friends
        });
        shell.SetPreviewMessagingAccess(true);
        window.Width = 1120;
        window.Height = 740;
        window.SetView(shell);
        await SettleAsync(window);
        bool HasVisible(string text) => shell.GetVisualDescendants().OfType<Button>()
            .Any(b => b.IsEffectivelyVisible && (AutomationProperties.GetName(b) ?? "").StartsWith(text, StringComparison.Ordinal));
        Button? FindRow(string text) => shell.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => AutomationProperties.GetName(b) == text);
        Require(HasVisible("Mira") && HasVisible("Ren") && !HasVisible("Zoe"), "The chat list shows chats before searching.");
        var search = shell.GetVisualDescendants().OfType<TextBox>().Single(t => t.PlaceholderText == "Search chats and friends");
        static double Luminance(Color c)
        {
            static double Channel(byte v) => v / 255.0 <= 0.03928 ? v / 255.0 / 12.92 : Math.Pow((v / 255.0 + 0.055) / 1.055, 2.4);
            return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        }
        foreach (string theme in new[] { "snow", "dark" })
        {
            shell.SetPreferences(1, true, false, theme);
            foreach (bool focused in new[] { false, true })
            {
                if (focused) search.Focus();
                await SettleAsync(window);
                var hint = search.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PART_Placeholder");
                double text = Luminance(((ISolidColorBrush)hint.Foreground!).Color), back = Luminance(Palette.Raised.Color);
                double contrast = (Math.Max(text, back) + 0.05) / (Math.Min(text, back) + 0.05);
                Require(hint.Opacity == 1 && contrast >= 4.5, $"The search placeholder is readable ({theme}, focused {focused}, {contrast:0.0}:1, opacity {hint.Opacity}).");
            }
        }
        search.Text = "zoe";
        await SettleAsync(window);
        Require(!HasVisible("Mira") && !HasVisible("Ren") && HasVisible("Zoe"), "Searching shows the matching friend without a chat.");
        search.Text = "ren";
        await SettleAsync(window);
        Require(!HasVisible("Mira") && HasVisible("Ren") && !HasVisible("Zoe"), "Searching hides chats that do not match.");
        Require(FindRow("Mira") is null, "Rows that do not match are not kept in the list.");
        var renRow = FindRow("Ren");
        search.Text = "re";
        await SettleAsync(window);
        Require(renRow is not null && ReferenceEquals(FindRow("Ren"), renRow), "Typing in search keeps the rows that still match.");
        search.Text = "nothing-matches";
        await SettleAsync(window);
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "No results"),
            "A search with no matches shows No results.");
        search.Text = "";
        await SettleAsync(window);
        Require(HasVisible("Mira") && HasVisible("Ren") && !HasVisible("Zoe"), "Clearing the search restores the normal chat list.");
    }

    private static async Task ExerciseLargeListAsync(MainWindow window)
    {
        const int count = 3000;
        static string PeerId(int i) => i.ToString("x64");
        var chats = Enumerable.Range(0, count).Select(i => MakeChat($"chat-{i}", $"Contact {i:0000}",
            [new($"m{i}", "x", "Hello", "14:21", false, false, MessageDeliveryState.Delivered)]) with { PeerAccountId = PeerId(i) }).ToList();
        var shell = new AppShellView(WorkspaceSnapshot.Empty with
        {
            AccountHandle = "preview",
            Conversations = chats,
            Friends = [.. chats.Select(c => new FriendEntry(c.ContactId, c.DisplayName, c.DisplayName.Replace(" ", ""), "C",
                FriendTrustState.Verified, "fp", null, true))]
        });
        shell.SetPreviewMessagingAccess(true);
        window.Width = 1120;
        window.Height = 740;
        var timer = Stopwatch.StartNew();
        window.SetView(shell);
        window.UpdateLayout();
        Console.WriteLine($"{count} chats: list ready in {timer.ElapsedMilliseconds} ms.");
        await SettleAsync(window);

        List<Button> Rows() => shell.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("list-row") && b.IsVisible).ToList();
        Button? Row(int i) => Rows().FirstOrDefault(b => AutomationProperties.GetName(b)?.StartsWith($"Contact {i:0000}", StringComparison.Ordinal) == true);
        string? Focused() => Rows().FirstOrDefault(b => b.IsFocused) is { } row ? AutomationProperties.GetName(row) : null;
        void Press(Key key) => ((InputElement)TopLevel.GetTopLevel(shell)!.FocusManager!.GetFocusedElement()!)
            .RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
        Require(shell.VisibleNames.Count == count && Rows().Count is > 5 and < 40, "A long chat list only creates the rows near the viewport.");

        var scroll = shell.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.IsEffectivelyVisible && s.Content is ItemsControl);
        var search = shell.GetVisualDescendants().OfType<TextBox>().Single(t => t.PlaceholderText == "Search chats and friends");
        search.Focus();
        Press(Key.Down);
        Require(Focused() == "Contact 0000", "Down from search lands on the first chat.");
        Press(Key.End);
        await SettleAsync(window);
        Require(Focused() == $"Contact {count - 1:0000}" && scroll.Offset.Y > 1000, "End reaches the last chat even though its row did not exist yet.");
        Press(Key.Up);
        Require(Focused() == $"Contact {count - 2:0000}", "Arrow keys keep working at the end of a long list.");
        Press(Key.Home);
        await SettleAsync(window);
        Require(Focused() == "Contact 0000" && scroll.Offset.Y < 10, "Home returns to the first chat.");

        scroll.Offset = new Vector(0, 40000);
        await SettleAsync(window);
        double held = scroll.Offset.Y;
        var visible = Rows().First(b => b.TranslatePoint(default, scroll) is { Y: > 100 });
        await shell.SetChatSettingsAsync("chat-10", pinned: false, muted: true, archived: false);
        await SettleAsync(window);
        Require(Math.Abs(scroll.Offset.Y - held) < 1 && Rows().Contains(visible), "Changing another chat keeps the scroll position and the visible rows.");

        timer.Restart();
        search.Text = "contact 29";
        window.UpdateLayout();
        Console.WriteLine($"{count} chats: search applied in {timer.ElapsedMilliseconds} ms.");
        await SettleAsync(window);
        Require(shell.VisibleNames.Count == 100 && Row(2900) is not null && scroll.Offset.Y == 0, "Search starts at its first match.");
        search.Text = "";
        await SettleAsync(window);

        await shell.SetChatSettingsAsync($"chat-{count - 1}", pinned: true, muted: false, archived: false);
        await SettleAsync(window);
        Require(shell.VisibleNames[0] == $"Contact {count - 1:0000}" && Row(count - 1) is not null && shell.VisibleNames.Count == count,
            "Pinning the last chat moves it to the top once.");
        shell.SelectConversation("chat-1");
        shell.WriteDraft("Half a thought");
        await SettleAsync(window);
        bool ShowsDraft() => Row(1)!.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Draft: Half a thought");
        Require(ShowsDraft(), "The chat row shows its draft.");
        scroll.Offset = new Vector(0, 40000);
        await SettleAsync(window);
        scroll.Offset = default;
        await SettleAsync(window);
        Require(ShowsDraft(), "The draft is still there after its row was scrolled away and rebuilt.");
        shell.WriteDraft("");
        await SettleAsync(window);
        Require(!ShowsDraft(), "Clearing the draft restores the message preview.");
    }
    private static async Task ExerciseViewerUncachedSwipeAsync(MainWindow window)
    {
        using var bitmap = new SKBitmap(320, 240);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(new SKColor(0x2B, 0x3D, 0x52));
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 90);
        byte[] png = encoded.ToArray();
        var second = new TaskCompletionSource<DecodedAttachmentImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var viewer = new AttachmentImageView(
            [new AttachmentGalleryItem("a", "First photo", null), new AttachmentGalleryItem("b", "Second photo", null)], 0,
            (index, progress, ct) => index == 0
                ? Task.FromResult<DecodedAttachmentImage?>(AttachmentImageDecoder.Decode(png, ct))
                : second.Task.WaitAsync(ct));
        window.Width = 1120;
        window.Height = 740;
        window.SetView(viewer);
        await SettleAsync(window);
        for (int i = 0; i < 50 && !viewer.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "First photo"); i++)
            await Task.Delay(20);
        var scroll = viewer.GetVisualDescendants().OfType<ScrollViewer>().First();
        var start = scroll.TranslatePoint(new Point(700, 370), window)!.Value;
        var pointer = new Pointer(917, PointerType.Touch, true);
        TouchPress(scroll, window, pointer, start);
        TouchMove(scroll, window, pointer, start - new Vector(120, 0));
        TouchMove(scroll, window, pointer, start - new Vector(260, 0));
        TouchRelease(scroll, window, pointer, start - new Vector(260, 0));
        Require(scroll.RenderTransform is TranslateTransform, "A committed swipe moves the visible photo.");
        await Task.Delay(260);
        await SettleAsync(window);
        Require(!viewer.GetVisualDescendants().OfType<Image>().Any(im => im.Source is not null && im.IsEffectivelyVisible),
            "Swiping to a photo that is not cached slides the old photo out instead of back under the new counter.");
        Require(viewer.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                t.IsEffectivelyVisible && t.Text == "Loading photo…"),
            "A loading page shows while the swiped-to photo downloads.");
        second.SetResult(AttachmentImageDecoder.Decode(png, default));
        for (int i = 0; i < 50 && !viewer.GetVisualDescendants().OfType<Image>().Any(im =>
                 im.Source is not null && im.IsEffectivelyVisible); i++)
            await Task.Delay(20);
        Require(viewer.GetVisualDescendants().OfType<Image>().Any(im => im.Source is not null && im.IsEffectivelyVisible),
            "The swiped-to photo appears when it finishes loading.");
        Require(!viewer.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "Loading photo…"),
            "The loading page clears once the swiped-to photo is shown.");
        Require(scroll.RenderTransform is TranslateTransform { X: 0, Y: 0 },
            "The viewer returns the photo to its resting position after loading.");
        var closed = viewer.WaitForCloseAsync(default);
        viewer.Close();
        await closed.WaitAsync(TimeSpan.FromSeconds(1));
    }
    private static async Task ExerciseViewerKeyboardAsync(MainWindow window)
    {
        using var bitmap = new SKBitmap(320, 240);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 90);
        byte[] png = encoded.ToArray();
        using var gallery = new AttachmentImageView(
            [new AttachmentGalleryItem("a", "First photo", null), new AttachmentGalleryItem("b", "Second photo", null)], 0,
            (_, ct) => Task.FromResult<DecodedAttachmentImage?>(AttachmentImageDecoder.Decode(png, ct)));
        gallery.EnableDownloads();
        window.Width = 1120;
        window.Height = 740;
        window.SetView(gallery);
        await SettleAsync(window);
        Button Named(string name) => gallery.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == name);
        InputElement? Focused() => window.FocusManager!.GetFocusedElement() as InputElement;
        void Press(Key key) => (Focused() ?? window).RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });

        await Task.Delay(1400);
        Require(!Named("More options").IsEffectivelyVisible, "The viewer hides its controls when nothing happens.");
        for (int i = 0; i < 4 && !Named("More options").IsFocused; i++) Press(Key.Tab);
        Require(Named("More options").IsFocused, "Tab reaches the hidden controls of the viewer.");
        await Task.Delay(1400);
        Require(Named("More options").IsFocused && Named("More options").IsEffectivelyVisible,
            "The viewer keeps its controls while the keyboard uses them.");

        TouchMove(gallery, window, new Pointer(961, PointerType.Mouse, true), new Point(640, 300));
        Named("Zoom in").Focus(NavigationMethod.Pointer);
        await Task.Delay(1400);
        Require(!Named("Zoom in").IsEffectivelyVisible, "After the mouse, the controls hide again.");
        Press(Key.Right);
        await SettleAsync(window);
        Require(gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "2 of 2"),
            "The arrow keys still turn the page after a clicked button has hidden.");

        TouchMove(gallery, window, new Pointer(961, PointerType.Mouse, true), new Point(640, 310));
        Named("More options").Flyout!.ShowAt(Named("More options"));
        await Task.Delay(1400);
        Require(Named("More options").Flyout!.IsOpen && Named("More options").IsEffectivelyVisible,
            "The open download menu stays open while it is read.");
        gallery.Close();

        var host = new FixtureVideoHost();
        using var clip = new AttachmentImageView([new AttachmentGalleryItem("clip", "clip.mp4", null, AttachmentKind.Video)], 0,
            (_, _, _) => Task.FromResult<DecodedAttachmentImage?>(null),
            cachedFrameLoader: (_, _) => Task.FromResult<DecodedAttachmentImage?>(null),
            videoLoader: (_, _, ct) => Task.FromResult<VideoPlayerView?>(
                new VideoPlayerView("clip.mp4", host, [1, 2, 3], ct, playOnOpen: true)));
        window.SetView(clip);
        await SettleAsync(window);
        for (int i = 0; i < 50 && (host.Sessions.Count == 0 || !host.Sessions[0].IsPlaying); i++) await Task.Delay(20);
        clip.Focus();
        Press(Key.Space);
        Require(!host.Sessions[0].IsPlaying, "Space pauses the video.");
        Press(Key.Space);
        Require(host.Sessions[0].IsPlaying, "Space plays it again.");
        for (int i = 0; i < 8 && Focused() is not Button { Name: null } focused || AutomationProperties.GetName(Focused()!) == "Pause video"; i++)
            Press(Key.Tab);
        Require(Focused() is Button, "Tab reaches the buttons of a video.");
        Press(Key.Space);
        Require(host.Sessions[0].IsPlaying, "Space on a button chosen with Tab leaves the video alone.");
        clip.Close();

        var shell = new AppShellView(WorkspaceSnapshot.Empty with
        {
            AccountHandle = "preview",
            Conversations = [MakeChat("chat", "Mira", [new("m1", "x", "Hello", "14:21", false, false, MessageDeliveryState.Delivered)])]
        });
        window.SetView(shell);
        await SettleAsync(window);
        var row = shell.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("list-row") && b.IsEffectivelyVisible);
        row.Focus();
        using var single = new AttachmentImageView("First photo", AttachmentImageDecoder.Decode(png, default));
        Task shown = shell.ShowViewerAsync(single, single.WaitForCloseAsync, default);
        await SettleAsync(window);
        Require(single.IsFocused, "The opened viewer has the keyboard.");
        Press(Key.Escape);
        await shown;
        await SettleAsync(window);
        Require(row.IsFocused, "Closing the viewer gives the keyboard back to where it was opened.");
    }

    private static async Task ExerciseViewerStateAsync(MainWindow window, string? captures)
    {
        using var bitmap = new SKBitmap(320, 240);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0x2B, 0x3D, 0x52));
            using var paint = new SKPaint { Color = new SKColor(0xE0, 0xC9, 0x8A), IsAntialias = true };
            canvas.DrawCircle(160, 120, 70, paint);
        }
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 90);
        byte[] png = encoded.ToArray();
        var secondPhoto = new TaskCompletionSource<DecodedAttachmentImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<AttachmentProgress>? secondProgress = null;
        int thirdFails = 1;
        using var gallery = new AttachmentImageView(
            [new AttachmentGalleryItem("a", "First photo", "First caption"),
             new AttachmentGalleryItem("b", "Second photo", "Second caption"),
             new AttachmentGalleryItem("c", "Third photo", "Third caption")], 0,
            (index, progress, ct) =>
            {
                if (index == 0) return Task.FromResult<DecodedAttachmentImage?>(AttachmentImageDecoder.Decode(png, ct));
                if (index == 1)
                {
                    secondProgress = progress;
                    return secondPhoto.Task.WaitAsync(ct);
                }
                if (Volatile.Read(ref thirdFails) != 0)
                    return Task.FromException<DecodedAttachmentImage?>(new InvalidDataException("Damaged photo."));
                return Task.FromResult<DecodedAttachmentImage?>(AttachmentImageDecoder.Decode(png, ct));
            },
            (index, ct) =>
            {
                using var thumbnail = AttachmentImageDecoder.DecodeThumbnail(png, ct, 64);
                return Task.FromResult<WriteableBitmap?>(AttachmentBitmap.Create(thumbnail));
            });
        window.Width = 1120;
        window.Height = 740;
        window.SetView(gallery);
        await SettleAsync(window);
        for (int i = 0; i < 50 && !gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "First photo"); i++)
            await Task.Delay(20);
        Require(gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "1 of 3"),
            "The viewer loads the first photo before navigating.");
        gallery.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Next item")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        for (int i = 0; i < 80 && secondProgress is null; i++) await Task.Delay(20);
        Require(secondProgress is not null, "The next photo starts loading behind the visible first frame.");
        secondProgress!.Report(new AttachmentProgress(AttachmentPhase.Downloading, 100, 1000));
        await Task.Delay(60);
        await SettleAsync(window);
        Require(!gallery.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                t.IsEffectivelyVisible && (t.Text ?? "").StartsWith("Downloading", StringComparison.Ordinal)),
            "Download progress for the next photo does not flash the loading overlay over the previous frame.");
        await Task.Delay(320);
        await SettleAsync(window);
        Require(gallery.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                t.IsEffectivelyVisible && (t.Text ?? "").StartsWith("Downloading", StringComparison.Ordinal)),
            "A slow download shows its progress instead of leaving the previous photo under the new counter.");
        secondPhoto.SetResult(AttachmentImageDecoder.Decode(png, default));
        for (int i = 0; i < 50 && !gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Second photo"); i++)
            await Task.Delay(20);
        Require(gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "2 of 3") &&
                gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Second caption"),
            "The next photo loads once the download completes.");
        TouchMove(gallery, window, new Pointer(901, PointerType.Mouse, true), new Point(640, 300));
        await SettleAsync(window);
        gallery.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
        for (int i = 0; i < 50 && !gallery.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                 t.IsEffectivelyVisible && t.Text == "This photo couldn't be opened. It may be damaged or in an unsupported format."); i++)
            await Task.Delay(20);
        Require(gallery.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                t.IsEffectivelyVisible && t.Text == "This photo couldn't be opened. It may be damaged or in an unsupported format."),
            "A failed photo load shows an honest error.");
        Require(gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "2 of 3") &&
                !gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "3 of 3") &&
                gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "Second caption") &&
                !gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "Third caption"),
            "A failed page reconciles the counter and caption back to the photo still on screen.");
        Color activeColor = ((ISolidColorBrush)Palette.Primary).Color;
        Border ThumbFrame(string name) => (Border)gallery.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == name).Content!;
        await Task.Delay(240);
        Require(ThumbFrame("View Second photo").BorderBrush is ISolidColorBrush secondBrush && secondBrush.Color == activeColor &&
                ThumbFrame("View Third photo").BorderBrush is ISolidColorBrush thirdBrush && thirdBrush.Color.A < 32,
            "A failed page restores the filmstrip highlight to the photo still on screen.");
        Volatile.Write(ref thirdFails, 0);
        gallery.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Retry item")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        for (int i = 0; i < 50 && !gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Third photo"); i++)
            await Task.Delay(20);
        Require(gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "3 of 3") &&
                gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "Third caption"),
            "Retrying loads the failed target and reconciles the viewer chrome.");
        gallery.Close();

        var host = new FixtureVideoHost();
        using var videoGallery = new AttachmentImageView(
            [new AttachmentGalleryItem("photo", "First photo", null),
             new AttachmentGalleryItem("clip", "clip.mp4", null, AttachmentKind.Video),
             new AttachmentGalleryItem("after", "After video", null)], 0,
            (index, progress, ct) => Task.FromResult<DecodedAttachmentImage?>(AttachmentImageDecoder.Decode(png, ct)),
            cachedFrameLoader: (index, ct) => index == 1
                ? Task.FromResult<DecodedAttachmentImage?>(null)
                : Task.FromResult<DecodedAttachmentImage?>(AttachmentImageDecoder.Decode(png, ct)),
            videoLoader: (index, progress, ct) => Task.FromResult<VideoPlayerView?>(
                index == 1 ? new VideoPlayerView("clip.mp4", host, [1, 2, 3], ct, playOnOpen: true) : null));
        videoGallery.EnableDownloads();
        window.SetView(videoGallery);
        await SettleAsync(window);
        for (int i = 0; i < 50 && !videoGallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "First photo"); i++)
            await Task.Delay(20);
        var videoMore = videoGallery.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "More options");
        for (int i = 0; i < 80 && videoMore.IsEffectivelyVisible; i++) await Task.Delay(50);
        Require(!videoMore.IsEffectivelyVisible, "The viewer controls hide before navigating to a video.");
        int sessionsBefore = host.Sessions.Count;
        var videoScroll = videoGallery.GetVisualDescendants().OfType<ScrollViewer>().First();
        var swipeStart = videoScroll.TranslatePoint(new Point(700, 370), window)!.Value;
        var swipe = new Pointer(909, PointerType.Touch, true);
        TouchPress(videoScroll, window, swipe, swipeStart);
        TouchMove(videoScroll, window, swipe, swipeStart - new Vector(180, 0));
        TouchRelease(videoScroll, window, swipe, swipeStart - new Vector(180, 0));
        for (int i = 0; i < 80 && (host.Sessions.Count == sessionsBefore ||
            !videoGallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "clip.mp4")); i++)
            await Task.Delay(20);
        Require(host.Sessions.Count == sessionsBefore + 1 && host.Sessions[^1].IsPlaying,
            "Swiping from a photo to a video loads and plays that video.");
        Require(!videoMore.IsEffectivelyVisible, "Navigating to a video keeps hidden viewer controls hidden.");
        var videoClosed = videoGallery.WaitForCloseAsync(default);
        videoGallery.Close();
        await videoClosed.WaitAsync(TimeSpan.FromSeconds(1));
        Require(host.Sessions[^1].Disposed, "Closing the viewed video disposes its playback session.");
    }
    private static async Task ExerciseAlbumBubblesAsync(MainWindow window, string? captures)
    {
        var albumId = Guid.NewGuid();
        var images = new List<byte[]>();
        for (int i = 0; i < 5; i++)
        {
            using var bitmap = new SKBitmap(360, 260);
            using var canvas = new SKCanvas(bitmap);
            var shade = (byte)(44 + i * 26);
            canvas.Clear(new SKColor(shade, (byte)(shade + 8), (byte)(shade + 18)));
            using var paint = new SKPaint { Color = new SKColor(210, 216, 224), IsAntialias = true };
            canvas.DrawCircle(90 + i * 38, 130, 56, paint);
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 88);
            images.Add(encoded.ToArray());
        }

        var messages = new List<MessageEntry>();
        for (int i = 0; i < 5; i++)
        {
            messages.Add(new MessageEntry($"album-{i}", "Mira", "", "12:30", false, false,
                MessageDeliveryState.Delivered, "Today",
                Attachment: new AttachmentInfo($"Photo {i + 1}.png", AttachmentKind.Image, images[i].Length,
                    i == 0 ? "Weekend set" : null),
                Album: new AttachmentAlbumItem(albumId, i, 6)));
        }
        var chat = MakeChat("mira", "Mira", messages);
        var pane = new ChatPane();
        pane.SetMessagingAccess(true, false, true);
        pane.CachedImageReader = (chatId, eventId, ct) =>
        {
            if (!eventId.StartsWith("album-", StringComparison.Ordinal)) return Task.FromResult<byte[]?>(null);
            int index = int.Parse(eventId["album-".Length..]);
            return Task.FromResult<byte[]?>(images[index]);
        };
        string? opened = null;
        pane.AttachmentOpenRequested += (_, message) => opened = message.Id;
        window.Width = 1120;
        window.Height = 740;
        window.SetView(pane);
        await SettleAsync(window);
        pane.LoadConversation(chat, "", null, false);
        await SettleAsync(window);
        for (int i = 0; i < 40 && pane.GetVisualDescendants().OfType<Image>().Count(image => image.Source is not null) < 4; i++)
            await Task.Delay(25);
        await SettleAsync(window);

        var tiles = pane.GetVisualDescendants().OfType<Button>()
            .Where(b => AutomationProperties.GetName(b)?.StartsWith("Open Photo ", StringComparison.Ordinal) == true)
            .ToArray();
        Require(tiles.Length == 4, $"An album renders one grouped grid of four visible tiles, found {tiles.Length} buttons.");
        Require(pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "+2"),
            "Albums with more than four items show the remaining count on the last tile.");
        Require(pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Weekend set"),
            "The album caption sits below the grouped grid once.");
        Require(pane.GetVisualDescendants().OfType<Image>().Count(image => image.Source is not null) >= 4,
            "Album tiles load their cached thumbnails.");
        tiles[0].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(opened == "album-0", "Tapping a tile opens that exact album item.");
        Capture(window, captures, "attachment-album.png");
        var moreText = pane.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "+2");
        Require(ReferenceEquals(moreText.Foreground, Brushes.White),
            "The album remaining count uses white on its photo scrim.");
        var singleVideo = MakeChat("mira", "Mira",
        [
            new MessageEntry("clip-1", "Mira", "", "12:31", false, false,
                MessageDeliveryState.Delivered, "Today",
                Attachment: new AttachmentInfo("clip.mp4", AttachmentKind.Video, 2_500_000))
        ]);
        try
        {
            UiTheme.Apply(UiTheme.Snow);
            await SettleAsync(window);
            Require(ReferenceEquals(moreText.Foreground, Brushes.White),
                "The album remaining count stays white on its photo scrim in the Snow theme.");
            Capture(window, captures, "attachment-album-snow.png");
            pane.LoadConversation(singleVideo, "", null, false);
            await SettleAsync(window);
            var sizeText = pane.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Text == AttachmentPresentation.Size(2_500_000));
            var sizePill = (Border)sizeText.Parent!;
            Require(ReferenceEquals(sizePill.Background, Palette.VoicePlayScrim) &&
                    ReferenceEquals(sizeText.Foreground, Brushes.White),
                "The video size pill uses the shared media scrim token with white text.");
        }
        finally
        {
            UiTheme.Apply(UiTheme.Obsidian);
            await SettleAsync(window);
        }
        pane.ClearPrivateText();
    }
    private static async Task ExerciseInteractionPolishAsync(MainWindow window, string? captures)
    {
        var revision = new MessageRevision(2, "rev-2");
        var ownMessage = new MessageEntry("own-edit", "You", "Original text", "12:30", true, false,
            MessageDeliveryState.Delivered, Revision: revision);
        var editChat = MakeChat("mira", "Mira", [ownMessage]) with { PeerAccountId = new string('a', 64) };
        var pane = new ChatPane();
        pane.SetMessagingAccess(true, false, true);
        window.Width = 1120;
        window.Height = 740;
        window.SetView(pane);
        await SettleAsync(window);
        pane.LoadConversation(editChat, "Keep this draft", null, false);
        await SettleAsync(window);
        var ownBubble = pane.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Tag is MessageEntry m && m.Id == "own-edit");
        var ownActionHeaders = ownBubble.ContextMenu!.Items.OfType<MenuItem>()
            .Select(item => item.Header as string).Where(header => header is not null).ToArray();
        int deleteForMe = Array.IndexOf(ownActionHeaders, "Delete for me");
        int deleteForEveryone = Array.IndexOf(ownActionHeaders, "Delete for everyone");
        Require(deleteForMe >= 0 && deleteForEveryone == deleteForMe + 1,
            "Delete for everyone follows Delete for me in the destructive action group.");
        pane.SetCallAccess(true);
        var callButton = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Voice call");
        var attachButton = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Attach file");
        var emojiButton = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Insert emoji");
        var sendButton = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Send message");
        bool callEnabled = callButton.IsEnabled, attachEnabled = attachButton.IsEnabled;
        bool emojiEnabled = emojiButton.IsEnabled, sendEnabled = sendButton.IsEnabled;
        pane.SetMessagingAccess(true, true, true);
        Require(callButton.IsEnabled == callEnabled && attachButton.IsEnabled == attachEnabled &&
                emojiButton.IsEnabled == emojiEnabled && sendButton.IsEnabled == sendEnabled &&
                ownBubble.IsAttachedToVisualTree(),
            "A transient workspace operation does not flicker the call or composer controls.");
        var busyComposer = pane.GetVisualDescendants().OfType<TextBox>()
            .Single(b => AutomationProperties.GetName(b) == "Message");
        Require(!busyComposer.IsReadOnly,
            "A transient operation keeps the composer editable so Android keeps the keyboard open.");
        pane.SetMessagingAccess(true, false, true);
        pane.SetMessagingAccess(false, false, true);
        Require(ownBubble.IsAttachedToVisualTree(),
            "Losing service access keeps local history attached without rebuilding the timeline.");
        pane.SetMessagingAccess(true, false, true);
        var composer = pane.GetVisualDescendants().OfType<TextBox>()
            .Single(b => AutomationProperties.GetName(b) == "Message");
        Require(pane.BeginMessageEdit(editChat, ownMessage, "Original text", revision),
            "Editing brings the message back into the composer.");
        await SettleAsync(window);
        Require(composer.Text == "Original text" && pane.IsEditingMessage && pane.CurrentDraft == "Keep this draft" &&
                pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Editing message"),
            "Edit mode uses the composer and preserves the existing draft separately.");
        var saveEdit = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Save edit");
        Require(saveEdit.IsEnabled, "The composer becomes the save-edit action.");
        string? submittedId = null, submittedText = null;
        pane.EditSubmitRequested += (_, message, text, _) => { submittedId = message.Id; submittedText = text; };
        composer.Text = "Updated text";
        await SettleAsync(window);
        pane.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Save edit")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(submittedId == "own-edit" && submittedText == "Updated text",
            "Saving from the composer submits the exact edit text.");
        pane.CompleteMessageEdit("mira", "own-edit");
        await SettleAsync(window);
        Require(!pane.IsEditingMessage && composer.Text == "Keep this draft",
            "Completing an edit restores the draft that was in the composer before editing.");
        Require(pane.BeginMessageEdit(editChat, ownMessage, "Original text", revision),
            "A second edit can start after the draft is restored.");
        composer.Text = "Discard me";
        await SettleAsync(window);
        pane.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Cancel edit")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(!pane.IsEditingMessage && composer.Text == "Keep this draft",
            "Cancelling an edit restores the original composer draft without losing it.");
        pane.ClearPrivateText();

        string longBody = string.Concat(Enumerable.Repeat("Long sentence for paging. ", 150)).Trim();
        var longMessage = new MessageEntry("long-one", "Mira", longBody, "12:31", false, false, MessageDeliveryState.Delivered);
        var longPane = new ChatPane();
        window.SetView(longPane);
        await SettleAsync(window);
        longPane.LoadConversation(MakeChat("mira", "Mira", [longMessage]), "", null, false);
        await SettleAsync(window);
        var more = longPane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Show more of this message");
        TextBlock LongText() => longPane.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Text?.Contains("Long sentence", StringComparison.Ordinal) == true)
            .OrderByDescending(t => t.Text!.Length).First();
        Require(LongText().Text!.Length <= 720, "A long message renders only its first bounded chunk.");
        more.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(LongText().Text!.Length > 1500, "More expands the next chunk instead of showing the whole message at once.");
        longPane.ClearPrivateText();

        var savedDirectory = Directory.CreateTempSubdirectory("yinwyr-saved-ui-");
        byte[] savedKey = RandomNumberGenerator.GetBytes(32);
        byte[] savedAccount = FixtureId("me");
        byte[] savedDevice = FixtureId("me")[..16];
        byte[] savedPeer = FixtureId("mira");
        EncryptedVault? savedVault = null;
        AppShellView? savedShell = null;
        try
        {
            savedVault = EncryptedVault.OpenOrCreate(Path.Combine(savedDirectory.FullName, "vault.db"), savedKey);
            savedVault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                byte[] zero = new byte[32];
                cmd.CommandText = """
                    INSERT INTO account_meta(id,account_id,handle,display_name,own_device_id,is_approving_device,
                        service_p256_priv,service_p256_pub,mls_sig_priv,mls_sig_pub,archive_writer_priv,archive_writer_pub,
                        wrapped_admin_priv,head_digest,hw_recovery_gen,hw_sequence,hw_deletion_floor,hw_witness_ts,
                        is_retired,is_frozen)
                    VALUES(1,$account,'me','Me',$device,1,$zero,$zero,$zero,$zero,$zero,$zero,NULL,$zero,1,1,0,0,0,0);
                    """;
                cmd.Parameters.AddWithValue("$account", savedAccount);
                cmd.Parameters.AddWithValue("$device", savedDevice);
                cmd.Parameters.AddWithValue("$zero", zero);
                cmd.ExecuteNonQuery();
            });
            var saved = savedVault.EnsureSavedConversation() ?? throw new InvalidOperationException();
            long savedRevision = savedVault.SaveDraftRevision(saved.ChatId, "Saved note", 99);
            savedVault.AppendSavedText(saved.ChatId, "Saved note", null, 1700000100, savedRevision);
            savedVault.UpsertContact(new StoredContact(savedPeer, new byte[32], "mira", "Mira",
                FriendTrustState.Verified, null, null, "fp", null, 1));
            savedVault.EnsureConversation(new StoredConversation("direct-chat", savedPeer,
                RandomNumberGenerator.GetBytes(32), false, false, false, 1700000200));
            savedVault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at,is_unread)
                    VALUES('mira-note','direct-chat',$peer,$device,1,'text','Hello',5,1700000200,0);
                    """;
                cmd.Parameters.AddWithValue("$peer", savedPeer);
                cmd.Parameters.AddWithValue("$device", new byte[16]);
                cmd.ExecuteNonQuery();
            });
            byte[] renPeer = FixtureId("ren");
            savedVault.UpsertContact(new StoredContact(renPeer, new byte[32], "ren", "Ren",
                FriendTrustState.Verified, null, null, "fp-ren", null, 1));
            savedVault.EnsureConversation(new StoredConversation("ren-chat", renPeer,
                RandomNumberGenerator.GetBytes(32), false, false, false, 1700000300));
            savedVault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at,is_unread)
                    VALUES('ren-note','ren-chat',$peer,$device,1,'text','Ready',5,1700000300,0);
                    """;
                cmd.Parameters.AddWithValue("$peer", renPeer);
                cmd.Parameters.AddWithValue("$device", new byte[16]);
                cmd.ExecuteNonQuery();
            });
            byte[] ayaPeer = FixtureId("aya");
            savedVault.UpsertContact(new StoredContact(ayaPeer, new byte[32], "aya", "Aya",
                FriendTrustState.Verified, null, null, "fp-aya", null, 1));
            savedVault.EnsureConversation(new StoredConversation("aya-chat", ayaPeer,
                RandomNumberGenerator.GetBytes(32), false, false, false, 1700000250));
            savedVault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at,is_unread)
                    VALUES('aya-note','aya-chat',$peer,$device,1,'text','See you',5,1700000250,0);
                    """;
                cmd.Parameters.AddWithValue("$peer", ayaPeer);
                cmd.Parameters.AddWithValue("$device", new byte[16]);
                cmd.ExecuteNonQuery();
            });
            foreach (var (handle, name, chatId, timestamp) in new[]
            {
                ("kai", "Kai", "kai-chat", 1700000240L),
                ("lina", "Lina", "lina-chat", 1700000230L),
                ("noor", "Noor", "noor-chat", 1700000220L)
            })
            {
                byte[] extraPeer = FixtureId(handle);
                savedVault.UpsertContact(new StoredContact(extraPeer, new byte[32], handle, name,
                    FriendTrustState.Verified, null, null, "fp-" + handle, null, 1));
                savedVault.EnsureConversation(new StoredConversation(chatId, extraPeer,
                    RandomNumberGenerator.GetBytes(32), false, false, false, timestamp));
                savedVault.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                            body_text,delivery_state,created_at,is_unread)
                        VALUES($event,$chat,$peer,$device,1,'text','Hello',5,$ts,0);
                        """;
                    cmd.Parameters.AddWithValue("$event", handle + "-note");
                    cmd.Parameters.AddWithValue("$chat", chatId);
                    cmd.Parameters.AddWithValue("$peer", extraPeer);
                    cmd.Parameters.AddWithValue("$device", new byte[16]);
                    cmd.Parameters.AddWithValue("$ts", timestamp);
                    cmd.ExecuteNonQuery();
                });
            }
            string savedEventId = savedVault.BuildWorkspaceSnapshot(false, false).Conversations
                .Single(c => c.Id == saved.ChatId).Messages.Single().Id;

            window.Width = 1120;
            window.Height = 740;
            savedShell = await AppShellView.OpenLocalWorkspaceAsync(savedVault);
            window.SetView(savedShell);
            await SettleAsync(window);
            Capture(window, captures, "saved-messages-list.png");
            Require(savedShell.VisibleNames.FirstOrDefault() == "Saved messages",
                "Saved Messages is the first conversation row in Messages.");
            bool invites = AccountAvailability.CanInviteContacts;
            AccountAvailability.SetDebugOverride(true);
            savedShell.Navigate(AppRoute.Friends);
            async Task RequireAddFriendAsync(bool button, string? note, string message)
            {
                await SettleAsync(window);
                var notes = savedShell.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.IsEffectivelyVisible && t.Text is "Sign in to add friends." or "Adding friends needs a connection.")
                    .Select(t => t.Text).ToArray();
                Require(notes.SequenceEqual(note is null ? [] : new[] { note }) && button == savedShell.GetVisualDescendants().OfType<Button>()
                    .Any(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Add friend"), message);
            }
            savedShell.SetServiceAccess(false, false);
            await RequireAddFriendAsync(false, "Adding friends needs a connection.", "Offline, Friends says why Add friend is missing.");
            Capture(window, captures, "friends-offline.png");
            savedShell.SetServiceAccess(true, false, signInNeeded: true);
            await RequireAddFriendAsync(false, "Sign in to add friends.", "A refused session asks for a sign-in, not a connection.");
            savedShell.SetServiceAccess(true, true);
            await RequireAddFriendAsync(true, null, "With a session, Friends offers Add friend and drops the note.");
            savedShell.SetServiceAccess(false, false);
            AccountAvailability.SetDebugOverride(invites);
            savedShell.Navigate(AppRoute.Messages);
            await SettleAsync(window);
            savedShell.SelectConversation(saved.ChatId);
            await SettleAsync(window);
            Capture(window, captures, "saved-messages-conversation.png");
            var savedPane = savedShell.GetVisualDescendants().OfType<ChatPane>().Single();
            Require(savedPane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "On this device"),
                "Saved messages identifies the scope of the current conversation.");
            Require(!savedPane.GetVisualDescendants().OfType<Button>()
                    .Single(b => AutomationProperties.GetName(b) == "More actions").IsEffectivelyVisible,
                "Saved Messages has no chat settings menu.");
            var savedComposer = savedPane.GetVisualDescendants().OfType<TextBox>()
                .Single(b => AutomationProperties.GetName(b) == "Message");
            savedComposer.Text = "Private note";
            await SettleAsync(window);
            var savedSend = savedPane.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Send message");
            Require(savedSend.IsEnabled, "Saved Messages can be written to without a service session.");
            string? sentSavedText = null;
            bool sentFromSavedConversation = false;
            savedPane.SendRequested += (chat, text, _) =>
            {
                sentSavedText = text;
                sentFromSavedConversation = chat.IsSelfConversation;
            };
            savedSend.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(sentSavedText == "Private note" && sentFromSavedConversation,
                "Saved Messages sends through the ordinary conversation composer.");

            var savedBubble = savedPane.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Tag is MessageEntry m && m.Id == savedEventId);
            var savedMenu = savedBubble.ContextMenu!.Items.OfType<MenuItem>()
                .Select(item => item.Header?.ToString()).ToArray();
            Require(savedMenu.Contains("Edit message") && savedMenu.Contains("Delete message") &&
                    !savedMenu.Contains("Delete for me") && !savedMenu.Contains("Save to Saved messages"),
                "Saved Messages offers normal own-message edits and deletes without bookmark actions.");

            savedShell.SetPreviewMessagingAccess(true);
            savedShell.SelectConversation("direct-chat");
            await SettleAsync(window);
            Border MiraBubble() => savedShell.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Tag is MessageEntry m && m.Id == "mira-note");
            void OpenForward()
            {
                MiraBubble().ContextMenu!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Forward"))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            }
            OpenForward();
            await SettleAsync(window);
            var saveDestination = savedShell.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Saved messages destination");
            var renDestination = savedShell.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Forward to Ren");
            var forwardSend = savedShell.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("primary") && Equals(b.Content, "Forward"));
            Require(saveDestination.TranslatePoint(default, savedShell)!.Value.Y <
                    renDestination.TranslatePoint(default, savedShell)!.Value.Y,
                "Saved Messages is the first forward destination above contacts.");
            Require(!forwardSend.IsEnabled, "Forwarding waits for a destination selection.");
            Capture(window, captures, "forward-sheet.png");
            string? quickSavedEvent = null;
            savedShell.SaveMessageToSavedRequested += (_, message) => quickSavedEvent = message.Id;
            saveDestination.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            Require(forwardSend.IsEnabled && Equals(forwardSend.Content, "Save to Saved messages"),
                "Selecting Saved Messages names the primary save action.");
            forwardSend.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            Require(quickSavedEvent == "mira-note" && !savedShell.SheetVisible,
                "Saving to Saved Messages needs no extra confirmation dialog.");

            OpenForward();
            await SettleAsync(window);
            var contactFilter = savedShell.GetVisualDescendants().OfType<TextBox>()
                .Single(b => AutomationProperties.GetName(b) == "Search contacts");
            contactFilter.Text = "zzz";
            await SettleAsync(window);
            Require(!savedShell.GetVisualDescendants().OfType<Button>()
                    .Any(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Forward to Ren"),
                "Contact search filters forward destinations locally.");
            contactFilter.Text = "";
            await SettleAsync(window);
            var forwardDestination = savedShell.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Forward to Ren");
            forwardSend = savedShell.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("primary") && Equals(b.Content, "Forward"));
            Require(!forwardSend.IsEnabled, "Forwarding to another person waits for an explicit selection and send.");
            string? forwardedChat = null, forwardedEvent = null;
            savedShell.ForwardTextRequested += (_, chatId, _, eventId, _) =>
            {
                forwardedChat = chatId;
                forwardedEvent = eventId;
            };
            forwardDestination.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            Require(forwardSend.IsEnabled && Equals(forwardSend.Content, "Forward to Ren"),
                "Selecting a contact names and enables the explicit Forward action.");
            forwardSend.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(forwardedChat == "ren-chat" && forwardedEvent == "mira-note",
                "Forwarding sends the selected message to the chosen contact.");
            savedPane.ClearPrivateText();
        }
        finally
        {
            if (savedShell is not null) await savedShell.CloseLocalWorkspaceAsync();
            savedVault?.Dispose();
            CryptographicOperations.ZeroMemory(savedKey);
            if (Directory.Exists(savedDirectory.FullName)) savedDirectory.Delete(true);
        }

        AccountAvailability.SetDebugOverride(true);
        try
        {
            var savedAttachment = new MessageEntry("saved-photo", "You", "photo.png", "14:30", true, false,
                MessageDeliveryState.Saved, Attachment: new AttachmentInfo("photo.png", AttachmentKind.Image, 2048));
            var savedAttachmentChat = new ConversationEntry("saved-attachment", "Saved messages", "", "", "photo.png", "14:30",
                0, true, false, false, FriendTrustState.Verified, null, [savedAttachment],
                PeerAccountId: new string('b', 64), Kind: ConversationKind.SavedMessages);
            var offlineSavedPane = new ChatPane();
            offlineSavedPane.SetLocalWorkspace();
            offlineSavedPane.SetMessagingAccess(false, false, false);
            window.SetView(offlineSavedPane);
            await SettleAsync(window);
            offlineSavedPane.LoadConversation(savedAttachmentChat, "", null, false);
            await SettleAsync(window);
            Require(offlineSavedPane.GetVisualDescendants().OfType<Button>()
                    .Single(b => AutomationProperties.GetName(b) == "Attach file").IsEffectivelyVisible,
                "Saved Messages keeps local attachments available without a service session.");
            Require(offlineSavedPane.GetVisualDescendants().OfType<Button>()
                    .Any(b => AutomationProperties.GetName(b) == "Open photo.png"),
                "Saved attachments render as local media instead of unavailable files.");
            offlineSavedPane.ClearPrivateText();
        }
        finally
        {
            AccountAvailability.SetDebugOverride(false);
        }
    }

    private static async Task ExerciseLazyHistoryAsync(MainWindow window, string? captures)
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-lazy-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] peer = FixtureId("peer");
        byte[] otherPeer = FixtureId("other");
        EncryptedVault? vault = null;
        AppShellView? shell = null;
        try
        {
            vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            vault.EnsureConversation(new StoredConversation("chat", peer, new byte[32], false, false, false, 1));
            vault.EnsureConversation(new StoredConversation("other", otherPeer, new byte[32], false, false, false, 2));
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n<300)
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at,is_unread)
                    SELECT printf('m%04d',n),'chat',$peer,$device,n,'text','History '||printf('%04d',n),5,1700000000+n*60,0 FROM numbers;
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at,is_unread)
                    VALUES('o1','other',$otherPeer,$device,1,'text','Other chat',4,1700000000,0);
                    """;
                cmd.Parameters.AddWithValue("$peer", peer);
                cmd.Parameters.AddWithValue("$otherPeer", otherPeer);
                cmd.Parameters.AddWithValue("$device", new byte[16]);
                cmd.ExecuteNonQuery();
            });

            window.Width = 1120;
            window.Height = 740;
            shell = await AppShellView.OpenLocalWorkspaceAsync(vault);
            window.SetView(shell);
            await SettleAsync(window);
            shell.SelectConversation("chat");
            await SettleAsync(window);

            var pane = shell.GetVisualDescendants().OfType<ChatPane>().Single();
            var list = pane.GetVisualDescendants().OfType<ItemsControl>()
                .Single(c => c.ItemsPanelRoot is VirtualizingStackPanel);
            var scroll = list.GetVisualAncestors().OfType<ScrollViewer>().First();
            Require(list.ItemCount == 48, $"Opening page expected 48 rows, found {list.ItemCount}.");

            scroll.Offset = new Vector(scroll.Offset.X, 0);
            await SettleAsync(window);
            await SettleAsync(window);
            Require(list.ItemCount == 198, $"Older page should add 150 rows, found {list.ItemCount} total.");
            var firstBubble = pane.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Tag is MessageEntry m && m.Id == "m0253");
            double firstY = firstBubble.TranslatePoint(default, scroll)!.Value.Y;
            Require(firstY >= -firstBubble.Bounds.Height && firstY <= scroll.Viewport.Height,
                $"First page merge moved the reading anchor outside the viewport (y={firstY:F1}).");
            scroll.Offset = new Vector(scroll.Offset.X, 0);
            await SettleAsync(window);
            await SettleAsync(window);
            Require(list.ItemCount == 300, $"Scrolling to the top should merge the older page, found {list.ItemCount} rows.");
            var anchorBubble = pane.GetVisualDescendants().OfType<Border>()
                .SingleOrDefault(b => b.Tag is MessageEntry m && m.Id == "m0103");
            Require(anchorBubble is not null, "The old top message stays resident after older messages merge above it.");
            var anchorY = anchorBubble!.TranslatePoint(default, scroll)!.Value.Y;
            Require(anchorY >= -anchorBubble!.Bounds.Height && anchorY <= scroll.Viewport.Height,
                $"The old top message stays near the viewport after paging (y={anchorY:F1}).");
            scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, scroll.Offset.Y + anchorY));
            await SettleAsync(window);
            var anchor = pane.CaptureHistoryPosition();
            Require(anchor.MessageId == "m0103" && Math.Abs(anchor.Top) <= 8,
                $"Reading position should settle on the same message at the top, got {anchor.MessageId ?? "none"} at {anchor.Top:F1}.");
            Capture(window, captures, "history-lazy-loaded.png");

            shell.SelectConversation("other");
            await SettleAsync(window);
            shell.SelectConversation("chat");
            Require(list.ItemCount == 150, "Returning to a cached chat paints its saved window immediately.");
            await SettleAsync(window);
            var restored = pane.CaptureHistoryPosition();
            Require(restored.MessageId == "m0103", $"Returning to the chat should restore the reading anchor, got {restored.MessageId ?? "none"}.");
            Require(list.ItemCount == 150, $"The restored window holds 150 messages around the anchor, found {list.ItemCount} rows.");

            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at,is_unread)
                    VALUES('m0301','chat',$peer,$device,301,'text','History 0301',5,1700000000+301*60,0);
                    """;
                cmd.Parameters.AddWithValue("$peer", peer);
                cmd.Parameters.AddWithValue("$device", new byte[16]);
                cmd.ExecuteNonQuery();
            });
            await shell.RefreshLocalWorkspaceAsync();
            await SettleAsync(window);
            Require(pane.CaptureHistoryPosition().MessageId == "m0103",
                "Refreshing while reading history must keep the reading anchor.");
            Require(list.ItemCount == 150,
                $"Refreshing while reading history must keep the loaded range, found {list.ItemCount} rows.");

            scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
            await SettleAsync(window);
            await SettleAsync(window);
            Require(list.ItemCount == 274,
                $"Scrolling to the bottom should merge the newer page, found {list.ItemCount} rows.");
            Require(pane.CaptureHistoryPosition().FollowLatest,
                "Loading the newest page follows the latest message.");

            scroll.Offset = new Vector(scroll.Offset.X, 0);
            await SettleAsync(window);
            await SettleAsync(window);
            Require(list.ItemCount == 301,
                $"Loading the rest of the older pages should reach the start, found {list.ItemCount} rows.");

            await shell.CloseLocalWorkspaceAsync();
            shell = null;
        }
        finally
        {
            if (shell is not null) await shell.CloseLocalWorkspaceAsync();
            vault?.Dispose();
            CryptographicOperations.ZeroMemory(key);
            if (Directory.Exists(directory.FullName)) directory.Delete(true);
        }

        var messages = Enumerable.Range(0, 3).Select(i => new MessageEntry($"pull-{i}", "Mira", $"Pull check {i}", "12:30",
            false, false, MessageDeliveryState.Delivered)).ToArray();
        var pullPane = new ChatPane();
        pullPane.SetLocalWorkspace();
        window.SetView(pullPane);
        await SettleAsync(window);
        pullPane.LoadConversation(MakeChat("mira", "Mira", messages), "", null, false);
        await SettleAsync(window);
        var pullList = pullPane.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.ItemsPanelRoot is VirtualizingStackPanel);
        var pullScroll = pullList.GetVisualAncestors().OfType<ScrollViewer>().First();
        var origin = pullScroll.TranslatePoint(new Point(80, 80), window)!.Value;
        var pointer = new Pointer(211, PointerType.Touch, true);
        TouchPress(pullScroll, window, pointer, origin);
        TouchMove(pullScroll, window, pointer, origin + new Vector(0, 70));
        Require(pullList.RenderTransform is TranslateTransform { Y: > 1 },
            "Pulling down at the top translates the timeline for the overscroll cue.");
        Require(pullScroll.Offset.Y <= 0.5, "The overscroll pull keeps the timeline at its top offset.");
        TouchRelease(pullScroll, window, pointer, origin + new Vector(0, 70));
        var settle = new List<double>();
        for (int i = 0; i < 10; i++)
        {
            await Task.Delay(12);
            settle.Add((pullList.RenderTransform as TranslateTransform)?.Y ?? 0);
        }
        Require(settle.Zip(settle.Skip(1), (a, b) => b <= a + 0.001).All(step => step),
            "The overscroll release eases back from where the pull stopped instead of snapping to the top first.");
        Require(settle.Distinct().Count() >= 2 && settle[^1] < settle[0] - 1,
            "The overscroll settle actually animates (frames pump and the offset eases down); a frozen transform must not pass.");
        await Task.Delay(200);
        window.UpdateLayout();
        Require(pullList.RenderTransform is not TranslateTransform { Y: > 1 },
            "Releasing the overscroll pull settles the timeline back.");
        var latest = new MessageEntry("latest", "Mira", "Latest message", "12:31", false, false,
            MessageDeliveryState.Delivered);
        var shortChat = MakeChat("mira", "Mira", [latest]) with { HasOlderMessages = true };
        pullPane.LoadConversation(shortChat, "", null, false);
        await SettleAsync(window);
        var olderPagePosition = pullPane.CaptureHistoryPosition(pinShortWindowToTop: true);
        Require(!olderPagePosition.FollowLatest && olderPagePosition.MessageId is null && olderPagePosition.Offset.Y == 0,
            "Prepending older history from a short window asks to stay at the top instead of following the end.");
        var olderMessages = Enumerable.Range(0, 24)
            .Select(i => new MessageEntry($"older-{i}", "Mira", $"Older {i}", "12:00", false, false,
                MessageDeliveryState.Delivered)).ToArray();
        pullPane.LoadConversation(shortChat with { Messages = [.. olderMessages, latest], HasOlderMessages = false },
            "", olderPagePosition, false);
        await SettleAsync(window);
        Require(pullScroll.Offset.Y <= 1 &&
                pullPane.GetVisualDescendants().OfType<Border>().Any(b => b.Tag is MessageEntry { Id: "older-0" }),
            "An older page appended above a short window lands at the new top rather than jumping back to the bottom.");
        pullPane.ClearPrivateText();
    }

    // Minimal square GIF89a builder for decoder fixtures: 4-color global table
    // (black, red, green, blue), one full-canvas frame per pixel-index array.
    // LZW data is clear-code-separated literals so every code stays 3 bits.
    private static byte[] GifBytes(int size, params int[][] frames)
    {
        var bytes = new List<byte>();
        bytes.AddRange("GIF89a"u8.ToArray());
        bytes.AddRange(new byte[] { (byte)size, 0, (byte)size, 0, 0x91, 0, 0 });
        bytes.AddRange(new byte[] { 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255 });
        foreach (int[] frame in frames)
        {
            bytes.Add(0x2C);
            bytes.AddRange(new byte[] { 0, 0, 0, 0, (byte)size, 0, (byte)size, 0, 0 });
            bytes.Add(2);
            var codes = new List<int> { 4 };
            foreach (int pixel in frame) { codes.Add(pixel); codes.Add(4); }
            codes.Add(5);
            byte[] packed = new byte[(codes.Count * 3 + 7) / 8];
            int bit = 0;
            foreach (int code in codes)
            {
                int byteIndex = bit / 8;
                int shift = bit % 8;
                packed[byteIndex] |= (byte)(code << shift);
                if (shift > 5 && byteIndex + 1 < packed.Length)
                    packed[byteIndex + 1] |= (byte)(code >> (8 - shift));
                bit += 3;
            }
            for (int offset = 0; offset < packed.Length; offset += 255)
            {
                int count = Math.Min(255, packed.Length - offset);
                bytes.Add((byte)count);
                bytes.AddRange(new ArraySegment<byte>(packed, offset, count));
            }
            bytes.Add(0);
        }
        bytes.Add(0x3B);
        return bytes.ToArray();
    }

    private static async Task ExerciseAttachmentPreviewsAsync(MainWindow window, string? captures)
    {
        using var image = new SKBitmap(480, 300);
        using var canvas = new SKCanvas(image);
        canvas.Clear(new SKColor(0x21, 0x27, 0x2E));
        using var paint = new SKPaint { Color = new SKColor(0xC8, 0xCF, 0xD8), IsAntialias = true };
        canvas.DrawCircle(240, 150, 74, paint);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 90);
        byte[] png = encoded.ToArray();
        byte[] coverPng;
        using (var cover = new SKBitmap(96, 96))
        {
            using var coverCanvas = new SKCanvas(cover);
            coverCanvas.Clear(new SKColor(0xF2, 0xD7, 0x8A));
            using var coverPaint = new SKPaint { Color = new SKColor(0x36, 0x46, 0x54), IsAntialias = true };
            coverCanvas.DrawCircle(48, 48, 22, coverPaint);
            using var coverEncoded = cover.Encode(SKEncodedImageFormat.Png, 90);
            coverPng = coverEncoded.ToArray();
        }

        var chat = MakeChat("mira", "Mira", [
            new MessageEntry("img", "Mira", "Sunset", "12:30", false, false, MessageDeliveryState.Delivered,
                Attachment: new AttachmentInfo("sunset.png", AttachmentKind.Image, png.Length, "Sunset from the pier")),
            new MessageEntry("doc", "You", "Plan", "12:31", true, false, MessageDeliveryState.Delivered,
                Attachment: new AttachmentInfo("roadmap.pdf", AttachmentKind.File, 120000)),
            new MessageEntry("vid", "Mira", "", "12:32", false, false, MessageDeliveryState.Delivered,
                Attachment: new AttachmentInfo("walk.mov", AttachmentKind.Video, 4200000)),
            new MessageEntry("aud", "You", "", "12:33", true, false, MessageDeliveryState.Delivered,
                Attachment: new AttachmentInfo("Night walk.m4a", AttachmentKind.Audio, 2400000)),
            new MessageEntry("aud-art", "Mira", "", "12:34", false, false, MessageDeliveryState.Delivered,
                Attachment: new AttachmentInfo("Bright cover.m4a", AttachmentKind.Audio, 1800000))
        ]);
        var pane = new ChatPane();
        pane.SetMessagingAccess(true, false, true);
        var thumbnailBytes = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pane.CachedImageReader = (chatId, eventId, ct) =>
            eventId == "img" ? thumbnailBytes.Task.WaitAsync(ct) : Task.FromResult<byte[]?>(null);
        pane.CachedAudioReader = (chatId, eventId, ct) =>
        {
            if (eventId == "aud")
                return Task.FromResult<CachedAudioPreview?>(new CachedAudioPreview(TimeSpan.FromSeconds(290), null));
            if (eventId != "aud-art") return Task.FromResult<CachedAudioPreview?>(null);
            using var decoded = AttachmentImageDecoder.DecodeThumbnail(coverPng, ct, 96);
            return Task.FromResult<CachedAudioPreview?>(new CachedAudioPreview(TimeSpan.FromSeconds(200),
                AttachmentBitmap.Create(decoded)));
        };
        window.Width = 1120;
        window.Height = 1000;
        window.SetView(pane);
        await SettleAsync(window);
        pane.LoadConversation(chat, "", null, false);
        await SettleAsync(window);

        var imageButton = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Open sunset.png");
        var frame = (Border)imageButton.Content!;
        Size reservedSize = frame.Bounds.Size;
        thumbnailBytes.SetResult(png);
        for (int i = 0; i < 30 && frame.Child is not Image; i++) await Task.Delay(20);
        await SettleAsync(window);
        Require(imageButton.GetVisualDescendants().OfType<Image>().Any(i => i.Source is not null),
            "A cached verified image attachment shows a thumbnail in the chat bubble.");
        Require(reservedSize.Height > 0 && frame.Bounds.Size == reservedSize,
            "Replacing a placeholder with a photo keeps the timeline row size.");
        Require(imageButton.Classes.Contains("attachment-body"), "The whole media tile is the tap target.");
        Require(pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Sunset from the pier"),
            "Image previews keep the caption under the photo.");
        Require(!pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.StartsWith("Photo ·", StringComparison.Ordinal) == true),
            "Image bubbles do not show a generic photo metadata line under the picture.");
        var fileButton = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Save a copy roadmap.pdf");
        Require(fileButton.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "roadmap.pdf") &&
            fileButton.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.StartsWith("File ·", StringComparison.Ordinal) == true),
            "Non-image attachments use the file tile with kind and size.");
        Require(!fileButton.GetVisualDescendants().OfType<Image>().Any(i => i.Source is not null),
            "Non-image attachments never render an image preview.");
        var fileDetails = fileButton.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.Text?.StartsWith("File ·", StringComparison.Ordinal) == true);
        var fileTime = fileButton.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "12:31");
        Require(Math.Abs(fileDetails.TranslatePoint(default, fileButton)!.Value.Y -
                         fileTime.TranslatePoint(default, fileButton)!.Value.Y) < 2,
            "The file timestamp stays on the file details line.");
        Border MessageBubble(string id) => pane.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Tag is MessageEntry m && m.Id == id);
        Require(MessageBubble("img").Classes.Contains("inline-media") &&
            ReferenceEquals(MessageBubble("img").Background, Brushes.Transparent) &&
            MessageBubble("vid").Classes.Contains("inline-media") &&
            ReferenceEquals(MessageBubble("vid").Background, Brushes.Transparent),
            "Photo and video previews keep their transparent media chrome.");
        var audioBubble = MessageBubble("aud");
        Require(!audioBubble.Classes.Contains("inline-media") &&
            audioBubble.Background is ISolidColorBrush audioFill &&
            audioFill.Color == ((ISolidColorBrush)Palette.Outgoing).Color &&
            audioBubble.BorderBrush is ISolidColorBrush audioStroke &&
            audioStroke.Color == ((ISolidColorBrush)Palette.OutgoingBorder).Color,
            "Song cards sit in normal message bubbles instead of blending into the chat background.");
        var videoButton = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Download walk.mov");
        string? videoDownload = null;
        string? attachmentOpened = null;
        pane.AttachmentDownloadRequested += (_, message) => videoDownload = message.Id;
        pane.AttachmentOpenRequested += (_, message) => attachmentOpened = message.Id;
        videoButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(videoDownload == "vid" && attachmentOpened is null,
            "The video card advertises and requests download explicitly while playback is unavailable.");
        var audioButton = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Play Night walk.m4a");
        for (int i = 0; i < 30 && !audioButton.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text == "4:50 · 2.3 MB"); i++) await Task.Delay(20);
        Require(audioButton.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Night walk") &&
            audioButton.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "4:50 · 2.3 MB") &&
            ReferenceEquals(audioButton.Background, Brushes.Transparent),
            "Audio attachments use one unified bubble with title, duration and size.");
        var audioArtwork = audioButton.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Width == 44 && b.Height == 44 && b.Child is Grid);
        Require(audioArtwork.CornerRadius == new CornerRadius(22) &&
                audioArtwork.GetVisualDescendants().OfType<Viewbox>().Count(v => v.IsEffectivelyVisible) == 1,
            "Audio card uses one leading circular artwork control carrying the play state.");
        var playBadge = audioButton.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Width == 26 && b.Height == 26 && b.Child is ContentControl);
        Require(ReferenceEquals(audioArtwork.Background, Palette.VoicePlaySurface) &&
                ReferenceEquals(audioArtwork.BorderBrush, Palette.VoicePlayBorder) && playBadge.Background is null,
            "The bare song disc keeps one clean fixed-contrast circle without a nested double ring.");
        var idleGlyph = (Avalonia.Controls.Shapes.Path)playBadge.GetVisualDescendants().OfType<Viewbox>()
            .Single(v => v.IsEffectivelyVisible).Child!;
        Require(ReferenceEquals(idleGlyph.Stroke, Palette.VoicePlayInk),
            "The song play glyph stays on the fixed dark ink token in both themes.");
        var artworkButton = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Play Bright cover.m4a");
        for (int i = 0; i < 40 && !artworkButton.GetVisualDescendants().OfType<Image>()
            .Any(image => image.IsVisible && image.Source is not null); i++) await Task.Delay(20);
        var coveredFrame = artworkButton.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Width == 44 && b.Height == 44 && b.Child is Grid);
        var coveredBadge = artworkButton.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Width == 26 && b.Height == 26 && b.Child is ContentControl);
        var coveredGlyph = (Avalonia.Controls.Shapes.Path)coveredBadge.GetVisualDescendants().OfType<Viewbox>()
            .Single(v => v.IsEffectivelyVisible).Child!;
        Require(artworkButton.GetVisualDescendants().OfType<Image>().Any(image => image.IsVisible && image.Source is not null) &&
                ReferenceEquals(coveredBadge.Background, Palette.VoicePlayScrim) &&
                ReferenceEquals(coveredFrame.BorderBrush, Brushes.Transparent) &&
                coveredFrame.BorderThickness == new Thickness(0) &&
                ReferenceEquals(coveredGlyph.Stroke, Brushes.White),
            "Song cover art removes the bare disc ring and puts a fixed dark scrim behind the white play glyph.");
        Capture(window, captures, "attachment-audio-artwork.png");
        UiTheme.Apply(UiTheme.Snow);
        await SettleAsync(window);
        Require(ReferenceEquals(coveredBadge.Background, Palette.VoicePlayScrim) &&
                ReferenceEquals(coveredGlyph.Stroke, Brushes.White) &&
                ReferenceEquals(coveredFrame.BorderBrush, Brushes.Transparent),
            "The cover-art scrim, white glyph and hidden ring stay fixed in Snow.");
        Capture(window, captures, "attachment-audio-artwork-snow.png");
        UiTheme.Apply(UiTheme.Obsidian);
        await SettleAsync(window);
        Require(audioButton.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "12:33") &&
                !audioButton.GetVisualDescendants().OfType<Border>().Any(b => b.Width == 36 && b.Height == 36),
            "Audio keeps timestamp and checks on its second line with no duplicate trailing play control.");
        Require(audioBubble.Bounds.Height is >= 46 and <= 68,
            $"A one-line song bubble stays compact in two rows (height={audioBubble.Bounds.Height:F1}).");
        var idlePlayIcon = ((ContentControl)playBadge.Child!).Content;
        pane.UpdateAudioPlayback("aud", TimeSpan.FromSeconds(42), TimeSpan.FromSeconds(290), playing: true);
        await SettleAsync(window);
        Require(audioButton.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "0:42 / 4:50") &&
            !ReferenceEquals(idlePlayIcon, ((ContentControl)playBadge.Child!).Content),
            "The chat audio card shows live elapsed time and switches to a pause icon while playing.");
        Capture(window, captures, "attachment-audio-playing.png");
        pane.UpdateAudioPlayback(null, TimeSpan.Zero, TimeSpan.Zero, playing: false);
        await SettleAsync(window);
        Require(audioButton.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "4:50 · 2.3 MB"),
            "Leaving playback restores the chat audio card's idle metadata.");
        var pressAudio = new Pointer(106, PointerType.Touch, true);
        var pressPoint = audioButton.TranslatePoint(new Point(24, 24), window)!.Value;
        TouchPress(audioButton, window, pressAudio, pressPoint);
        await Task.Delay(150);
        Require(!pane.GetVisualDescendants().OfType<Border>().Any(b => b.IsVisible &&
                ReferenceEquals(b.Background, Palette.PressOverlay)),
            "Song cards keep immediate button feedback without drawing a second hold veil over the bubble.");
        TouchRelease(audioButton, window, pressAudio, pressPoint);
        string? openedAudio = null;
        pane.AttachmentOpenRequested += (_, message) => openedAudio = message.Id;
        audioButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(openedAudio == "aud", "Tapping an audio card opens it in the player.");
        MessageEntry? requestedDownload = null;
        string? requestedDownloadChat = null;
        pane.AttachmentDownloadRequested += (chatId, message) => { requestedDownloadChat = chatId; requestedDownload = message; };
        var downloadItem = MessageBubble("doc").ContextMenu!.Items.OfType<MenuItem>()
            .Single(i => Equals(i.Header, "Save a copy"));
        downloadItem.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Require(requestedDownload?.Id == "doc" && requestedDownloadChat == "mira",
            "Download from a message menu targets the exact attachment message.");
        Capture(window, captures, "attachment-bubbles.png");
        var remoteChat = MakeChat("mira", "Mira", [
            new MessageEntry("remote-img", "Mira", "", "12:34", false, false, MessageDeliveryState.Delivered,
                Attachment: new AttachmentInfo("Beach.jpg", AttachmentKind.Image, 2048))
        ]);
        pane.LoadConversation(remoteChat, "", null, false);
        await SettleAsync(window);
        for (int i = 0; i < 30 && !pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Tap to load"); i++)
            await Task.Delay(20);
        Require(pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Tap to load"),
            "A remote-only image clearly says it needs loading instead of looking like a broken preview.");
        Capture(window, captures, "attachment-remote-image.png");
        pane.VideoPlaybackAvailable = true;
        pane.ExternalAttachmentOpeningAvailable = true;
        byte[] posterBytes = encoded.ToArray();
        pane.CachedVideoPosterReader = (_, eventId, ct) => Task.FromResult<DecodedAttachmentImage?>(
            eventId == "vid" ? AttachmentImageDecoder.DecodeThumbnail(posterBytes, ct, 320) : null);
        pane.LoadConversation(chat, "", null, false);
        await SettleAsync(window);
        var openFile = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Open roadmap.pdf");
        Require(openFile.Content is Grid { Children.Count: 2 },
            "An openable file uses the card as its only visible action.");
        videoDownload = attachmentOpened = null;
        var playableVideo = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Open video walk.mov");
        Require(playableVideo.Bounds.Height > 100 &&
            playableVideo.GetVisualDescendants().OfType<Image>().Any(i => i.Source is not null),
            "A playable video uses a large preview with its cached poster.");
        playableVideo.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(attachmentOpened == "vid" && videoDownload is null,
            "A playback-capable host opens the selected video without exporting it.");
        pane.SetMessagingAccess(false, false);
        pane.LoadConversation(chat, "", null, false);
        await SettleAsync(window);
        Require(pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Video · Unavailable") &&
            pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Audio · Unavailable"),
            "Stored attachments use an honest unavailable row when the profile cannot open them.");
        pane.ClearPrivateText();
    }

    private static async Task ExerciseEmojiBubblesAsync(MainWindow window, string? captures)
    {
        var chat = MakeChat("mira", "Mira", [
            new MessageEntry("e1", "You", "\U0001F319", "12:30", true, false, MessageDeliveryState.Delivered),
            new MessageEntry("e2", "Mira", "\U0001F525\U0001F389", "12:31", false, false, MessageDeliveryState.Delivered),
            new MessageEntry("t1", "Mira", "Nice \U0001F319", "12:32", false, false, MessageDeliveryState.Delivered),
            new MessageEntry("e4", "Mira", "\U0001F602\u2764\uFE0F\U0001F44D\U0001F525", "12:33", false, false, MessageDeliveryState.Delivered)
        ]);
        var pane = new ChatPane();
        window.Width = 1120;
        window.Height = 740;
        window.SetView(pane);
        await SettleAsync(window);
        pane.LoadConversation(chat, "", null, false);
        await SettleAsync(window);

        Border Bubble(string id) => pane.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Tag is MessageEntry m && m.Id == id);
        var single = Bubble("e1");
        Require(single.Classes.Contains("emoji-only") && ReferenceEquals(single.Background, Brushes.Transparent),
            "A single emoji message renders without a bubble surface.");
        pane.BindTouchMessageActions(single, (MessageEntry)single.Tag!, []);
        Border PressOverlay(Border bubble) => bubble.GetVisualDescendants().OfType<Border>()
            .Single(b => ReferenceEquals(b.Background, Palette.PressOverlay));
        var singleOverlay = PressOverlay(single);
        var finger = new Pointer(495, PointerType.Touch, true);
        var touchAt = single.TranslatePoint(new Point(5, 5), window)!.Value;
        TouchPress(single, window, finger, touchAt);
        Require(!singleOverlay.IsVisible, "Touch-down waits for intent before highlighting a bubble.");
        await Task.Delay(150);
        Require(singleOverlay.IsVisible && !PressOverlay(Bubble("e2")).IsVisible,
            "Touch feedback affects only the pressed bubble.");
        TouchRelease(single, window, finger, touchAt);
        Require(!singleOverlay.IsVisible && ReferenceEquals(single, Bubble("e1")), "A tap restores the same bubble.");
        TouchPress(single, window, finger, touchAt);
        TouchMove(single, window, finger, touchAt + new Vector(0, 20));
        TouchMove(single, window, finger, touchAt);
        await Task.Delay(150);
        Require(!singleOverlay.IsVisible, "Returning within touch slop after a drag cannot revive feedback.");
        TouchRelease(single, window, finger, touchAt + new Vector(0, 20));
        double singleSize = single.GetVisualDescendants().OfType<TextBlock>().Max(t => t.FontSize);
        Require(Math.Abs(singleSize - 46) < 0.1, $"Single emoji size is {singleSize:F1}, expected 46.");
        var pair = Bubble("e2");
        Require(pair.Classes.Contains("emoji-only"), "Two emoji render as a bubbleless emoji block.");
        double pairSize = pair.GetVisualDescendants().OfType<TextBlock>().Max(t => t.FontSize);
        Require(Math.Abs(pairSize - 38) < 0.1, $"Two emoji size is {pairSize:F1}, expected 38.");
        var mixed = Bubble("t1");
        Require(!mixed.Classes.Contains("emoji-only") && ReferenceEquals(mixed.Background, Palette.Incoming),
            "Emoji mixed with text keeps the normal bubble.");
        var four = Bubble("e4");
        Require(!four.Classes.Contains("emoji-only") && ReferenceEquals(four.Background, Palette.Incoming),
            "More than three emoji keeps the normal bubble.");
        Capture(window, captures, "emoji-only-bubbles.png");
        pane.ClearPrivateText();
    }
    private static async Task ExercisePendingSendsAsync(MainWindow window, string? captures)
    {
        var chat = MakeChat("mira", "Mira", [
            new MessageEntry("p1", "You", "Queued offline message", "12:30", true, false, MessageDeliveryState.Queued,
                Cursor: new MessageCursor(100, 1, "p1"), IsPendingSend: true),
            new MessageEntry("p2", "You", "Failed offline message", "12:31", true, false, MessageDeliveryState.Failed,
                Cursor: new MessageCursor(101, 1, "p2"), IsPendingSend: true,
                DeliveryNote: "They recovered their account, so nothing sends until you compare the safety codes."),
            new MessageEntry("r1", "Mira", "Thanks", "12:31", false, false, MessageDeliveryState.Delivered,
                Cursor: new MessageCursor(103, 1, "r1")),
            new MessageEntry("pa", "You", "Weekend photo", "12:32", true, false, MessageDeliveryState.Failed,
                Cursor: new MessageCursor(102, 1, "pa"),
                Attachment: new AttachmentInfo("photo.png", AttachmentKind.Image, 2048, "Weekend photo"),
                IsPendingSend: true,
                DeliveryNote: "Their safety code no longer matches the one saved here. Compare the codes to reconnect.")
        ]) with { PeerAccountId = new string('a', 64) };
        var pane = new ChatPane();
        pane.SetMessagingAccess(true, false, true);
        pane.MessageDetailsReader = (_, _) => null;
        ConversationEntry? cancelledChat = null, retriedChat = null, comparedChat = null;
        MessageEntry? cancelledMessage = null, retriedMessage = null;
        pane.CancelPendingSendRequested += (c, m) => { cancelledChat = c; cancelledMessage = m; };
        pane.RetryPendingSendRequested += (c, m) => { retriedChat = c; retriedMessage = m; };
        pane.CompareCodesRequested += c => comparedChat = c;
        window.Width = 1120;
        window.Height = 740;
        window.SetView(pane);
        await SettleAsync(window);
        pane.LoadConversation(chat, "", null, false);
        await SettleAsync(window);

        Border Bubble(string id) => pane.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Tag is MessageEntry m && m.Id == id);
        var queuedBubble = Bubble("p1");
        Require(queuedBubble.GetVisualDescendants().OfType<Viewbox>().Any(v =>
            AutomationProperties.GetName(v) == "Waiting for network"), "Pending bubble shows the accessible clock state.");
        var queuedHeaders = queuedBubble.ContextMenu!.Items.OfType<MenuItem>().Select(i => i.Header as string).ToArray();
        Require(queuedHeaders.Contains("Cancel send") && queuedHeaders.Contains("Info") && !queuedHeaders.Contains("Retry send"),
            "Queued message menu offers Cancel and Info only.");
        Require(!queuedHeaders.Any(h => h is "Reply" or "Edit message" or "Delete for everyone" or "Forward" or
            "Save to Saved messages" or "Select messages" or "Delete for me"),
            "Pending messages hide actions that require a committed event.");
        var failedBubble = Bubble("p2");
        Require(failedBubble.GetVisualDescendants().OfType<Viewbox>().Any(v =>
            AutomationProperties.GetName(v) == "Couldn't send"), "Failed pending bubble shows the alert state.");
        var failedMenu = failedBubble.ContextMenu!;
        Require(failedMenu.Items.OfType<MenuItem>().Any(i => Equals(i.Header, "Retry send")),
            "Failed pending message offers Retry send.");
        var identityAction = failedBubble.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CompareCodes");
        Require(identityAction.IsVisible && Equals(identityAction.Content, "Compare safety codes"),
            "A failed send that names the safety codes offers the comparison in the bubble.");
        identityAction.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(comparedChat?.Id == "mira", "The bubble opens the safety code comparison for that chat.");

        failedMenu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Retry send"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Require(retriedMessage?.Id == "p2" && retriedChat?.Id == "mira", "Retry send targets the exact pending message.");
        queuedBubble.ContextMenu!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Cancel send"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Require(cancelledMessage?.Id == "p1" && cancelledChat?.Id == "mira", "Cancel send targets the exact pending message.");

        queuedBubble = Bubble("p1");
        queuedBubble.ContextMenu!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Info"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        await SettleAsync(window);
        Require(pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Waiting for network") &&
            !pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "This message is no longer available on this device."),
            "Pending message info shows its queued status instead of a missing-event warning.");
        failedBubble = Bubble("p2");
        failedBubble.ContextMenu!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Info"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        await SettleAsync(window);
        Require(pane.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "They recovered their account, so nothing sends until you compare the safety codes."),
            "Failed pending message info shows the failure reason.");
        var pendingAttachment = Bubble("pa");
        Require(pendingAttachment.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Weekend photo") &&
                pendingAttachment.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                    t.Text == "Their safety code no longer matches the one saved here. Compare the codes to reconnect."),
            "A pending attachment bubble shows its caption and preserved failure reason.");
        Require(pendingAttachment.ContextMenu!.Items.OfType<MenuItem>().Any(i => Equals(i.Header, "Retry send")) &&
                pendingAttachment.ContextMenu.Items.OfType<MenuItem>().Any(i => Equals(i.Header, "Cancel send")),
            "A failed pending attachment keeps retry and cancel actions.");
        Require(window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "Created"),
            "Message info does not give a sent time to a message that was not sent.");
        Capture(window, captures, "pending-sends.png");
        pane.ClearPrivateText();
    }
    private static async Task ExerciseNotificationsAsync(MainWindow window, string? captures)
    {
        var shell = PreviewWorkspace.Create();
        window.Width = 1120;
        window.Height = 740;
        window.SetView(shell);
        await SettleAsync(window);
        shell.Navigate(AppRoute.Settings);
        await SettleAsync(window);
        shell.SelectSettings(SettingsSection.Notifications);
        await SettleAsync(window);
        var toggles = shell.GetVisualDescendants().OfType<ToggleSwitch>().ToArray();
        var enable = toggles.Single(t => AutomationProperties.GetName(t) == "Notifications");
        var sound = toggles.Single(t => AutomationProperties.GetName(t) == "Message sounds");
        var previews = toggles.Single(t => AutomationProperties.GetName(t) == "Notification previews");
        Require(enable.IsChecked != true && sound.IsChecked == true && previews.IsChecked == false,
            "Notifications start off until turned on; sound defaults on and previews stay private.");
        Require(!sound.IsEffectivelyVisible && !previews.IsEffectivelyVisible,
            "Sound and previews stay hidden while notifications are off.");
        enable.IsChecked = false;
        await SettleAsync(window);
        Require(!shell.NotificationsEnabled, "Disabling notifications updates the workspace setting.");
        sound = shell.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => AutomationProperties.GetName(t) == "Message sounds");
        previews = shell.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => AutomationProperties.GetName(t) == "Notification previews");
        Require(!sound.IsEffectivelyVisible && !previews.IsEffectivelyVisible,
            "Sound and previews are hidden while notifications are off.");
        enable.IsChecked = true;
        await SettleAsync(window);
        Require(shell.NotificationsEnabled, "Enabling notifications updates the workspace setting.");
        sound = shell.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => AutomationProperties.GetName(t) == "Message sounds");
        previews = shell.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => AutomationProperties.GetName(t) == "Notification previews");
        Require(sound.IsEffectivelyVisible && previews.IsEffectivelyVisible, "Sound and previews appear once notifications are on.");
        sound.IsChecked = true;
        previews.IsChecked = false;
        await SettleAsync(window);
        Require(shell.NotificationSoundEnabled && !shell.NotificationShowPreview,
            "The sound and preview preferences are independent.");
        var notes = shell.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToArray();
        Require(!notes.Any(t => t.Contains("Message text is never shown", StringComparison.Ordinal)),
            "Notification settings do not carry the old generic privacy line.");
        Capture(window, captures, "settings-notifications.png");

        var toast = new NotificationToastView("Mira", 3);
        bool clicked = false;
        toast.Clicked += () => clicked = true;
        var frame = new Border
        {
            Width = 380, Height = 110, Background = Palette.Canvas, Child = toast,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        toast.Width = 360;
        toast.Height = 86;
        window.SetView(frame);
        await SettleAsync(window);
        Require(toast.Sender == "Mira" && toast.Summary == "3 new messages",
            "Toast describes only the sender and count.");
        Require(toast.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Mira") &&
            toast.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "3 new messages"),
            "Toast renders the sender and count.");
        var toastButton = toast.GetVisualDescendants().OfType<Button>().Single();
        Require(AutomationProperties.GetName(toastButton) == "Mira: 3 new messages",
            "Toast button has an accessible name.");
        toastButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(clicked, "Clicking the toast activates its callback.");
        var previewToast = new NotificationToastView("Mira", 1, preview: "Meet me at 6", showReply: true);
        Require(previewToast.Summary == "Meet me at 6" && previewToast.ReplyBox is not null,
            "A message toast shows an allowed preview and offers a reply field.");
        window.SetView(previewToast);
        await SettleAsync(window);
        string? replyText = null;
        previewToast.ReplySubmitted += text => replyText = text;
        previewToast.ReplyBox!.Text = "On my way";
        await SettleAsync(window);
        previewToast.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Send reply")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(replyText == "On my way", "Submitting a toast reply reports the exact text.");
        Require(NotificationText.Clean("  line one\n\n line two  ") == "line one line two",
            "Notification previews collapse control characters and whitespace.");
        Capture(window, captures, "notification-toast.png");
        var callToast = new NotificationToastView("Mira", 0, incomingCall: true);
        bool answered = false, declined = false;
        callToast.AnswerRequested += () => answered = true;
        callToast.DeclineRequested += () => declined = true;
        Require(callToast.HasCallActions, "A named incoming call toast offers Answer and Decline actions.");
        var callFrame = new Border
        {
            Width = 380, Height = 130, Background = Palette.Canvas, Child = callToast,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        callToast.Width = 360;
        callToast.Height = 116;
        window.SetView(callFrame);
        await SettleAsync(window);
        callToast.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Answer call")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        callToast.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Decline call")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(answered && declined, "Incoming call toast actions raise their callbacks.");
        Capture(window, captures, "notification-call.png");
        var callWindow = new NotificationToastWindow("Mira", 0, incomingCall: true);
        Require(callWindow.IsCall,
            "Incoming call toasts stay visible until answered, declined or cleared.");

        byte[] wav = NotificationChime.CreateWav();
        Require(wav.Length > 44 && wav[0] == (byte)'R' && wav[1] == (byte)'I' && wav[8] == (byte)'W' && wav[9] == (byte)'A',
            "Notification chime is a valid WAV image.");
        int peak = 0;
        for (int i = 44; i + 1 < wav.Length; i += 2)
            peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(wav, i)));
        Require(peak > 100 && peak <= (int)(short.MaxValue * 0.06), $"Chime peak {peak} stays quiet.");
        int samples = (wav.Length - 44) / 2;
        Require(samples is > 6000 and < 12000, $"Chime duration is {samples} samples.");
        window.SetView(PreviewWorkspace.Create());
        await SettleAsync(window);
    }
    private static async Task ExercisePrivacyAsync(MainWindow window, string? captures)
    {
        var shell = PreviewWorkspace.Create();
        window.Width = 1120;
        window.Height = 740;
        window.SetView(shell);
        await SettleAsync(window);
        Require(!shell.GetVisualDescendants().OfType<Button>().Any(b =>
            b.IsVisible && AutomationProperties.GetName(b) == "Lock now"),
            "Normal mode has no lock action.");
        shell.SetPrivacyState(new PrivacyPreferences(AppLockMode.Pin, true), true, true);
        shell.Navigate(AppRoute.Settings);
        shell.SelectSettings(SettingsSection.Privacy);
        await SettleAsync(window);
        Require(shell.GetVisualDescendants().OfType<Button>().Any(b =>
            b.IsVisible && AutomationProperties.GetName(b) == "Lock now"),
            "PIN mode exposes the lock action.");

        var buttons = shell.GetVisualDescendants().OfType<Button>().ToArray();
        var toggles = shell.GetVisualDescendants().OfType<ToggleSwitch>().ToArray();
        Require(toggles.Any(t => AutomationProperties.GetName(t) == "PIN lock" && t.IsChecked == true), "PIN lock toggle is on.");
        Require(!shell.GetVisualDescendants().OfType<TextBlock>().Any(t => (t.Text ?? "").Contains("Secure lock", StringComparison.Ordinal)) &&
                !buttons.Any(b => (b.Content as string ?? "").Contains("Secure lock", StringComparison.Ordinal)),
            "Secure lock is gone from Privacy.");
        bool? cleanMetadataRequested = null;
        shell.CleanMediaMetadataRequested += enabled => cleanMetadataRequested = enabled;
        var cleanMetadataToggle = toggles.Single(t => AutomationProperties.GetName(t) == "Clean media metadata");
        Require(cleanMetadataToggle.IsChecked == true, "Media metadata cleaning is enabled by default.");
        cleanMetadataToggle.IsChecked = false;
        Require(cleanMetadataRequested == false, "Changing media metadata cleaning requests persistence.");
        Require(buttons.Any(b => AutomationProperties.GetName(b) == "Change PIN"), "Change PIN is offered in PIN mode.");
        AppLockMode? requested = null;
        shell.LockModeRequested += mode => requested = mode;
        var pinToggle = toggles.Single(t => AutomationProperties.GetName(t) == "PIN lock");
        pinToggle.IsChecked = false;
        Require(requested == AppLockMode.Normal, "Turning PIN lock off requests the normal mode.");
        bool? protectionRequested = null;
        shell.ScreenProtectionRequested += enabled => protectionRequested = enabled;
        var protectionToggle = toggles.Single(t => AutomationProperties.GetName(t) == "Screen protection (this device)");
        Require(protectionToggle.IsChecked != true, "Screen protection defaults off.");
        protectionToggle.IsChecked = true;
        Require(protectionRequested == true && protectionToggle.IsChecked != true,
            "The screen protection switch keeps its saved value while the change awaits confirmation.");
        bool? downloadVerificationRequested = null;
        shell.DownloadVerificationRequested += enabled => downloadVerificationRequested = enabled;
        var verifyToggle = toggles.Single(t => AutomationProperties.GetName(t) == "Verify downloads");
        Require(verifyToggle.IsChecked != true, "Download verification defaults off.");
        verifyToggle.IsChecked = true;
        Require(downloadVerificationRequested == true && verifyToggle.IsChecked != true,
            "The download switch reflects the saved policy while the change awaits verification.");
        shell.SetPrivacyState(new PrivacyPreferences(AppLockMode.Pin, true, true, true), true, true);
        await SettleAsync(window);
        Require(shell.ProtectScreenContent && shell.GetVisualDescendants().OfType<ToggleSwitch>().Any(t =>
                AutomationProperties.GetName(t) == "Screen protection (this device)" && t.IsChecked == true),
            "Enabled screen protection is reflected in Privacy.");
        Require(shell.GetVisualDescendants().OfType<ToggleSwitch>().Any(t =>
            AutomationProperties.GetName(t) == "Verify downloads" && t.IsChecked == true),
            "The confirmed download preference is shown in Privacy.");
        shell.SetPrivacyState(new PrivacyPreferences(AppLockMode.Pin, true, true, true, false), true, true);
        await SettleAsync(window);
        Require(shell.GetVisualDescendants().OfType<ToggleSwitch>().Any(t =>
            AutomationProperties.GetName(t) == "Clean media metadata" && t.IsChecked == false),
            "The saved metadata preference is reflected in Privacy.");
        Capture(window, captures, "settings-privacy.png");

        var settingsPane = shell.GetVisualDescendants().OfType<SettingsPane>().Single();
        settingsPane.SetLocalWorkspace();
        shell.SetServiceAccess(true, false, signInNeeded: true);
        shell.SetConnectionState(false);
        shell.SelectSettings(SettingsSection.Account);
        shell.SetLocalProfile(new LocalProfile("Device-only name", null));
        await SettleAsync(window);
        var accountButtons = settingsPane.GetVisualDescendants().OfType<Button>().ToArray();
        var accountTexts = settingsPane.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToArray();
        Require(!accountButtons.Any(button => Equals(button.Content, "Sign in again") || AutomationProperties.GetName(button) == "Sign in again") &&
                accountButtons.Any(button => AutomationProperties.GetName(button) == "Sign out") &&
                accountButtons.Any(button => AutomationProperties.GetName(button) == "Lock now"),
            "Offline account settings expose Lock app now (when PIN is on) and Sign out without prompting service sign-in.");
        Require(!accountTexts.Any(text => text.Contains("only visible on this device", StringComparison.OrdinalIgnoreCase) ||
                                         text.Contains("stored on this device", StringComparison.OrdinalIgnoreCase) ||
                                         text.Contains("connected to the service", StringComparison.OrdinalIgnoreCase)) &&
                !accountButtons.Any(button => Equals(button.Content, "Save display name")) &&
                accountButtons.Any(button => AutomationProperties.GetName(button) == "Edit profile"),
            "Account settings purge local-only/offline slop and expose a clean Edit profile entry.");
        bool editProfileOpened = false;
        shell.EditProfileRequested += () => editProfileOpened = true;
        accountButtons.Single(button => AutomationProperties.GetName(button) == "Edit profile")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(editProfileOpened, "Tapping Edit profile requests the unified Edit Profile panel.");
        shell.SetConnectionState(true);
        Require(settingsPane.GetVisualDescendants().OfType<Button>().Any(button => AutomationProperties.GetName(button) == "Sign in again"),
            "A refused service session offers Sign in again when connected.");
        shell.SetPrivacyState(new PrivacyPreferences(AppLockMode.Normal, false), true, true);
        await SettleAsync(window);
        Require(!shell.GetVisualDescendants().OfType<Button>().Any(b =>
            b.IsVisible && AutomationProperties.GetName(b) == "Lock now"),
            "Turning app lock off removes the lock action.");

        var pin = new PinLockView();
        window.SetView(pin);
        await SettleAsync(window);
        var input = pin.GetVisualDescendants().OfType<TextBox>().Single(t => AutomationProperties.GetName(t) == "PIN");
        Require(!input.RevealPassword, "PIN is masked by default.");
        Require(input.FontSize >= 20 && input.MinHeight >= 52, "PIN input is large and touch-friendly.");
        Require(input.Padding.Left >= 40 && Math.Abs(input.Padding.Left - input.Padding.Right) <= 0.5,
            "Centered PIN input reserves equal horizontal padding for the reveal button.");
        Require(!pin.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "YINWYR is locked"), "PIN gate avoids stale lock copy.");
        Require(!pin.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Enter your PIN"), "PIN gate has no redundant title.");
        var show = pin.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Show PIN");
        show.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(input.RevealPassword && AutomationProperties.GetName(show) == "Hide PIN", "Show PIN reveals without replacing the control.");
        show = pin.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Hide PIN");
        show.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(!input.RevealPassword && AutomationProperties.GetName(show) == "Show PIN", "Hide PIN masks again.");
        string? entered = null;
        bool passwordFallback = false;
        pin.UnlockRequested += code => entered = code;
        pin.UsePasswordRequested += () => passwordFallback = true;
        var unlock = pin.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Unlock"));
        unlock.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(pin.HasError && entered is null, "An empty PIN is rejected inline.");
        pin.SetInput("482915");
        unlock = pin.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Unlock"));
        unlock.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(entered == "482915", "Unlock submits the entered PIN.");
        pin.ShowError("That PIN doesn't match. 4 attempts left.");
        Require(input.Text == "" && pin.HasError, "A failed PIN clears the field and keeps the error visible.");
        var passwordButton = pin.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Use password instead");
        passwordButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(passwordFallback, "The PIN gate offers password sign-in instead of a saved internal key.");
        window.Width = 410;
        window.Height = 780;
        await SettleAsync(window);
        Capture(window, captures, "compact-pin-lock.png");

        var generic = new NotificationToastView(null, 0);
        Require(generic.Sender == "YINWYR" && generic.Summary == "New message", "Locked notification is generic.");
        Require(!generic.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("Mira", StringComparison.Ordinal) == true),
            "Locked notification has no sender.");
        Require(AutomationProperties.GetName(generic) == "New message", "Generic notification has an accessible name.");
        var frame = new Border
        {
            Width = 380, Height = 110, Background = Palette.Canvas, Child = generic,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        generic.Width = 360;
        generic.Height = 86;
        window.Width = 1120;
        window.Height = 740;
        window.SetView(frame);
        await SettleAsync(window);
        Capture(window, captures, "notification-generic.png");

        var permissionShell = PreviewWorkspace.Create();
        permissionShell.SetNotificationSettings(false, false, true);
        window.SetView(permissionShell);
        await SettleAsync(window);
        permissionShell.SetNotificationPermissionState(true, false);
        permissionShell.Navigate(AppRoute.Settings);
        permissionShell.SelectSettings(SettingsSection.Notifications);
        await SettleAsync(window);
        bool requestedPermission = false;
        permissionShell.RequestNotificationPermission = () => { requestedPermission = true; return Task.FromResult(false); };
        var enable = permissionShell.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => AutomationProperties.GetName(t) == "Notifications");
        enable.IsChecked = true;
        await SettleAsync(window);
        Require(requestedPermission, "Enabling notifications asks the platform permission hook first.");
        Require(!permissionShell.NotificationsEnabled, "Denied notification permission keeps notifications off.");
        var afterDenied = permissionShell.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => AutomationProperties.GetName(t) == "Notifications");
        Require(afterDenied.IsChecked != true, "Denied notification permission resets the visible toggle.");

        permissionShell.SetNotificationPermissionState(true, true);
        permissionShell.RequestNotificationPermission = () => Task.FromResult(true);
        enable = permissionShell.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => AutomationProperties.GetName(t) == "Notifications");
        enable.IsChecked = true;
        await SettleAsync(window);
        Require(permissionShell.NotificationsEnabled, "Granted notification permission enables notifications.");
        window.Width = 1120;
        window.Height = 740;
    }
    private static async Task ExerciseVoiceNoteAsync(MainWindow window, string? captures)
    {
        using var buffer = new VoiceNoteCaptureBuffer();
        short[] samples = Enumerable.Range(0, VoiceNotePcm.SampleRate)
            .Select(i => (short)(Math.Sin(i * 0.12) * Math.Sin(i * Math.PI / VoiceNotePcm.SampleRate) * 24000)).ToArray();
        buffer.Append(samples);
        var pane = new ChatPane();
        var chat = MakeChat("mira", "Mira",
            [new MessageEntry("voice-fixture", "Mira", "Can you send me a voice note?", "12:30", false, false,
                MessageDeliveryState.Delivered)]);
        pane.LoadConversation(chat, "", null, false);
        window.SetView(pane);
        var pressAt = new Point(180, 250);
        VoiceRecordingGesture Gesture(Pointer pointer) => new(window,
            new PointerPressedEventArgs(pane, pointer, window, pressAt, 1,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
        var tapPointer = new Pointer(501, PointerType.Touch, true);
        using (var tap = Gesture(tapPointer))
        {
            TouchRelease(window, window, tapPointer, pressAt);
            Require(!await tap.WaitForHoldAsync(), "A quick microphone tap does not start recording.");
        }
        var lockPointer = new Pointer(502, PointerType.Touch, true);
        using (var hold = Gesture(lockPointer))
        {
            Require(await hold.WaitForHoldAsync(), "Holding the microphone arms recording.");
            TouchMove(window, window, lockPointer, pressAt - new Vector(0, 90));
            TouchRelease(window, window, lockPointer, pressAt - new Vector(0, 90));
            Require(await hold.Result == VoiceGestureResult.Lock, "Sliding up locks recording and release leaves it running.");
        }
        var sendPointer = new Pointer(503, PointerType.Touch, true);
        using (var hold = Gesture(sendPointer))
        {
            Require(await hold.WaitForHoldAsync(), "Another hold arms independently.");
            TouchRelease(window, window, sendPointer, pressAt);
            Require(await hold.Result == VoiceGestureResult.Stop, "A normal release completes the held recording.");
        }
        using (var recording = new VoiceNoteRecordingView(buffer, touchGesture: false))
        {
            pane.SetVoiceComposer(recording);
            await SettleAsync(window);
            Require(recording.GetVisualDescendants().OfType<VoiceWaveform>().Single().Bounds.Height > 0,
                "The recording waveform is visible.");
            var buttons = recording.GetVisualDescendants().OfType<Button>().ToArray();
            var discard = buttons.Single(b => AutomationProperties.GetName(b) == "Discard recording");
            var pause = buttons.Single(b => AutomationProperties.GetName(b) == "Pause recording");
            var send = buttons.Single(b => AutomationProperties.GetName(b) == "Send voice note");
            Require(!buttons.Any(b => AutomationProperties.GetName(b) == "Stop recording"),
                "Recording has no separate stop square.");
            Require(send.Classes.Contains("primary"), "The recording send control is the primary action.");
            Require(discard.TranslatePoint(default, recording)!.Value.X < pause.TranslatePoint(default, recording)!.Value.X &&
                pause.TranslatePoint(default, recording)!.Value.X < send.TranslatePoint(default, recording)!.Value.X,
                "Delete is left of pause and send is rightmost.");
            Capture(window, captures, "voice-recording-fixture.png");
            recording.RequestPause();
            Require(await recording.NextAction == VoiceRecordingAction.Pause, "Interruption requests a pause.");
            recording.SetPaused(true);
            recording.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Resume recording")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(await recording.NextAction == VoiceRecordingAction.Resume, "Resuming requires an explicit action.");
            recording.SetPaused(false);
            send.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(await recording.NextAction == VoiceRecordingAction.Send, "Send finishes the recording for delivery.");
        }
        var audio = new FixtureVoiceAudio();
        double desktopWidth = window.Width;
        window.Width = 410;
        using (var recording = new VoiceNoteRecordingView(buffer, touchGesture: true, reduceMotion: true))
        {
            pane.SetVoiceComposer(recording);
            await SettleAsync(window);
            Require(!recording.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible &&
                AutomationProperties.GetName(b) == "Send voice note"), "Holding shows gesture guidance in place of hands-free controls.");
            var guide = recording.LockGuide!;
            var mic = recording.HoldMic!;
            Require(!guide.IsVisible, "The lock guide stays hidden until the finger drags upward.");
            recording.SetDragProgress(0, 1);
            await SettleAsync(window);
            Require(guide.IsVisible && guide.TranslatePoint(default, pane) is { } guideAt && mic.TranslatePoint(default, pane) is { } micAt &&
                guideAt.Y > 0 && guideAt.Y + guide.Bounds.Height < micAt.Y && guide.Bounds.Height >= 70,
                "The lock and chevrons fit above the microphone in a narrow chat.");
            Capture(window, captures, "voice-hold-fixture.png");
            recording.ShowHandsFree();
            recording.SetPaused(true);
            var paused = recording.WaitWhilePausedAsync(audio, default);
            await SettleAsync(window);
            var preview = recording.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Play recording");
            preview.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(audio.Started, "Paused touch recording plays the captured samples in place.");
            recording.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Resume recording")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(await paused == VoiceRecordingAction.Resume && audio.Stopped,
                "Resume finishes paused playback before reopening the mic.");
            Require(buffer.Duration == TimeSpan.FromSeconds(1), "Preview leaves the recorded samples available.");
        }
        window.Width = desktopWidth;
        using var note = buffer.Finish();
        using var review = new VoiceNoteReviewView(note, draft: true);
        audio = new FixtureVoiceAudio();
        pane.SetVoiceComposer(review);
        await SettleAsync(window);
        var reviewButtons = review.GetVisualDescendants().OfType<Button>().ToArray();
        var reviewDiscard = reviewButtons.Single(b => AutomationProperties.GetName(b) == "Discard recording");
        var keep = reviewButtons.Single(b => AutomationProperties.GetName(b) == "Keep voice note draft");
        Require(reviewDiscard.TranslatePoint(default, review)!.Value.X < keep.TranslatePoint(default, review)!.Value.X,
            "Draft discard stays on the left, away from keep.");
        Require(keep.Classes.Contains("primary"), "Keeping a draft is the primary review action.");
        Capture(window, captures, "voice-review-fixture.png");
        Task<bool> result = review.RunAsync(audio, note, default);
        review.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Play voice note")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(audio.Started, "Review starts playback only on request.");
        keep.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(await result && audio.Stopped, "Leaving review stops playback before releasing the note.");
        pane.SetVoiceComposer(null);

        pane.ClearPrivateText();
        int waveBytes = VoiceNotePcm.HeaderBytes + VoiceNotePcm.SampleRate * 2;
        var voiceMessage = new MessageEntry("voice-bubble", "Mira", "", "12:31", false, false,
            MessageDeliveryState.Delivered, Attachment: new AttachmentInfo("Voice.wav", AttachmentKind.Voice, waveBytes));
        var voiceChat = MakeChat("mira", "Mira", [voiceMessage]) with { PeerAccountId = new string('a', 64) };
        pane.SetMessagingAccess(true, false, true);
        pane.LoadConversation(voiceChat, "", null, false);
        await SettleAsync(window);
        var voiceBubbleButton = pane.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b)?.StartsWith("Play voice message", StringComparison.Ordinal) == true);
        Require(AutomationProperties.GetName(voiceBubbleButton) == "Play voice message, 0:01",
            "Voice notes render as an inline waveform bubble with their duration.");
        Control? sources = null;
        bool? mediaFilter = null;
        pane.TouchActionsRequested += body => sources = body;
        pane.FilePickerRequested += (_, mediaOnly) => mediaFilter = mediaOnly;
        pane.ShowAttachmentSources();
        var options = ((Grid)sources!).Children.OfType<Button>().ToArray();
        options.Single(b => AutomationProperties.GetName(b) == "Photos and videos")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(mediaFilter == true, "Media selection requests a filtered system picker.");
        options.Single(b => AutomationProperties.GetName(b) == "Files")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(mediaFilter == false, "Files keeps the full document picker available.");
        string? requestedVoice = null;
        pane.AttachmentOpenRequested += (_, message) => requestedVoice = message.Id;
        voiceBubbleButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(requestedVoice == "voice-bubble",
            "Tapping a voice note opens it through the shared media path instead of a full-screen page.");
        byte[] peaks = new byte[32];
        Array.Fill(peaks, (byte)120);
        pane.UpdateVoiceMetadata("voice-bubble", peaks, TimeSpan.FromSeconds(3));
        pane.UpdateAudioPlayback("voice-bubble", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), true);
        await SettleAsync(window);
        Require(AutomationProperties.GetName(voiceBubbleButton) == "Pause voice message, 0:03" &&
                voiceBubbleButton.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "0:03"),
            "Voice bubble switches to the inline playing state from the shared media controller.");
        Capture(window, captures, "voice-message-bubble.png");
        var wave = voiceBubbleButton.GetVisualDescendants().OfType<VoiceMessageWaveform>().Single();
        var finger = new Pointer(496, PointerType.Touch, true);
        var start = wave.TranslatePoint(new Point(4, 12), window)!.Value;
        var end = wave.TranslatePoint(new Point(wave.Bounds.Width * 0.75, 12), window)!.Value;
        TimeSpan? sought = null;
        pane.VoiceSeekRequested += (_, position) => sought = position;
        TouchPress(voiceBubbleButton, window, finger, start);
        TouchMove(voiceBubbleButton, window, finger, start + new Vector(0, 28));
        TouchRelease(voiceBubbleButton, window, finger, end);
        Require(sought is null, "Vertical scrolling across a waveform never seeks.");
        TouchPress(voiceBubbleButton, window, finger, start);
        TouchMove(voiceBubbleButton, window, finger, end);
        Require(sought is null && finger.Captured == wave, "Scrubbing previews locally until release.");
        TouchRelease(voiceBubbleButton, window, finger, end);
        Require(sought?.TotalSeconds is > 2.2 and < 2.3, "Releasing the waveform seeks within the playing note.");
        pane.UpdateAudioPlayback(null, TimeSpan.Zero, TimeSpan.Zero, false);
    }
    private sealed class FixtureVoiceAudio : IVoiceNoteAudio
    {
        public bool Started { get; private set; }
        public bool Stopped { get; private set; }
        public Task<bool> RequestMicrophoneAccessAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task CaptureAsync(VoiceNoteCaptureBuffer buffer, CancellationToken stop) => throw new NotSupportedException();
        public async Task PlayAsync(VoiceNotePcm note, CancellationToken stop)
        {
            Started = true;
            try { await Task.Delay(Timeout.Infinite, stop); }
            finally { Stopped = true; }
        }
    }

    // Expects a fitted photo that fills the width, so one step already leaves something to scroll.
    private static async Task ExerciseWheelZoomAsync(Window window, ScrollViewer scroll, Image photo, string place)
    {
        var pointer = new Point(scroll.Bounds.Width * 0.75, scroll.Bounds.Height / 2);
        double Under() => (scroll.Offset.X + pointer.X - Math.Max(0, (scroll.Bounds.Width - photo.Width) / 2)) / photo.Width;
        double before = Under();
        for (int step = 1; step <= 3; step++)
        {
            photo.RaiseEvent(new PointerWheelEventArgs(photo, new Pointer(960, PointerType.Mouse, true), window,
                scroll.TranslatePoint(pointer, window)!.Value, 1, PointerPointProperties.None, KeyModifiers.None, new Vector(0, 1)));
            await SettleAsync(window);
            Require(Math.Abs(Under() - before) < 0.01,
                $"Step {step} of the wheel in the {place} zooms around the pointer, not away from it ({before:0.00} became {Under():0.00}).");
        }
    }

    private static async Task ExerciseImagePreviewAsync(MainWindow window, string? captures)
    {
        using var source = new SKBitmap(120, 80);
        using (var canvas = new SKCanvas(source))
        {
            canvas.Clear(SKColors.DarkSlateGray);
            using var paint = new SKPaint { Color = SKColors.LightGray, IsAntialias = true };
            canvas.DrawCircle(60, 40, 24, paint);
        }
        using var image = SKImage.FromBitmap(source);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90) ?? throw new Exception("Fixture encoding failed.");
        byte[] encoded = data.ToArray();
        try
        {
            byte[] sticker = StickerImageEncoder.Create(encoded, default);
            try
            {
                LocalSticker.ValidatePng(sticker);
                Guid stickerId = Guid.NewGuid();
                var picker = new MediaPicker(_ => { }, 360, offerStickers: true);
                picker.SetStickersAvailable(true);
                picker.SetViewport(360, 520);
                picker.StickerLoader = _ => Task.FromResult<IReadOnlyList<StickerEntry>>(
                    [new StickerEntry(new LocalSticker(stickerId, "Circle", true, 0), sticker.ToArray())]);
                StickerAction? pickedAction = null;
                Guid pickedId = default;
                picker.StickerActionRequested += (action, id) => { pickedAction = action; pickedId = id; };
                window.Width = 420;
                window.Height = 760;
                window.SetView(picker);
                await SettleAsync(window);
                picker.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Stickers")
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await SettleAsync(window);
                Require(picker.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Stickers selected"),
                    "Stickers open inside the emoji picker instead of a separate page.");
                Require(picker.GetVisualDescendants().OfType<TextBox>().Single(t => AutomationProperties.GetName(t) == "Search stickers").IsEffectivelyVisible,
                    "Sticker search lives in the picker panel.");
                Capture(window, captures, "sticker-picker-panel.png");
                picker.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Send sticker Circle")
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Require(pickedAction == StickerAction.Select && pickedId == stickerId, "The local sticker can be selected from the picker.");
                picker.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Manage stickers")
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await SettleAsync(window);
                Require(picker.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Unfavorite sticker"),
                    "Sticker management stays in the same picker panel.");

                var emptyPicker = new MediaPicker(_ => { }, 360, docked: true, offerStickers: true);
                emptyPicker.SetStickersAvailable(true);
                emptyPicker.SetViewport(360, 520);
                window.SetView(emptyPicker);
                await SettleAsync(window);
                emptyPicker.ToggleStickerPage();
                await SettleAsync(window);
                Require(emptyPicker.GetVisualDescendants().OfType<Button>().Any(b =>
                        b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Add sticker") &&
                    emptyPicker.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                        t.IsEffectivelyVisible && t.Text == "No stickers yet") &&
                    !emptyPicker.GetVisualDescendants().OfType<TextBox>()
                        .Any(t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == "Search stickers"),
                    "An empty sticker panel centres one clear add-sticker action.");
                Capture(window, captures, "sticker-empty-panel.png");
                window.Width = 1120;
                window.Height = 740;
                using var creation = new StickerCreationView(sticker, "Circle");
                window.SetView(creation);
                await SettleAsync(window);
                Task<string?> name = creation.WaitForNameAsync(default);
                creation.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Save sticker"))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Require(await name == "Circle", "Sticker creation requires an explicit save.");
            }
            finally { CryptographicOperations.ZeroMemory(sticker); }
            using var decoded = AttachmentImageDecoder.Decode(encoded);
            Require(decoded.Width == 120 && decoded.Height == 80 && decoded.Pixels.Length == 120 * 80 * 4,
                "A supported image decodes to a bounded bitmap.");
            try { using var invalid = AttachmentImageDecoder.Decode([1, 2, 3]); throw new Exception("Invalid image accepted."); }
            catch (InvalidDataException) { }
            try { using var mismatch = AttachmentImageDecoder.Decode(encoded, default, "photo.png"); throw new Exception("Mismatched image extension accepted."); }
            catch (InvalidDataException) { }
            byte[] exif = [0xff, 0xe1, 0, 0x22, 0x45, 0x78, 0x69, 0x66, 0, 0,
                0x49, 0x49, 0x2a, 0, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0];
            byte[] rotated = [.. encoded.AsSpan(0, 2), .. exif, .. encoded.AsSpan(2)];
            try
            {
                using var oriented = AttachmentImageDecoder.Decode(rotated);
                Require(oriented.Width == 80 && oriented.Height == 120, "Image orientation is applied before display.");
            }
            finally { CryptographicOperations.ZeroMemory(rotated); }
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try { using var invalid = AttachmentImageDecoder.Decode(encoded, canceled.Token); throw new Exception("Cancelled decode continued."); }
            catch (OperationCanceledException) { }
            using var view = new AttachmentImageView("Photo.jpg", decoded);
            window.SetView(view);
            await SettleAsync(window);
            Capture(window, captures, "image-preview-fixture.png");
            var buttons = view.GetVisualDescendants().OfType<Button>().ToArray();
            Require(buttons.Any(b => AutomationProperties.GetName(b) == "Zoom in") &&
                buttons.Any(b => AutomationProperties.GetName(b) == "Fit") &&
                buttons.Any(b => AutomationProperties.GetName(b) == "Close"),
                "The photo viewer exposes polish icon controls with accessible names.");
            var previewImage = view.GetVisualDescendants().OfType<Image>().Single();
            double beforeZoom = previewImage.Width;
            buttons.Single(b => AutomationProperties.GetName(b) == "Zoom in").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(previewImage.Width > beforeZoom, "Zoom in enlarges the photo.");
            buttons.Single(b => AutomationProperties.GetName(b) == "Fit").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(Math.Abs(previewImage.Width - beforeZoom) < 0.1, "Fit restores the photo to the viewport.");
            Task closed = view.WaitForCloseAsync(default);
            buttons.Single(b => AutomationProperties.GetName(b) == "Close").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await closed;

            // Resize keeps fit, fit-relative zoom and the centre point; a pinch or double-tap
            // zoom in progress is rebased onto the new viewport instead of keeping old targets.
            using var largeSource = new SKBitmap(800, 600);
            using (var largeCanvas = new SKCanvas(largeSource))
            {
                largeCanvas.Clear(SKColors.DarkSlateGray);
                using var paint = new SKPaint { Color = SKColors.LightGray, IsAntialias = true };
                largeCanvas.DrawCircle(400, 300, 160, paint);
            }
            using var resizeImage = SKImage.FromBitmap(largeSource);
            using var resizeData = resizeImage.Encode(SKEncodedImageFormat.Jpeg, 90) ?? throw new Exception("Fixture encoding failed.");
            using var largeDecoded = AttachmentImageDecoder.Decode(resizeData.ToArray());
            using var largeView = new AttachmentImageView("Photo.jpg", largeDecoded);
            window.Width = 1120;
            window.Height = 740;
            window.SetView(largeView);
            await SettleAsync(window);
            var largePreview = largeView.GetVisualDescendants().OfType<Image>().Single();
            var largeScroll = largeView.GetVisualDescendants().OfType<ScrollViewer>().First();
            double FitWidth() => Math.Min(800, Math.Min(largeScroll.Bounds.Width, largeScroll.Bounds.Height * 800.0 / 600));
            double CentreFractionX()
            {
                double pad = Math.Max(0, (largeScroll.Bounds.Width - largePreview.Width) / 2);
                return (largeScroll.Offset.X + largeScroll.Bounds.Width / 2 - pad) / largePreview.Width;
            }
            void ClickViewerButton(string name) => largeView.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == name)
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(Math.Abs(largePreview.Width - FitWidth()) < 1.5, "The large photo starts fitted to the viewport.");
            window.Width = 410;
            window.Height = 520;
            await SettleAsync(window);
            Require(Math.Abs(largePreview.Width - FitWidth()) < 1.5 && largeScroll.Offset.X == 0 && largeScroll.Offset.Y == 0,
                "Fit mode refits the photo after narrowing the window.");
            window.Width = 1120;
            window.Height = 740;
            await SettleAsync(window);
            double fittedWidth = largePreview.Width;
            ClickViewerButton("Zoom in");
            await SettleAsync(window);
            largeScroll.Offset = new Vector(largeScroll.Offset.X * 0.5, largeScroll.Offset.Y);
            await SettleAsync(window);
            double zoomedWidth = largePreview.Width;
            double centreBefore = CentreFractionX();
            window.Width = 410;
            window.Height = 520;
            await SettleAsync(window);
            Require(Math.Abs(largePreview.Width - FitWidth() * (zoomedWidth / fittedWidth)) < 2,
                "Resizing keeps the same fit-relative zoom.");
            Require(largePreview.Width >= FitWidth() - 1.5, "Resizing never leaves the photo zoomed below fit.");
            if (largePreview.Width > largeScroll.Bounds.Width)
                Require(Math.Abs(CentreFractionX() - centreBefore) < 0.02, "Resizing keeps the panned centre subject.");
            window.Width = 1120;
            window.Height = 740;
            await SettleAsync(window);
            Require(Math.Abs(largePreview.Width - zoomedWidth) < 2, "Resizing back restores the zoomed photo.");
            ClickViewerButton("Fit");
            window.Width = 410;
            window.Height = 520;
            await SettleAsync(window);
            await ExerciseWheelZoomAsync(window, largeScroll, largePreview, "viewer");
            ClickViewerButton("Fit");
            await SettleAsync(window);
            ClickViewerButton("Zoom in");
            await SettleAsync(window);
            Require(Math.Abs(CentreFractionX() - 0.5) < 0.02, "The zoom button keeps the middle of the photo in the middle.");
            ClickViewerButton("Fit");
            window.Width = 1120;
            window.Height = 740;
            await SettleAsync(window);
            var pinchPoint = new Point(largeScroll.Bounds.Width / 2, largeScroll.Bounds.Height / 2);
            largePreview.RaiseEvent(new PinchEventArgs(1.5, pinchPoint) { RoutedEvent = InputElement.PinchEvent });
            await SettleAsync(window);
            Require(largePreview.Width > FitWidth() * 1.4, "Pinch zooms the photo in.");
            window.Width = 410;
            window.Height = 520;
            await SettleAsync(window);
            largePreview.RaiseEvent(new PinchEventArgs(1.6, pinchPoint) { RoutedEvent = InputElement.PinchEvent });
            await SettleAsync(window);
            Require(Math.Abs(largePreview.Width - 1.6 * FitWidth()) < 2,
                "A pinch continued after resize keeps its fit-relative factor.");
            largePreview.RaiseEvent(new PinchEndedEventArgs { RoutedEvent = InputElement.PinchEndedEvent });
            ClickViewerButton("Fit");
            window.Width = 1120;
            window.Height = 740;
            await SettleAsync(window);
            double fittedWidth2 = largePreview.Width;
            void DoubleTap(ulong timestamp)
            {
                var tapPoint = largePreview.TranslatePoint(new Point(largePreview.Bounds.Width / 2, largePreview.Bounds.Height / 2), window)!.Value;
                var tapArgs = new PointerPressedEventArgs(largePreview, new Pointer(812, PointerType.Touch, true), window, tapPoint, timestamp,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None);
                largePreview.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, tapArgs));
            }
            DoubleTap(1000);
            await Task.Delay(400);
            await SettleAsync(window);
            Require(largePreview.Width > fittedWidth2, "Double-tap zooms the photo in.");
            ClickViewerButton("Fit");
            await SettleAsync(window);
            DoubleTap(2000);
            window.Width = 410;
            window.Height = 520;
            await Task.Delay(400);
            await SettleAsync(window);
            Require(largePreview.Width >= FitWidth() - 1.5 && largePreview.Width <= 2.5 * FitWidth() + 2,
                "Resizing during the double-tap zoom animation lands in the new viewport zoom range.");

            var longItems = new AttachmentGalleryItem[20];
            for (int i = 0; i < 20; i++) longItems[i] = new AttachmentGalleryItem($"evt-{i}", $"Photo {i + 1}", null);
            using var longGallery = new AttachmentImageView(longItems, 0,
                (index, progress, ct) => Task.FromResult<DecodedAttachmentImage?>(AttachmentImageDecoder.Decode(encoded, ct)),
                (index, ct) =>
                {
                    using var thumbnail = AttachmentImageDecoder.DecodeThumbnail(encoded, ct, 64);
                    return Task.FromResult<WriteableBitmap?>(AttachmentBitmap.Create(thumbnail));
                });
            window.Width = 1120;
            window.Height = 740;
            window.SetView(longGallery);
            await SettleAsync(window);
            await Task.Delay(220);
            await SettleAsync(window);
            var lastThumb = longGallery.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "View Photo 20");
            lastThumb.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            TouchMove(longGallery, window, new Pointer(950, PointerType.Mouse, true), new Point(600, 300));
            var stripScroll = longGallery.GetVisualDescendants().OfType<ScrollViewer>()
                .Single(s => s.HorizontalScrollBarVisibility == Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden);
            bool ActiveThumbVisible()
            {
                // TranslatePoint into the strip scroll viewer is already in viewport
                // coordinates (the scroll offset is part of the transform).
                var point = lastThumb.TranslatePoint(default, stripScroll);
                return point is { } at && at.X >= -1 &&
                    at.X + lastThumb.Bounds.Width <= stripScroll.Viewport.Width + 1;
            }
            Require(ActiveThumbVisible(), "The filmstrip shows the active thumbnail before resizing.");
            window.Width = 410;
            window.Height = 520;
            await SettleAsync(window);
            TouchMove(longGallery, window, new Pointer(950, PointerType.Mouse, true), new Point(200, 300));
            Require(ActiveThumbVisible(), "Narrowing the window keeps the active thumbnail visible in the filmstrip.");
            longGallery.Close();

            var videoHost = new FixtureVideoHost();
            using var videoView = new AttachmentImageView(
                [new AttachmentGalleryItem("clip", "clip.mp4", null, AttachmentKind.Video)], 0,
                (_, _, _) => Task.FromResult<DecodedAttachmentImage?>(null),
                videoLoader: (index, progress, ct) => Task.FromResult<VideoPlayerView?>(
                    new VideoPlayerView("clip.mp4", videoHost, [1, 2, 3], ct, playOnOpen: true)));
            window.Width = 1120;
            window.Height = 740;
            window.SetView(videoView);
            await SettleAsync(window);
            for (int i = 0; i < 50 && (videoHost.Sessions.Count == 0 || !videoHost.Sessions[0].IsPlaying); i++) await Task.Delay(20);
            Require(videoHost.Sessions.Count == 1 && videoHost.Sessions[0].IsPlaying, "The resize-check video starts playing.");
            videoView.GetVisualDescendants().OfType<Button>()
                .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Pause video")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(40);
            await videoHost.Sessions[0].SeekAsync(TimeSpan.FromSeconds(10));
            await SettleAsync(window);
            var sessionView = videoHost.Sessions[0].View;
            double videoWidthBefore = sessionView.Bounds.Width;
            var seekTrack = videoView.GetVisualDescendants().OfType<Border>()
                .Single(b => AutomationProperties.GetName(b) == "Seek video");
            double seekWidthBefore = seekTrack.Bounds.Width;
            window.Width = 410;
            window.Height = 520;
            await SettleAsync(window);
            Require(!videoHost.Sessions[0].Disposed && videoHost.Sessions[0].Position == TimeSpan.FromSeconds(10),
                "Resizing preserves video position and session.");
            Require(sessionView.Bounds.Height > 0 && Math.Abs(sessionView.Bounds.Width / sessionView.Bounds.Height - 640.0 / 360) < 0.02 &&
                sessionView.Bounds.Width < videoWidthBefore,
                "Resizing refits the video surface at its aspect ratio.");
            Require(seekTrack.Bounds.Width < seekWidthBefore, "Resizing narrows the video transport.");
            Require(videoView.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "0:10"),
                "Resizing preserves the displayed video position.");
            videoView.Close();
            window.Width = 1120;
            window.Height = 740;
            await SettleAsync(window);

            var draftBitmap = AttachmentBitmap.Create(decoded);
            var draftPeek = new Border { Width = 20, Height = 20 };
            var draftPreview = new DraftImagePreview(draftBitmap, 0, 2, reduceMotion: false, _ => draftPeek);
            int? swipeDirection = null;
            draftPreview.SwipeRequested += direction => swipeDirection = direction;
            window.SetView(draftPreview);
            await SettleAsync(window);
            Require(draftPreview.IsFit && Math.Abs(draftPreview.ZoomScale - 1) < 0.01,
                "The inline draft preview starts fitted to the available area.");
            draftPreview.ZoomIn();
            Require(!draftPreview.IsFit && draftPreview.ZoomScale > 1.3,
                "The inline draft preview zooms without opening a second viewer.");
            draftPreview.ResetFit();
            var draftScroll = draftPreview.GetVisualDescendants().OfType<ScrollViewer>().Single();
            var draftPointer = new Pointer(308, PointerType.Touch, true);
            var draftStart = draftScroll.TranslatePoint(new Point(300, 300), window)!.Value;
            TouchPress(draftScroll, window, draftPointer, draftStart);
            TouchMove(draftScroll, window, draftPointer, draftStart - new Vector(140, 0));
            Require(draftPreview.DragOffset < -100 && draftPreview.IsPeeking &&
                    ReferenceEquals(draftPreview.PeekContent, draftPeek),
                "The draft photo follows the finger and reveals the adjacent item during the drag.");
            TouchRelease(draftScroll, window, draftPointer, draftStart - new Vector(140, 0));
            for (int i = 0; i < 30 && swipeDirection is null; i++) await Task.Delay(20);
            Require(swipeDirection == 1, "Swiping the fitted draft photo moves to the next attachment.");
            swipeDirection = null;
            var draftPointer2 = new Pointer(309, PointerType.Touch, true);
            TouchPress(draftScroll, window, draftPointer2, draftStart);
            TouchMove(draftScroll, window, draftPointer2, draftStart - new Vector(140, 0));
            TouchMove(draftScroll, window, draftPointer2, draftStart - new Vector(18, 0));
            TouchRelease(draftScroll, window, draftPointer2, draftStart - new Vector(18, 0));
            await Task.Delay(260);
            Require(swipeDirection is null && Math.Abs(draftPreview.DragOffset) < 0.5 && !draftPreview.IsPeeking,
                "A reversed short draft photo drag cancels and settles back without switching.");
            window.SetView(new Border());
            await SettleAsync(window);
            AttachmentBitmap.ClearAndDispose(draftBitmap);

            var turnedBitmap = AttachmentBitmap.Create(largeDecoded);
            var turnedPreview = new DraftImagePreview(turnedBitmap, 0, 1, reduceMotion: false);
            window.Width = 410;
            window.Height = 520;
            window.SetView(turnedPreview);
            await SettleAsync(window);
            var turnedScroll = turnedPreview.GetVisualDescendants().OfType<ScrollViewer>().Single();
            var turnedImage = turnedPreview.GetVisualDescendants().OfType<Image>().Single();
            await ExerciseWheelZoomAsync(window, turnedScroll, turnedImage, "draft preview");
            double turnedZoom = turnedPreview.ZoomScale / Math.Min(1, turnedScroll.Bounds.Width / 800);
            window.Width = 520;
            window.Height = 410;
            await SettleAsync(window);
            Require(!turnedPreview.IsFit && Math.Abs(turnedPreview.ZoomScale /
                    Math.Min(turnedScroll.Bounds.Width / 800, turnedScroll.Bounds.Height / 600) - turnedZoom) < 0.02,
                "Turning the phone keeps the zoom of a draft photo.");
            window.SetView(new Border());
            window.Width = 1120;
            window.Height = 740;
            await SettleAsync(window);
            AttachmentBitmap.ClearAndDispose(turnedBitmap);

            int[] galleryLoads = new int[2];
            int[] cachedGalleryLoads = new int[2];
            using var gallery = new AttachmentImageView(
                [new AttachmentGalleryItem("a", "First photo", "First caption"),
                 new AttachmentGalleryItem("b", "Second photo", "Second caption")], 0,
                (index, progress, ct) =>
                {
                    Interlocked.Increment(ref galleryLoads[index]);
                    return Task.FromResult<DecodedAttachmentImage?>(AttachmentImageDecoder.Decode(encoded, ct));
                },
                (index, ct) =>
                {
                    using var thumbnail = AttachmentImageDecoder.DecodeThumbnail(encoded, ct, 64);
                    return Task.FromResult<WriteableBitmap?>(AttachmentBitmap.Create(thumbnail));
                }, cachedFrameLoader: (index, ct) =>
                {
                    Interlocked.Increment(ref cachedGalleryLoads[index]);
                    return Task.FromResult<DecodedAttachmentImage?>(AttachmentImageDecoder.Decode(encoded, ct));
                });
            window.SetView(gallery);
            await SettleAsync(window);
            await Task.Delay(220);
            for (int i = 0; i < 30 && !gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "1 of 2"); i++)
                await Task.Delay(20);
            Require(gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "First photo") &&
                gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "First caption") &&
                gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "1 of 2"),
                "A photo album opens with its item counter, title and caption.");
            for (int i = 0; i < 40 && Volatile.Read(ref cachedGalleryLoads[1]) == 0; i++) await Task.Delay(20);
            Require(Volatile.Read(ref cachedGalleryLoads[1]) == 1 && Volatile.Read(ref galleryLoads[1]) == 0,
                "The gallery preloads an adjacent photo from the vault without fetching it.");
            var thumbnailButtons = gallery.GetVisualDescendants().OfType<Button>()
                .Where(b => AutomationProperties.GetName(b)?.StartsWith("View ", StringComparison.Ordinal) == true)
                .ToArray();
            Require(thumbnailButtons.Length == 2 && thumbnailButtons.All(b =>
                    b.GetVisualDescendants().OfType<Image>().Any(i => i.Source is not null)),
                "A grouped gallery shows a thumbnail strip with cached images.");
            var firstThumb = (Border)thumbnailButtons.Single(b => AutomationProperties.GetName(b) == "View First photo").Content!;
            var secondThumb = (Border)thumbnailButtons.Single(b => AutomationProperties.GetName(b) == "View Second photo").Content!;
            Color activeColor = ((ISolidColorBrush)Palette.Primary).Color;
            Require(firstThumb.BorderBrush is ISolidColorBrush firstBrush && firstBrush.Color == activeColor &&
                secondThumb.BorderBrush is ISolidColorBrush secondBrush && secondBrush.Color.A < 32,
                "The active gallery thumbnail has the highlighted border.");            gallery.EnableDownloads();
            var morePhoto = gallery.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "More options");
            Require(morePhoto.IsVisible && morePhoto.Flyout is MenuFlyout,
                "The album viewer exposes its download menu when downloads are enabled.");
            var downloadLabels = ((MenuFlyout)morePhoto.Flyout!).Items.OfType<MenuItem>().Select(i => i.Header as string).ToArray();
            Require(downloadLabels.Contains("Download") && downloadLabels.Contains("Download all (2)"),
                "The album download menu offers the current photo and names the whole-group count.");
            Capture(window, captures, "album-gallery-fixture.png");
            var next = gallery.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Next item");
            Require(next.IsEnabled, "Album navigation is available on the first photo.");
            next.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 30 && !gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "2 of 2"); i++)
                await Task.Delay(20);
            await Task.Delay(220);
            Require(gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Second photo") &&
                gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Second caption") &&
                gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "2 of 2"),
                "Next item moves through the album in order.");
            Require(secondThumb.BorderBrush is ISolidColorBrush activeSecond && activeSecond.Color == activeColor,
                "Navigating the gallery moves the active thumbnail highlight.");
            Require(!gallery.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Next item").IsEnabled,
                "Album navigation stops at the last photo.");
            var galleryScroll = gallery.GetVisualDescendants().OfType<ScrollViewer>().First();
            var swipeStart = galleryScroll.TranslatePoint(new Point(620, 370), window)!.Value;
            var swipePointer = new Pointer(307, PointerType.Touch, true);
            TouchPress(galleryScroll, window, swipePointer, swipeStart);
            TouchMove(galleryScroll, window, swipePointer, swipeStart + new Vector(160, 0));
            await SettleAsync(window);
            int visibleGalleryImages = gallery.GetVisualDescendants().OfType<Image>().Count(i => i.IsEffectivelyVisible && i.Source is not null);
            Require(visibleGalleryImages == 2 && galleryLoads[0] == 1 && galleryLoads[1] == 0,
                $"Dragging reveals a cached neighbor without fetching it (visible={visibleGalleryImages}, loads={galleryLoads[0]}/{galleryLoads[1]}).");
            TouchRelease(galleryScroll, window, swipePointer, swipeStart + new Vector(160, 0));
            for (int i = 0; i < 30 && !gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "1 of 2"); i++)
                await Task.Delay(20);
            Require(gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "1 of 2"),
                "A horizontal swipe returns to the previous photo.");
            Require(!morePhoto.IsEffectivelyVisible, "Changing photos keeps the viewer controls hidden after a swipe.");
            thumbnailButtons.Single(b => AutomationProperties.GetName(b) == "View Second photo")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 40 && !gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "2 of 2"); i++)
                await Task.Delay(20);
            Require(gallery.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "2 of 2"),
                "Tapping a thumbnail jumps directly to that photo.");
            Task galleryClosed = gallery.WaitForCloseAsync(default);
            TouchPress(galleryScroll, window, swipePointer, swipeStart);
            TouchMove(galleryScroll, window, swipePointer, swipeStart + new Vector(0, 32));
            TouchRelease(galleryScroll, window, swipePointer, swipeStart + new Vector(0, 32));
            Require(!galleryClosed.IsCompleted, "A short vertical drag returns to the current image.");
            TouchPress(galleryScroll, window, swipePointer, swipeStart);
            TouchMove(galleryScroll, window, swipePointer, swipeStart - new Vector(0, 190));
            TouchRelease(galleryScroll, window, swipePointer, swipeStart - new Vector(0, 190));
            await galleryClosed.WaitAsync(TimeSpan.FromSeconds(1));

            var cacheGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var closing = new AttachmentImageView(
                [new AttachmentGalleryItem("a", "First", null), new AttachmentGalleryItem("b", "Second", null)], 0,
                (_, _, ct) => Task.FromResult<DecodedAttachmentImage?>(AttachmentImageDecoder.Decode(encoded, ct)),
                cachedFrameLoader: async (_, ct) =>
                {
                    await cacheGate.Task;
                    ct.ThrowIfCancellationRequested();
                    return null;
                });
            Task drained = closing.WaitForCloseAsync(default);
            closing.Close();
            await Task.Yield();
            Require(!drained.IsCompleted, "Closing waits for outstanding vault reads.");
            cacheGate.SetResult();
            await drained.WaitAsync(TimeSpan.FromSeconds(1));

            var switchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var switchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var retaining = new AttachmentImageView(
                [new AttachmentGalleryItem("a", "Retained A", null),
                 new AttachmentGalleryItem("b", "Retained B", null)], 0,
                async (itemIndex, progress, ct) =>
                {
                    if (itemIndex == 1)
                    {
                        switchStarted.TrySetResult();
                        await switchGate.Task.WaitAsync(ct);
                    }
                    return AttachmentImageDecoder.Decode(encoded, ct);
                });
            window.SetView(retaining);
            await SettleAsync(window);
            for (int i = 0; i < 30 && !retaining.GetVisualDescendants().OfType<Image>()
                .Any(image => image.Source is not null && image.IsVisible); i++) await Task.Delay(20);
            var retainingImage = retaining.GetVisualDescendants().OfType<Image>().Single(image => image.Source is not null && image.IsVisible);
            var retainedSource = retainingImage.Source;
            retaining.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Next item")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(switchStarted.Task.IsCompletedSuccessfully, "Opening an uncached photo starts loading without waiting for an exit animation.");
            window.UpdateLayout();
            Require(retainingImage.IsVisible && retainingImage.Source is not null && ReferenceEquals(retainingImage.Source, retainedSource),
                "Gallery navigation keeps the current frame visible while the next image loads.");
            switchGate.SetResult();
            for (int i = 0; i < 30 && !retaining.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.Text == "2 of 2"); i++) await Task.Delay(20);
            Require(retaining.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "2 of 2"),
                "Gallery header advances after the next frame is ready.");
            Task retainingClosed = retaining.WaitForCloseAsync(default);
            retaining.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Close")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await retainingClosed;
            var downloadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int attempts = 0;
            using var remote = new AttachmentImageView(
                [new AttachmentGalleryItem("remote", "Remote.png", null)], 0,
                async (index, progress, ct) =>
                {
                    attempts++;
                    if (attempts == 1)
                    {
                        progress.Report(new AttachmentProgress(AttachmentPhase.Downloading, 1024 * 1024, 4 * 1024 * 1024));
                        await downloadGate.Task.WaitAsync(ct);
                        throw new IOException("offline");
                    }
                    progress.Report(new AttachmentProgress(AttachmentPhase.Downloading, 4 * 1024 * 1024, 4 * 1024 * 1024));
                    return AttachmentImageDecoder.Decode(encoded, ct);
                });
            window.SetView(remote);
            await SettleAsync(window);
            for (int i = 0; i < 30 && !remote.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.Text == "Downloading 1 MB of 4 MB"); i++) await Task.Delay(20);
            var remoteBar = remote.GetVisualDescendants().OfType<ProgressBar>().Single();
            Require(remote.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Downloading 1 MB of 4 MB") &&
                !remoteBar.IsIndeterminate && Math.Abs(remoteBar.Value - 1024 * 1024) < 1,
                "The photo viewer shows real download progress instead of an indefinite spinner.");
            Capture(window, captures, "photo-download-progress.png");
            downloadGate.SetResult();
            for (int i = 0; i < 30 && !remote.GetVisualDescendants().OfType<Button>()
                .Any(b => AutomationProperties.GetName(b) == "Retry item" && b.IsVisible); i++)
            {
                await SettleAsync(window);
                await Task.Delay(20);
            }
            var retryPhoto = remote.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Retry item");
            Require(retryPhoto.IsVisible && remote.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.Text?.StartsWith("Couldn't download this photo", StringComparison.Ordinal) == true),
                "A failed photo download explains the failure and offers retry.");
            Capture(window, captures, "photo-download-error.png");
            retryPhoto.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 30 && !remote.GetVisualDescendants().OfType<Image>()
                .Any(image => image.Source is not null); i++) await Task.Delay(20);
            Require(remote.GetVisualDescendants().OfType<Image>().Any(image => image.Source is not null) && !retryPhoto.IsVisible,
                "Retrying the photo download opens the decoded photo.");
        }
        finally { CryptographicOperations.ZeroMemory(encoded); }

        using (var transparent = new SKBitmap(80, 80))
        {
            using (var canvas = new SKCanvas(transparent))
            {
                canvas.Clear(SKColors.Transparent);
                using var paint = new SKPaint { Color = SKColors.Red, IsAntialias = true };
                canvas.DrawCircle(40, 40, 20, paint);
            }
            using var transparentImage = SKImage.FromBitmap(transparent);
            using var transparentData = transparentImage.Encode(SKEncodedImageFormat.Png, 100) ?? throw new Exception("Fixture encoding failed.");
            byte[] input = transparentData.ToArray(), output = [];
            try
            {
                output = StickerImageEncoder.Create(input, default);
                using var sticker = AttachmentImageDecoder.Decode(output);
                Require(sticker.Pixels[3] == 0, "Sticker creation preserves transparent pixels.");
            }
            finally { CryptographicOperations.ZeroMemory(input); CryptographicOperations.ZeroMemory(output); }
        }

        using var large = new SKBitmap(3000, 2000);
        large.Erase(SKColors.DarkSlateGray);
        using var largeImage = SKImage.FromBitmap(large);
        using var largeData = largeImage.Encode(SKEncodedImageFormat.Jpeg, 80) ?? throw new Exception("Fixture encoding failed.");
        byte[] largeBytes = largeData.ToArray();
        try
        {
            using var scaled = AttachmentImageDecoder.Decode(largeBytes);
            Require((long)scaled.Width * scaled.Height <= 4_194_304 && scaled.Width < 3000,
                "Large photographs are decoded at a bounded size.");
        }
        finally { CryptographicOperations.ZeroMemory(largeBytes); }
    }

    private static async Task ExerciseCompactCallBannerAsync(MainWindow window, string? captures)
    {
        window.Width = 420;
        window.Height = 760;
        var shell = PreviewWorkspace.Create(compactCallBanner: true);
        window.SetView(shell);
        await SettleAsync(window);

        int accepted = 0, declined = 0, muted = 0, ended = 0;
        shell.AcceptCallRequested += _ => accepted++;
        shell.DeclineCallRequested += _ => declined++;
        shell.ToggleCallMuteRequested += () => muted++;
        shell.HangUpCallRequested += () => ended++;
        bool Shown(Control control) => control.IsEffectivelyVisible;
        Button VisibleButton(string name) => shell.GetVisualDescendants().OfType<Button>()
            .Single(button => Shown(button) && AutomationProperties.GetName(button) == name);

        shell.ShowIncomingCall("mira", "Mira");
        await SettleAsync(window);
        Require(!shell.CallSurfaceVisible && shell.CallStripVisible,
            "Compact call mode shows a banner instead of the full call surface.");
        Require(shell.IsEnabled, "The incoming call banner leaves the app usable.");
        var accept = VisibleButton("Answer call");
        var decline = VisibleButton("Decline call");
        Require(accept.TranslatePoint(default, shell)!.Value.Y < 120,
            "The call banner sits at the top of the app.");
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(text => Shown(text) && text.Text == "Incoming voice call"),
            "The banner names the incoming call.");
        Capture(window, captures, "call-banner-incoming.png");
        accept.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        decline.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(accepted == 1 && declined == 1, "Banner call actions raise their callbacks.");

        shell.ShowOutgoingCall("mira", "Mira", CallConnectionState.Connected);
        shell.SetCallState("mira", CallConnectionState.Connected);
        await SettleAsync(window);
        await Task.Delay(1100);
        await SettleAsync(window);
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(text =>
                Shown(text) && text.Text is { } status && status.StartsWith("Connected · 0:0", StringComparison.Ordinal)),
            "The compact call banner shows the call timer.");
        var mute = VisibleButton("Mute microphone");
        var hangUp = VisibleButton("End call");
        Require(mute.IsVisible && hangUp.IsVisible, "The compact banner keeps Mute and End available.");
        mute.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        hangUp.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(muted == 1 && ended == 1, "Banner active-call controls raise their callbacks.");
        Capture(window, captures, "call-banner-connected.png");

        VisibleButton("Return to call").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(shell.CallSurfaceVisible && !shell.CallStripVisible,
            "Tapping the compact call banner opens the full call view.");
        shell.ShowOutgoingCall("mira", "Mira", CallConnectionState.Connecting);
        await SettleAsync(window);
        Require(shell.CallSurfaceVisible && !shell.CallStripVisible,
            "Accepting from the full call view keeps the full view open.");
        VisibleButton("Minimize call").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(!shell.CallSurfaceVisible && shell.CallStripVisible,
            "Minimizing the full call view returns to the compact banner.");

        var identity = shell.GetVisualDescendants().OfType<Grid>().Single(grid => AutomationProperties.GetName(grid) == "Call");
        var start = identity.TranslatePoint(new Point(identity.Bounds.Width / 2, identity.Bounds.Height / 2), window)!.Value;
        var pointer = new Pointer(401, PointerType.Touch, true);
        TouchPress(identity, window, pointer, start);
        TouchMove(identity, window, pointer, start + new Vector(0, -48));
        var captured = pointer.Captured as Control ?? identity;
        TouchRelease(captured, window, pointer, start + new Vector(0, -48));
        await SettleAsync(window);
        Require(!shell.CallStripVisible && !shell.CallSurfaceVisible,
            "Swiping the banner up hides it without ending the call.");

        shell.SetCallState("mira", CallConnectionState.Reconnecting);
        await SettleAsync(window);
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text is { } reconnecting && reconnecting.StartsWith("Reconnecting", StringComparison.Ordinal)),
            "The hidden call banner still tracks call state.");
        shell.RestoreCall();
        await SettleAsync(window);
        Require(shell.CallSurfaceVisible && !shell.CallStripVisible,
            "Choosing the ongoing call notification opens the full call view.");
        Require(shell.TryBack(), "Android Back is consumed by the call view.");
        await SettleAsync(window);
        Require(!shell.CallSurfaceVisible && shell.CallStripVisible,
            "Back minimizes the full call view to the banner without ending the call.");
        shell.HideCallUi();
        await SettleAsync(window);
        Require(!shell.CallStripVisible && !shell.CallSurfaceVisible,
            "Ending a compact call clears the banner.");
        window.Width = 1120;
        window.Height = 740;
    }

    private static async Task ExerciseCallSurfaceAsync(MainWindow window, string? captures)
    {
        window.Width = 1120;
        window.Height = 740;
        var shell = PreviewWorkspace.Create();
        window.SetView(shell);
        await SettleAsync(window);

        int accepted = 0, declined = 0, muted = 0, deafened = 0, ended = 0, cameraToggles = 0, screenToggles = 0;
        shell.AcceptCallRequested += _ => accepted++;
        shell.DeclineCallRequested += _ => declined++;
        shell.ToggleCallMuteRequested += () => muted++;
        shell.ToggleCallDeafenRequested += () => deafened++;
        shell.ToggleCameraRequested += () => cameraToggles++;
        shell.ToggleScreenShareRequested += () => screenToggles++;
        shell.HangUpCallRequested += () => ended++;

        bool Shown(Control control) =>
            control.IsVisible && control.GetVisualAncestors().OfType<Control>().All(ancestor => ancestor.IsVisible);
        Button VisibleButton(string name) => shell.GetVisualDescendants().OfType<Button>()
            .Single(button => Shown(button) && AutomationProperties.GetName(button) == name);

        shell.ShowIncomingCall("mira", "Mira");
        await SettleAsync(window);
        Require(shell.CallSurfaceVisible && !shell.CallStripVisible, "Incoming calls open the full call surface.");
        var accept = VisibleButton("Answer call");
        var decline = VisibleButton("Decline call");
        Require(accept.IsVisible && decline.IsVisible, "Incoming calls expose Accept and Decline.");
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(text => Shown(text) && text.Text == "Incoming voice call"),
            "Incoming call status is explicit.");
        Capture(window, captures, "call-surface-incoming.png");

        accept.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        decline.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(accepted == 1 && declined == 1, "Incoming call actions raise their callbacks.");

        VisibleButton("Minimize call").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(!shell.CallSurfaceVisible && shell.CallStripVisible, "Minimize docks the active call strip.");
        Require(VisibleButton("Answer call").IsVisible && VisibleButton("Decline call").IsVisible,
            "Docked incoming call keeps Accept and Decline available.");
        Capture(window, captures, "call-strip-incoming.png");
        VisibleButton("Return to call").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(shell.CallSurfaceVisible && !shell.CallStripVisible, "Return to call restores the full call surface.");

        shell.ShowOutgoingCall("mira", "Mira", CallConnectionState.Connected);
        shell.SetCallState("mira", CallConnectionState.Connected);
        await SettleAsync(window);
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(text => Shown(text) && text.Text is { } connected && connected.StartsWith("Connected", StringComparison.Ordinal)),
            "Active call status is explicit.");
        await Task.Delay(1100);
        await SettleAsync(window);
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(text => Shown(text) && text.Text is { } status &&
                status.StartsWith("Connected · 0:0", StringComparison.Ordinal)),
            "The call status under the avatar shows the active call timer.");
        Require(!shell.GetVisualDescendants().OfType<TextBlock>().Any(text => Shown(text) && text.Text is { } duplicate &&
                duplicate.Contains("Mira · Connected", StringComparison.Ordinal)),
            "The call view does not duplicate the caller status in the header.");
        foreach (string controlName in new[] { "Mute microphone", "Deafen", "End call" })
        {
            var control = VisibleButton(controlName);
            var stack = control.GetVisualParent() as StackPanel ?? throw new InvalidOperationException("Call control label stack missing.");
            var label = stack.Children.OfType<TextBlock>().First();
            var controlCenter = control.TranslatePoint(new Point(control.Bounds.Width / 2, 0), shell)!.Value.X;
            var labelCenter = label.TranslatePoint(new Point(label.Bounds.Width / 2, 0), shell)!.Value.X;
            Require(Math.Abs(controlCenter - labelCenter) <= 1,
                $"Call control {controlName} is centered over its label.");
        }
        Require(!shell.GetVisualDescendants().OfType<Button>().Any(button =>
                Shown(button) && AutomationProperties.GetName(button) == "Turn camera on"),
            "Call video controls stay hidden without a video source.");
        shell.SetCallVideoCapabilities(true, true);
        await SettleAsync(window);
        var camera = VisibleButton("Turn camera on");
        var share = VisibleButton("Share screen");
        camera.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        share.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(cameraToggles == 1 && screenToggles == 1, "Video and screen controls raise their callbacks.");
        var samplePixels = new byte[32 * 24 * 4];
        for (int i = 0; i < samplePixels.Length; i += 4) { samplePixels[i] = 40; samplePixels[i + 1] = 90; samplePixels[i + 2] = 140; samplePixels[i + 3] = 255; }
        shell.SetCallVideoState(CallVideoSourceKind.Camera, CallTrackKind.Video);
        shell.ShowCallVideoFrame(new CallVideoFrame(CallVideoFrameKind.RemoteCamera, 32, 24, samplePixels));
        await SettleAsync(window);
        Require(AutomationProperties.GetName(VisibleButton("Turn camera off")) == "Turn camera off",
            "Active camera state is reflected in the button name.");
        Require(shell.GetVisualDescendants().OfType<Image>().Any(image => Shown(image) && image.Source is not null),
            "A remote video frame is displayed in the call surface.");
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(text => Shown(text) &&
                text.Text is { } visualStatus && visualStatus.StartsWith("Mira · Connected", StringComparison.Ordinal)),
            "Video calls keep the caller name and state visible over the frame.");
        Capture(window, captures, "call-surface-video.png");
        shell.SetCallVideoState(CallVideoSourceKind.Screen, CallTrackKind.Screen);
        shell.ShowCallVideoFrame(new CallVideoFrame(CallVideoFrameKind.RemoteScreen, 32, 24, samplePixels));
        await SettleAsync(window);
        Require(AutomationProperties.GetName(VisibleButton("Stop sharing")) == "Stop sharing",
            "Active screen share state is reflected in the button name.");
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(text => Shown(text) && text.Text == "Stop sharing"),
            "The active screen share label reads Stop sharing.");
        Capture(window, captures, "call-surface-screen.png");
        shell.SetCallVideoState(null, null);
        shell.SetCallVideoCapabilities(false, false);
        await SettleAsync(window);
        Require(!shell.GetVisualDescendants().OfType<Image>().Any(image => Shown(image) && image.Source is not null),
            "Ending video returns the stage to the caller card.");
        var mute = VisibleButton("Mute microphone");
        var deafen = VisibleButton("Deafen");
        var hangUp = VisibleButton("End call");
        Require(mute.IsVisible && deafen.IsVisible && hangUp.IsVisible,
            "Active calls expose Mute, Deafen and End call.");
        mute.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        deafen.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        hangUp.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(muted == 1 && deafened == 1 && ended == 1, "Active call actions raise their callbacks.");
        shell.SetCallMuted(true);
        shell.SetCallDeafened(true);
        await SettleAsync(window);
        Require(AutomationProperties.GetName(VisibleButton("Unmute microphone")) == "Unmute microphone",
            "Muted call state is reflected in the control name.");
        Require(AutomationProperties.GetName(VisibleButton("Undeafen")) == "Undeafen",
            "Deafened call state is reflected in the control name.");
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(text =>
                Shown(text) && text.Text == "Deafened · Microphone muted"),
            "Combined mute and deafen state stays readable.");
        Capture(window, captures, "call-surface-connected.png");
        shell.SetCallMuted(false);
        shell.SetCallDeafened(false);

        VisibleButton("Minimize call").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(!shell.CallSurfaceVisible && shell.CallStripVisible, "Minimizing an active call shows the docked strip.");
        Require(VisibleButton("Mute microphone").IsVisible && VisibleButton("Deafen").IsVisible &&
            VisibleButton("End call").IsVisible, "The docked strip exposes the active call controls.");
        Capture(window, captures, "call-strip-connected.png");
        VisibleButton("Mute microphone").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        VisibleButton("Deafen").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        VisibleButton("End call").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(muted == 2 && deafened == 2 && ended == 2, "Docked call controls raise their callbacks.");
        VisibleButton("Return to call").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(shell.CallSurfaceVisible, "The docked call restores to the full surface.");

        window.Width = 420;
        window.Height = 760;
        await SettleAsync(window);
        Require(shell.CallSurfaceVisible && VisibleButton("End call").IsVisible,
            "The call surface keeps its primary controls at compact width.");
        Capture(window, captures, "call-surface-compact.png");
        window.Width = 1120;
        window.Height = 740;

        var callToast = new NotificationToastView("Mira", 0, incomingCall: true);
        Require(callToast.Summary == "Incoming call" && callToast.Sender == "Mira" && callToast.HasCallActions,
            "Call notifications identify incoming calls and expose their actions.");
        shell.HideCallUi();
        await SettleAsync(window);
        Require(!shell.CallSurfaceVisible && !shell.CallStripVisible, "Ending a call hides the call surface and strip.");
        shell.DebugChatPane.SetCallAccess(true);
        shell.SelectConversation("mira");
        await SettleAsync(window);
        Require(shell.GetVisualDescendants().OfType<Button>().Any(button =>
                AutomationProperties.GetName(button) == "Voice call" && button.IsVisible),
            "Verified conversations expose the call action.");
    }

    // H9: a seeded enrolled workspace with a cached attachment. Locking the host before a
    // download must publish nothing; unlocked exports publish the real bytes, a repeat
    // export takes the next numbered name instead of overwriting, a stale partial is
    // cleaned when the workspace opens, and the attachment stays exportable across
    // stop/reopen. A lock landing mid-commit is not covered here; that interleave needs
    // a separate delay seam in the read path.
    private static async Task ExerciseHostLockExportAsync(MainWindow window, string? captures)
    {
        string root = Path.Combine(Path.GetTempPath(), "yinwyr-h9-host-" + Guid.NewGuid().ToString("N"));
        string fileName = $"yinwyr-h9-{Guid.NewGuid():N}.png";
        string textFileName = Path.ChangeExtension(fileName, ".txt");
        byte[] textFileBytes = "Example notes for the UI test."u8.ToArray();
        byte[] pdfBytes = "%PDF-1.7\n% fixture\n%%EOF\n"u8.ToArray();
        string openDirectory = Path.Combine(root, "open-fixture");
        var handedOff = new TaskCompletionSource<(string Path, string Type, string Name)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int openCount = 0;
        byte[] peer = FixtureId("peer");
        byte[] group = RandomNumberGenerator.GetBytes(32);
        string chatId = Convert.ToHexString(group).ToLowerInvariant();
        using var protector = new TestVaultProtector();
        using var deviceProtector = new TestDeviceProtector();
        AccountHost? host = null;
        string downloadFolder = AttachmentExportFile.WindowsDownloadDirectory(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        string savedPath = Path.Combine(downloadFolder, fileName);
        string savedTextPath = Path.Combine(downloadFolder, textFileName);
        string siblingPath = Path.Combine(downloadFolder, Path.GetFileNameWithoutExtension(fileName) + " (1).png");
        string stalePartialPath = Path.Combine(downloadFolder, ".yinwyr-h9stale.partial");
        byte[] pngBytes = [];
        using (var source = new SKBitmap(16, 16))
        {
            using var canvas = new SKCanvas(source);
            canvas.Clear(SKColors.DarkSlateGray);
            using var paint = new SKPaint { Color = SKColors.LightGray, IsAntialias = true };
            canvas.DrawCircle(8, 8, 5, paint);
            using var image = SKImage.FromBitmap(source);
            using var data = image.Encode(SKEncodedImageFormat.Png, 90) ?? throw new Exception("Fixture encoding failed.");
            pngBytes = data.ToArray();
        }
        AccountAvailability.SetDebugOverride(true);
        try
        {
            var store = new ProtectedVault(root, protector);
            using (var seeded = await store.CreateAsync())
            {
                seeded.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    byte[] zero = new byte[32];
                    using var serviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    cmd.CommandText = """
                        INSERT INTO account_meta(id,account_id,handle,display_name,own_device_id,is_approving_device,
                            service_p256_priv,service_p256_pub,mls_sig_priv,mls_sig_pub,archive_writer_priv,archive_writer_pub,
                            wrapped_admin_priv,head_digest,hw_recovery_gen,hw_sequence,hw_deletion_floor,hw_witness_ts,
                            is_retired,is_frozen)
                        VALUES(1,$account,'me','Me',$device,1,$servicePriv,$servicePub,$zero,$zero,$zero,$zero,NULL,$zero,1,1,0,0,0,0);
                        INSERT INTO account_enrollment(id,service_origin,credential_id,password_salt,password_iterations,
                            inbox_write_capability,is_confirmed,stay_signed_in)
                        VALUES(1,'https://yinwyr.test',X'',$salt,$iterations,$capability,1,1);
                        """;
                    cmd.Parameters.AddWithValue("$account", RandomNumberGenerator.GetBytes(32));
                    cmd.Parameters.AddWithValue("$device", new byte[16]);
                    cmd.Parameters.AddWithValue("$zero", zero);
                    cmd.Parameters.AddWithValue("$servicePriv", serviceKey.ExportPkcs8PrivateKey());
                    cmd.Parameters.AddWithValue("$servicePub", serviceKey.ExportSubjectPublicKeyInfo());
                    cmd.Parameters.AddWithValue("$salt", RandomNumberGenerator.GetBytes(AccountPassword.SaltLength));
                    cmd.Parameters.AddWithValue("$iterations", AccountPassword.KdfIterations);
                    cmd.Parameters.AddWithValue("$capability", RandomNumberGenerator.GetBytes(32));
                    cmd.ExecuteNonQuery();
                });
                seeded.EnsureConversation(new StoredConversation(chatId, peer, group, false, false, false, 1));
                seeded.UpsertContact(new StoredContact(peer, new byte[32], "mira", "Mira", FriendTrustState.Verified, null, null, "fp", null, 1));
                async Task SeedCachedFileAsync(string eventId, string name, byte[] bytes, int sequence)
                {
                    using var contents = new MemoryStream(bytes, writable: false);
                    Guid stagedId = await seeded.StageFileAttachmentAsync(group, name, contents, default, chatId);
                    using var staged = seeded.ReadStagedAttachmentForTransfer(group, stagedId);
                    seeded.RunWriteTransaction((conn, tx) =>
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = """
                            INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                                body_text,delivery_state,created_at,is_unread)
                            VALUES($event,$chat,$peer,$device,$sequence,'attachment',$name,5,$sequence,0);
                            """;
                        cmd.Parameters.AddWithValue("$event", eventId);
                        cmd.Parameters.AddWithValue("$chat", chatId);
                        cmd.Parameters.AddWithValue("$peer", peer);
                        cmd.Parameters.AddWithValue("$device", new byte[16]);
                        cmd.Parameters.AddWithValue("$name", name);
                        cmd.Parameters.AddWithValue("$sequence", sequence);
                        cmd.ExecuteNonQuery();
                        seeded.PromoteStagedAttachmentInTx(conn, tx, eventId, chatId, group, stagedId, staged.Manifest, null);
                    });
                }
                await SeedCachedFileAsync("h9-export-event", fileName, pngBytes, 1);
                await SeedCachedFileAsync("h9-export-text", textFileName, textFileBytes, 3);
                await SeedCachedFileAsync("h9-open-pdf", "Travel.pdf", pdfBytes, 4);
                await SeedCachedFileAsync("h9-open-bad", "Unreadable.pdf", textFileBytes, 5);
            }

            var alerts = new AlertRecorder();
            AccountHost NewHost() => new(new LoginView(), root, new Uri("https://yinwyr.test"), _ => null, true, notifications: alerts,
                deviceKeyProtector: () => deviceProtector,
                attachmentOpenDirectory: openDirectory,
                openAttachmentFile: (path, type, name) =>
                {
                    openCount++;
                    handedOff.TrySetResult((path, type, name));
                    return true;
                },
                debugHooks: new AccountHost.DebugHooks
                {
                    OverrideProtector = _ => protector,
                    CreateWireHandler = () => new OfflineHttpHandler()
                });
            async Task OpenWorkspaceAsync(AccountHost candidate)
            {
                window.SetView(candidate);
                await SettleAsync(window);
                candidate.DebugStartOpen();
                for (int i = 0; i < 100 && candidate.DebugShell is null; i++)
                {
                    await Task.Delay(50);
                    await SettleAsync(window);
                }
                Require(candidate.DebugShell is not null && candidate.DebugVault is not null,
                    "The seeded host opens its enrolled workspace.");
            }
            async Task<AttachmentImageView> OpenViewerAsync(AccountHost candidate)
            {
                Button? tile = null;
                for (int i = 0; i < 100 && tile is null; i++)
                {
                    candidate.DebugShell!.SelectConversation(chatId);
                    await SettleAsync(window);
                    tile = candidate.DebugShell.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => AutomationProperties.GetName(b) == $"Open {fileName}");
                    if (tile is null) await Task.Delay(50);
                }
                Require(tile is not null, "The seeded chat renders the attachment tile.");
                tile!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                for (int i = 0; i < 100 && !candidate.DebugShell!.GetVisualDescendants().OfType<AttachmentImageView>().Any(v => v.IsEffectivelyVisible); i++)
                {
                    await Task.Delay(50);
                    await SettleAsync(window);
                }
                return candidate.DebugShell!.GetVisualDescendants().OfType<AttachmentImageView>().Single(v => v.IsEffectivelyVisible);
            }
            MenuItem DownloadMenuItem(AttachmentImageView viewer) => ((MenuFlyout)viewer.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "More options").Flyout!).Items.OfType<MenuItem>()
                .Single(i => (string?)i.Header == "Download");
            void ClickMenu(MenuItem item) => item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            string ViewerStatus(AttachmentImageView v) => string.Join(" | ", v.GetVisualDescendants().OfType<TextBlock>()
                .Select(t => t.Text ?? "")
                .Where(t => t.Contains("Saved", StringComparison.Ordinal) || t.Contains("Couldn", StringComparison.Ordinal) ||
                    t.Contains("no longer", StringComparison.Ordinal) || t.Contains("Preparing", StringComparison.Ordinal) ||
                    t.Contains("Saving", StringComparison.Ordinal) || t.Contains("canceled", StringComparison.Ordinal)));

            Directory.CreateDirectory(downloadFolder);
            host = NewHost();
            await OpenWorkspaceAsync(host);
            var viewer = await OpenViewerAsync(host);
            var downloadItem = DownloadMenuItem(viewer);
            await host.LockAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await SettleAsync(window);
            Require(host.DebugShell is null && host.DebugVault is null, "Locking the host closes the workspace.");
            ClickMenu(downloadItem);
            await Task.Delay(300);
            await SettleAsync(window);
            Require(!File.Exists(savedPath) && Directory.GetFiles(downloadFolder, ".yinwyr-*.partial").Length == 0,
                "A download attempted after lock publishes nothing and leaves no partial.");
            await host.StopAsync();
            host = null;

            File.WriteAllBytes(stalePartialPath, [1, 2, 3]);
            host = NewHost();
            await OpenWorkspaceAsync(host);
            Require(!File.Exists(stalePartialPath), "Opening the workspace cleans up a stale export partial.");
            viewer = await OpenViewerAsync(host);
            downloadItem = DownloadMenuItem(viewer);
            byte[]? cachedBefore = host.DebugVault!.OpenCachedImageAttachment(chatId, "h9-export-event", group);
            bool cachedReadable = cachedBefore is not null && cachedBefore.AsSpan().SequenceEqual(pngBytes);
            if (cachedBefore is not null) CryptographicOperations.ZeroMemory(cachedBefore);
            Require(cachedReadable, "Seeded attachment is readable from the vault cache. Viewer status: " + ViewerStatus(viewer));
            ClickMenu(downloadItem);
            for (int i = 0; i < 100 && !File.Exists(savedPath); i++)
            {
                await Task.Delay(50);
                await SettleAsync(window);
            }
            Require(File.Exists(savedPath) && File.ReadAllBytes(savedPath).AsSpan().SequenceEqual(pngBytes),
                "Unlocked export publishes the cached attachment bytes. Viewer status: " + ViewerStatus(viewer));
            ClickMenu(downloadItem);
            for (int i = 0; i < 100 && !File.Exists(siblingPath); i++)
            {
                await Task.Delay(50);
                await SettleAsync(window);
            }
            Require(File.Exists(siblingPath) && File.ReadAllBytes(siblingPath).AsSpan().SequenceEqual(pngBytes) &&
                    File.ReadAllBytes(savedPath).AsSpan().SequenceEqual(pngBytes),
                "A second export takes the next numbered name and leaves the first file intact.");
            string late = "arrived behind the photo";
            host.DebugShell!.SetNotificationSettings(enabled: true, sound: false, showPreview: true);
            host.DebugVault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at,is_unread)
                    VALUES('h9-late-event',$chat,$peer,$device,2,'text',$body,5,2,1);
                    """;
                cmd.Parameters.AddWithValue("$chat", chatId);
                cmd.Parameters.AddWithValue("$peer", peer);
                cmd.Parameters.AddWithValue("$device", new byte[16]);
                cmd.Parameters.AddWithValue("$body", late);
                cmd.ExecuteNonQuery();
            });
            host.RefreshAfterInboxSync(host.DebugLifecycle!, new InboxSyncResult(true, [new InboxSyncChat(chatId, 1, false, late)]));
            Require(alerts.Chats.SequenceEqual([chatId]), "A message that arrives while a photo is open still notifies.");
            string[] Waiting() => [.. host.DebugVault!.LoadPendingTextSends(chatId).Select(text => text.Body)];
            async Task WaitForSendsAsync(int count)
            {
                for (int i = 0; i < 100 && Waiting().Length < count; i++) await Task.Delay(50);
                await SettleAsync(window);
            }
            alerts.Reply!("on my way");
            await WaitForSendsAsync(1);
            Require(Waiting().SequenceEqual(["on my way"]), "A notification reply is kept while a photo is open.");
            var previousReply = alerts.Reply;
            host.DebugShell!.SetNotificationSettings(enabled: true, sound: false, showPreview: false);
            host.RefreshAfterInboxSync(host.DebugLifecycle!, new InboxSyncResult(true, [new InboxSyncChat(chatId, 1, false, late)]));
            Require(alerts.Chats.Last() == "" && alerts.Sender is null && alerts.Preview is null &&
                alerts.Count == 0 && alerts.Reply is null, "Private alerts contain no chat, sender, count, text or reply.");
            previousReply!("reply after hiding previews");
            Require(Waiting().SequenceEqual(["on my way"]), "A reply retained from a detailed alert cannot send with previews off.");
            viewer.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) is "Close" or "Back")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            bool Listed() => host.DebugShell!.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == late);
            for (int i = 0; i < 100 && !Listed(); i++)
            {
                await Task.Delay(50);
                await SettleAsync(window);
            }
            Require(Listed(), "Closing the photo shows the message that arrived behind it.");
            var workspace = host.DebugShell!;
            Button FileTile(string name) => workspace.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == $"Open {name}");
            Button OpenReviewAction(string label) => workspace.GetVisualDescendants().OfType<Button>()
                .Single(b => b.IsEffectivelyVisible && Equals(b.Content, label));
            Click(FileTile("Travel.pdf"));
            await SettleAsync(window);
            Capture(window, captures, "file-open-obsidian.png");
            Click(OpenReviewAction("Cancel"));
            Require(openCount == 0 && !Directory.Exists(openDirectory), "Cancel never stages or opens a file.");

            UiTheme.Apply(UiTheme.Snow);
            Click(FileTile("Travel.pdf"));
            await SettleAsync(window);
            Capture(window, captures, "file-open-snow.png");
            Click(OpenReviewAction("Open"));
            var openedFile = await handedOff.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Require(openedFile.Type == "application/pdf" && openedFile.Name == "Travel.pdf" &&
                    Path.GetExtension(openedFile.Path) == ".pdf" && File.ReadAllBytes(openedFile.Path).AsSpan().SequenceEqual(pdfBytes),
                "Open hands off verified PDF contents with a locally approved file type.");
            await SettleAsync(window);
            UiTheme.Apply(UiTheme.Obsidian);
            Click(FileTile("Unreadable.pdf"));
            Click(OpenReviewAction("Open"));
            for (int i = 0; i < 35 && !workspace.GetVisualDescendants().OfType<TextBlock>()
                     .Any(t => t.IsEffectivelyVisible && t.Text == "This file couldn't be verified."); i++)
                await SettleAsync(window);
            Require(openCount == 1 && Directory.GetFiles(openDirectory).Length == 1 &&
                    workspace.GetVisualDescendants().OfType<TextBlock>()
                        .Any(t => t.IsEffectivelyVisible && t.Text == "This file couldn't be verified."),
                "A mislabeled file is refused before the system handler or a temporary copy is used.");
            if (OperatingSystem.IsWindows())
            {
                string expired = Path.Combine(openDirectory, "yinwyr-open-expired.txt");
                File.WriteAllText(expired, "Expired fixture");
                File.SetCreationTimeUtc(expired, DateTime.UtcNow.AddHours(-1));
                var revoked = new List<string>();
                AttachmentOpenFile.CleanupExpired(openDirectory, path =>
                {
                    Require(File.Exists(path), "Temporary access is revoked before the expired file is removed.");
                    revoked.Add(path);
                });
                Require(revoked.SequenceEqual([expired]) && !File.Exists(expired) &&
                    Directory.GetFiles(openDirectory).Length == 1, "Cleanup revokes only the expired file.");
            }

            var textTile = host.DebugShell!.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == $"Open {textFileName}");
            Click(textTile);
            Button? saveText = null;
            for (int i = 0; i < 40 && saveText is null; i++)
            {
                await SettleAsync(window);
                saveText = host.DebugShell.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => button.IsEffectivelyVisible && Equals(button.Content, "Save a copy"));
            }
            Require(saveText is not null && !File.Exists(savedTextPath), "A text attachment previews without exporting automatically.");
            Click(saveText!);
            for (int i = 0; i < 40 && !File.Exists(savedTextPath); i++) await SettleAsync(window);
            Require(File.Exists(savedTextPath) && File.ReadAllBytes(savedTextPath).AsSpan().SequenceEqual(textFileBytes),
                "Save a copy publishes the verified contents from the text preview.");
            await SettleAsync(window);
            var composer = host.DebugShell!.GetVisualDescendants().OfType<TextBox>().Single(t => AutomationProperties.GetName(t) == "Message");
            var send = host.DebugShell.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Send message");
            void TapSend() => send.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            composer.Text = "first";
            await SettleAsync(window);
            Require(send.IsEnabled, "A text can be sent before the session is renewed, so that it waits for the connection.");
            TapSend();
            TapSend();
            composer.Text = "second";
            await SettleAsync(window);
            TapSend();
            await WaitForSendsAsync(3);
            await Task.Delay(200);
            Require(Waiting().SequenceEqual(["on my way", "first", "second"]),
                "Texts sent in quick succession are all kept, and a double tap sends once: " + string.Join(", ", Waiting()));
            for (int i = 0; i < 40 && composer.Text != ""; i++) await SettleAsync(window);
            Require(composer.Text == "" && host.DebugShell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "second"),
                "A sent text moves from the composer into the chat before any answer from the service.");
            string typed = "";
            for (int round = 0; round < 5; round++)
            {
                Task refresh = host.DebugShell.RefreshLocalWorkspaceAsync();
                while (!refresh.IsCompleted)
                {
                    composer.Text = typed += "k";
                    await Task.Delay(1);
                }
                await refresh;
                Require(composer.Text == typed, "Typing through a refresh keeps every letter.");
            }
            composer.Text = "";
            await SettleAsync(window);
            host.HandleAppBackground();
            await SettleAsync(window);
            Require(File.Exists(savedPath) && File.Exists(siblingPath) &&
                    Directory.GetFiles(downloadFolder, ".yinwyr-*.partial").Length == 0,
                "Backgrounding after export leaves the published files and no partials.");
            await host.LockAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await SettleAsync(window);
            await host.StopAsync();
            host = null;

            host = NewHost();
            await OpenWorkspaceAsync(host);
            byte[]? reopened = host.DebugVault!.OpenCachedImageAttachment(chatId, "h9-export-event", group);
            bool reopenedMatches = reopened is not null && reopened.AsSpan().SequenceEqual(pngBytes);
            if (reopened is not null) CryptographicOperations.ZeroMemory(reopened);
            Require(reopenedMatches, "The attachment stays cached and exportable after stop and reopen.");
            viewer = await OpenViewerAsync(host);
            Require(host.DebugVault.ClearDownloadedAttachments(host.DebugVault.ReadLocalStorageUsage().CacheRevision),
                "The fixture clears downloaded files.");
            ClickMenu(DownloadMenuItem(viewer));
            for (int i = 0; i < 100 && !ViewerStatus(viewer).Contains("Couldn", StringComparison.Ordinal); i++)
            {
                await Task.Delay(50);
                await SettleAsync(window);
            }
            Require(ViewerStatus(viewer) == "Couldn't download this file. Check that you're online and signed in, then try again.",
                "A download that fails offline says so in the viewer. Viewer status: " + ViewerStatus(viewer));
            await host.StopAsync();
            host = null;
        }
        finally
        {
            AccountAvailability.SetDebugOverride(false);
            if (host is not null) await host.StopAsync();
            if (File.Exists(savedPath)) File.Delete(savedPath);
            if (File.Exists(savedTextPath)) File.Delete(savedTextPath);
            if (File.Exists(siblingPath)) File.Delete(siblingPath);
            if (File.Exists(stalePartialPath)) File.Delete(stalePartialPath);
            CryptographicOperations.ZeroMemory(peer);
            CryptographicOperations.ZeroMemory(group);
            CryptographicOperations.ZeroMemory(pngBytes);
            if (Directory.Exists(root)) Directory.Delete(root, true);
            window.Width = 1120;
            window.Height = 740;
        }
    }

    private static async Task ExerciseSendDraftGuardsAsync(MainWindow window)
    {
        // 1. ChatPane: staged regular photo + composer text must NOT double-fire SendRequested.
        var photo = new AttachmentDraft(Guid.NewGuid(),
            new AttachmentInfo("photo.jpg", AttachmentKind.Image, 128), false);
        var textFile = new AttachmentDraft(Guid.NewGuid(),
            new AttachmentInfo("Message.txt", AttachmentKind.Text, 9000), true);
        var peerHex = new string('b', 64);
        var chat = MakeChat("mira", "Mira", []) with
        {
            PeerAccountId = peerHex,
            AttachmentDrafts = [photo]
        };
        var pane = new ChatPane();
        pane.SetLocalWorkspace();
        pane.SetMessagingAccess(true, false, attachmentsAllowed: true);
        window.Width = 1120;
        window.Height = 740;
        window.SetView(pane);
        await SettleAsync(window);

        int attachmentSendCalls = 0, textSendCalls = 0;
        bool sawSeparateText = false;
        pane.AttachmentSendRequested += (_, _, _, separate) =>
        {
            attachmentSendCalls++;
            sawSeparateText = separate;
        };
        pane.SendRequested += (_, _, _) => textSendCalls++;
        pane.LoadConversation(chat, "Hello with photo", null, true);
        await SettleAsync(window);
        var composer = pane.GetVisualDescendants().OfType<TextBox>()
            .Single(b => AutomationProperties.GetName(b) == "Message");
        composer.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await SettleAsync(window);
        Require(attachmentSendCalls == 1 && sawSeparateText && textSendCalls == 0,
            $"Staged photo + composer text must fire AttachmentSendRequested once and never fall through to SendRequested (att={attachmentSendCalls}, txt={textSendCalls}).");

        // Pasted/oversized text-file draft (IsTextDraft=true): Enter with empty composer must not send,
        // and ordinary .txt file with <=8KB text must not fall through to SendRequested.
        attachmentSendCalls = 0;
        textSendCalls = 0;
        pane.LoadConversation(chat with { AttachmentDrafts = [textFile] }, "", null, true);
        await SettleAsync(window);
        composer.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await SettleAsync(window);
        Require(attachmentSendCalls == 0 && textSendCalls == 0,
            "An empty composer with a text-file draft must not trigger send.");
        var ordinaryDoc = new AttachmentDraft(Guid.NewGuid(),
            new AttachmentInfo("notes.pdf", AttachmentKind.File, 1200), false);
        pane.LoadConversation(chat with { AttachmentDrafts = [ordinaryDoc] }, "short note", null, true);
        await SettleAsync(window);
        composer.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await SettleAsync(window);
        Require(attachmentSendCalls == 1 && sawSeparateText && textSendCalls == 0,
            $"A regular file with short composer text sends once via AttachmentSendRequested and never falls through to SendRequested (att={attachmentSendCalls}, sep={sawSeparateText}, txt={textSendCalls}).");

        // 2. AccountHost + ProtectedVault E2E: Saved Messages, Direct Chat offline/auth guards, draft preservation, dedup.
        string root = Path.Combine(Path.GetTempPath(), "yinwyr-ws1-host-" + Guid.NewGuid().ToString("N"));
        byte[] peer = FixtureId("ws1-peer");
        byte[] group = RandomNumberGenerator.GetBytes(32);
        string directChatId = Convert.ToHexString(group).ToLowerInvariant();
        using var protector = new TestVaultProtector();
        using var deviceProtector = new TestDeviceProtector();
        AccountHost? host = null;
        AccountAvailability.SetDebugOverride(true);
        try
        {
            var store = new ProtectedVault(root, protector);
            using (var seeded = await store.CreateAsync())
            {
                seeded.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    byte[] zero = new byte[32];
                    using var serviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    cmd.CommandText = """
                        INSERT INTO account_meta(id,account_id,handle,display_name,own_device_id,is_approving_device,
                            service_p256_priv,service_p256_pub,mls_sig_priv,mls_sig_pub,archive_writer_priv,archive_writer_pub,
                            wrapped_admin_priv,head_digest,hw_recovery_gen,hw_sequence,hw_deletion_floor,hw_witness_ts,
                            is_retired,is_frozen)
                        VALUES(1,$account,'me','Me',$device,1,$servicePriv,$servicePub,$zero,$zero,$zero,$zero,NULL,$zero,1,1,0,0,0,0);
                        INSERT INTO account_enrollment(id,service_origin,credential_id,password_salt,password_iterations,
                            inbox_write_capability,is_confirmed,stay_signed_in)
                        VALUES(1,'https://yinwyr.test',X'',$salt,$iterations,$capability,1,1);
                        """;
                    cmd.Parameters.AddWithValue("$account", RandomNumberGenerator.GetBytes(32));
                    cmd.Parameters.AddWithValue("$device", new byte[16]);
                    cmd.Parameters.AddWithValue("$zero", zero);
                    cmd.Parameters.AddWithValue("$servicePriv", serviceKey.ExportPkcs8PrivateKey());
                    cmd.Parameters.AddWithValue("$servicePub", serviceKey.ExportSubjectPublicKeyInfo());
                    cmd.Parameters.AddWithValue("$salt", RandomNumberGenerator.GetBytes(AccountPassword.SaltLength));
                    cmd.Parameters.AddWithValue("$iterations", AccountPassword.KdfIterations);
                    cmd.Parameters.AddWithValue("$capability", RandomNumberGenerator.GetBytes(32));
                    cmd.ExecuteNonQuery();
                });
                seeded.EnsureConversation(new StoredConversation(directChatId, peer, group, false, false, false, 1));
                seeded.UpsertContact(new StoredContact(peer, new byte[32], "mira", "Mira", FriendTrustState.Verified, null, null, "fp", null, 1));
            }

            var alerts = new AlertRecorder();
            var login = new LoginView();
            var wire = new SignInFixtureHandler { AllowSignIn = false };
            CallMediaFixture? media = null;
            host = new AccountHost(login, root, new Uri("https://yinwyr.test"), _ => null, true, notifications: alerts,
                deviceKeyProtector: () => deviceProtector,
                callMediaFactory: (_, call) => media = new CallMediaFixture(call),
                debugHooks: new AccountHost.DebugHooks
                {
                    OverrideProtector = _ => protector,
                    CreateWireHandler = () => wire
                });
            window.SetView(host);
            await SettleAsync(window);
            host.DebugStartOpen();
            for (int i = 0; i < 100 && host.DebugShell is null; i++)
            {
                await Task.Delay(50);
                await SettleAsync(window);
            }
            Require(host.DebugShell is not null && host.DebugVault is not null && host.DebugLifecycle is not null,
                "The seeded WS1 host opens its workspace.");
            var shell = host.DebugShell!;
            var vault = host.DebugVault!;

            // 2a. Saved Messages normalization, oversize rejection, and draft revision dedup.
            string savedChatId = vault.EnsureSavedConversation()!.ChatId;
            int SavedCount() => vault.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM events WHERE chat_id=$chat AND event_type='text';";
                cmd.Parameters.AddWithValue("$chat", savedChatId);
                return Convert.ToInt32(cmd.ExecuteScalar());
            });
            await shell.RefreshLocalWorkspaceAsync();
            shell.SelectConversation(savedChatId);
            await SettleAsync(window);
            await Task.Delay(120);
            await SettleAsync(window);
            shell.SetPreviewMessagingAccess(true);
            shell.DebugChatPane.SetDraftPersistence(true);
            await SettleAsync(window);

            var shellComposer = shell.GetVisualDescendants().OfType<TextBox>()
                .Single(b => AutomationProperties.GetName(b) == "Message");
            var shellSend = shell.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Send message");

            // Whitespace-only send preserves draft and stores nothing.
            shellComposer.Text = "   ";
            await SettleAsync(window);
            string beforeClick = shellComposer.Text ?? "<null>";
            bool sendEnabled = shellSend.IsEnabled;
            shellSend.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(120);
            await SettleAsync(window);
            Require(SavedCount() == 0 && shellComposer.Text == "   ",
                $"WS fail: before='{beforeClick}', sendEn={sendEnabled}, count={SavedCount()}, after='{shellComposer.Text}', curChat={shell.DebugChatPane.CurrentConversationId}");

            // Oversize UTF-8 message is rejected, disables Send with inline byte counter, and preserves the draft.
            string oversized = new string('é', AuthenticatedAppEvent.MaxBodyUtf8Bytes);
            shellComposer.Text = oversized;
            await SettleAsync(window);
            Require(!shellSend.IsEnabled &&
                    shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
                        (t.Text ?? "").Contains("over limit", StringComparison.OrdinalIgnoreCase)),
                "An oversized UTF-8 message disables Send and shows the inline byte limit.");
            shellComposer.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await Task.Delay(120);
            await SettleAsync(window);
            Require(SavedCount() == 0 && shellComposer.Text == oversized,
                "An oversized UTF-8 message stores nothing and preserves the draft.");

            // Valid message with surrounding whitespace is normalized to "hello saved" and sent only once.
            shell.SetPreviewMessagingAccess(true);
            shellComposer.Text = "  hello saved  ";
            await SettleAsync(window);
            shellSend.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            shellSend.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 60 && SavedCount() == 0; i++)
            {
                await Task.Delay(50);
                await SettleAsync(window);
            }
            await Task.Delay(150);
            await SettleAsync(window);
            string[] savedBodies = vault.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT body_text FROM events WHERE chat_id=$chat AND event_type='text' ORDER BY logical_seq;";
                cmd.Parameters.AddWithValue("$chat", savedChatId);
                using var r = cmd.ExecuteReader();
                var list = new List<string>();
                while (r.Read()) list.Add(r.GetString(0));
                return list.ToArray();
            });
            Require(savedBodies.SequenceEqual(["hello saved"]) && shellComposer.Text == "",
                $"Saved Messages must normalize whitespace and send once without duplicates (bodies={string.Join("|", savedBodies)}).");

            // 2b. Direct Chat offline & signInNeeded guards + draft preservation.
            // Move to Direct Chat while the test transport is offline.
            shell.SetPreviewMessagingAccess(false);
            shell.SetServiceAccess(true, false, signInNeeded: false);
            shell.SetConnectionState(false);
            shell.SelectConversation(directChatId);
            shell.DebugChatPane.SetMessagingAccess(true, false, attachmentsAllowed: true, canQueue: true);
            await SettleAsync(window);

            // 1) Offline regular PDF + text queues both cleanly together without dropping text.
            var pdfFile = Path.Combine(Path.GetTempPath(), $"yinwyr-ws1-doc-{Guid.NewGuid():N}.pdf");
            try
            {
                await File.WriteAllBytesAsync(pdfFile, "%PDF-1.4\n%%EOF"u8.ToArray());
                await host.DebugLifecycle!.StageDirectFileAsync(directChatId, "notes.pdf", new MemoryStream("%PDF-1.4\n%%EOF"u8.ToArray()));
                await shell.RefreshLocalWorkspaceAsync();
                shell.SelectConversation(directChatId);
                shell.DebugChatPane.SetMessagingAccess(true, false, attachmentsAllowed: true, canQueue: true);
                await SettleAsync(window);

                shellComposer.Text = "Queue me with the file";
                await SettleAsync(window);
                shellComposer.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                for (int i = 0; i < 60 && vault.LoadPendingTextSends(directChatId).Count < 1; i++)
                {
                    await Task.Delay(50);
                    await SettleAsync(window);
                }
                await Task.Delay(150);
                await SettleAsync(window);
                Require(vault.LoadPendingTextSends(directChatId).Count == 1 && shellComposer.Text == "",
                    "Offline regular file + text queues both cleanly and clears the composer once queued.");

                // 2) Offline non-queueable pasted text draft + typed text refuses BEFORE sending text and keeps both intact!
                await host.DebugLifecycle!.StageDirectPastedTextAsync(directChatId, "pasted body content");
                await shell.RefreshLocalWorkspaceAsync();
                shell.SelectConversation(directChatId);
                shell.DebugChatPane.SetMessagingAccess(true, false, attachmentsAllowed: true, canQueue: true);
                await SettleAsync(window);

                shellComposer.Text = "Keep me safe";
                await SettleAsync(window);
                shellComposer.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                await Task.Delay(200);
                await SettleAsync(window);
                Require(vault.LoadPendingTextSends(directChatId).Count == 1 &&
                        shellComposer.Text == "Keep me safe" &&
                        vault.BuildWorkspaceSnapshot(false, false).Conversations.First(c => c.Id == directChatId).AttachmentDrafts?.Count == 1 &&
                        shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
                            (t.Text ?? "").Contains("offline", StringComparison.OrdinalIgnoreCase)),
                    "Offline non-queueable attachment + text send must refuse cleanly without sending text and keep both draft text and staged file.");
            }
            finally
            {
                if (File.Exists(pdfFile)) File.Delete(pdfFile);
            }

            // Keep background refreshes from replacing the injected service state.
            var idleTimer = GetIdleTimer(host);
            idleTimer.Stop();
            if (GetSync(host) is { } backgroundSync)
            {
                await backgroundSync.StopAsync();
                await SettleAsync(window);
            }

            // A refused session keeps the draft while offline.
            shell.SetServiceAccess(true, false, signInNeeded: true);
            shell.SetConnectionState(false, immediate: true);
            shell.Navigate(AppRoute.Settings);
            shell.SelectSettings(SettingsSection.Account);
            await SettleAsync(window);
            var settingsPane = shell.GetVisualDescendants().OfType<SettingsPane>().Single();
            Require(!settingsPane.GetVisualDescendants().OfType<Button>().Any(b =>
                        AutomationProperties.GetName(b) is "Sign in" or "Sign in again") &&
                    settingsPane.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Sign out") &&
                    shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "Offline"),
                "Offline Account settings with signInNeeded keeps local sign-out and single top Offline indicator without misleading Sign in.");

            shell.Navigate(AppRoute.Messages);
            shell.SelectConversation(directChatId);
            await SettleAsync(window);
            shell.DebugChatPane.SetMessagingAccess(false, false, attachmentsAllowed: true, sessionExpired: true, canQueue: false);
            shellComposer.Text = "Do not lose me";
            await SettleAsync(window);
            shellComposer.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await Task.Delay(150);
            await SettleAsync(window);
            Require(vault.LoadPendingTextSends(directChatId).Count == 1 && shellComposer.Text == "Do not lose me",
                "Direct text send while signInNeeded must refuse without queuing and keep the draft intact.");

            // Tapping Sign in while offline shows a clean error without crashing or losing the workspace.
            shell.SetConnectionState(true);
            shell.Navigate(AppRoute.Settings);
            shell.SelectSettings(SettingsSection.Account);
            await SettleAsync(window);
            settingsPane = shell.GetVisualDescendants().OfType<SettingsPane>().Single();
            settingsPane.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Sign in again")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 60 && !shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
                     (t.Text ?? "").Contains("Couldn't reach YINWYR", StringComparison.OrdinalIgnoreCase)); i++)
            {
                await Task.Delay(50);
                await SettleAsync(window);
            }
            Require(host.DebugShell is not null && host.DebugVault is not null &&
                    shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
                        (t.Text ?? "").Contains("Couldn't reach YINWYR", StringComparison.OrdinalIgnoreCase)),
                "Sign-in while offline surfaces an inline connection error without closing the workspace or vault.");

            var lifecycle = host.DebugLifecycle!;
            wire.AllowSignIn = true;
            wire.AllowDeviceRenewal = true;
            Require(await lifecycle.RenewSessionAsync(), "The fixture renews the session before starting call media.");
            byte[] callId = RandomNumberGenerator.GetBytes(32);
            byte[] context = CallContextHash.Derive(group);
            var snapshot = new CallSnapshot(callId, context, CallPhase.Active, []);
            var call = new DirectCallSession(directChatId, callId, context, group, 1, peer, snapshot, true);
            BeginTestCallMedia(host, lifecycle, call, startVideo: false);
            var activeMedia = media ?? throw new InvalidOperationException("The host did not start the call fixture.");
            Require(shell.CallSurfaceVisible && host.ActiveCallToken is not null,
                "Call media is active before the service session expires.");

            Interlocked.Exchange(ref GetSessionExpiry(lifecycle), DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1);
            idleTimer.Start();
            await activeMedia.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(12));
            Require(activeMedia.Stops == 1 && activeMedia.HangUps == 0 && host.ActiveCallToken is null &&
                    !shell.CallSurfaceVisible && !shell.CallStripVisible,
                "Expired service access stops and disposes media locally, without a remote hang-up.");

            await host.StopAsync();
            host = null;
        }
        finally
        {
            AccountAvailability.SetDebugOverride(false);
            if (host is not null) await host.StopAsync();
            CryptographicOperations.ZeroMemory(peer);
            CryptographicOperations.ZeroMemory(group);
            if (Directory.Exists(root)) Directory.Delete(root, true);
            window.Width = 1120;
            window.Height = 740;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "idleTimer")]
    private static extern ref DispatcherTimer GetIdleTimer(AccountHost host);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sync")]
    private static extern ref Yinwyr.Core.Sync.AccountSyncCoordinator? GetSync(AccountHost host);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sessionExpiry")]
    private static extern ref long GetSessionExpiry(AccountLifecycle lifecycle);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "BeginCallMedia")]
    private static extern void BeginTestCallMedia(AccountHost host, AccountLifecycle owner, DirectCallSession call, bool startVideo);

    private static async Task ExerciseLocalProfileAndRecoveryAsync(MainWindow window)
    {
        var login = new LoginView();
        window.Width = 410;
        window.Height = 780;
        window.SetView(login);
        await SettleAsync(window);
        bool retried = false;
        login.RetryStorageRequested += () => retried = true;
        login.SetAvailability(hasLocalAccount: true, canSignIn: true, canCreate: false, message: "", showAccountName: true, accountHandle: "someone");
        Require(!login.FindControl<Button>("RetryStorageButton")!.IsVisible, "Unlock never shows a storage retry.");
        login.FindControl<TextBox>("PasswordBox")!.Text = "";
        login.FindControl<Button>("SignInButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        login.SetAvailability(hasLocalAccount: false, canSignIn: false, canCreate: false,
            message: "YINWYR can't access this device's storage right now.",
            hasLocalVault: true, canRetryStorage: true);
        var signInErr = login.FindControl<TextBlock>("SignInError")!;
        Require(((ISolidColorBrush)signInErr.Foreground!).Color == Palette.WarningText.Color,
            "LoginView sign-in error uses WarningTextBrush for readable warning contrast.");
        signInErr.Text = "Enter your username and password.";
        signInErr.IsVisible = true;
        await SettleAsync(window);
        var retryBtn = login.FindControl<Button>("RetryStorageButton")!;
        var vaultNotice = login.FindControl<TextBlock>("LocalVaultNotice")!;
        Require(vaultNotice.IsEffectivelyVisible && retryBtn.IsEffectivelyVisible,
            "Inaccessible storage shows a retry.");
        retryBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(retried, "Retry checks storage again.");

        string root = Path.Combine(Path.GetTempPath(), "yinwyr-ws35-host-" + Guid.NewGuid().ToString("N"));
        string accountDir = Path.Combine(root, "account");
        string blockedPath = Path.Combine(root, "not-a-directory");
        using var protector = new TestVaultProtector();
        using var deviceProtector = new TestDeviceProtector();
        AccountHost? host = null;
        AccountAvailability.SetDebugOverride(true);
        try
        {
            Directory.CreateDirectory(accountDir);
            string strayTemp = Path.Combine(accountDir, "vault.key.dead.tmp");
            File.WriteAllBytes(strayTemp, [1, 2, 3]);
            var interruptedLogin = new LoginView();
            host = new AccountHost(interruptedLogin, accountDir, new Uri("https://yinwyr.test"), _ => null, true,
                deviceKeyProtector: () => deviceProtector,
                debugHooks: new AccountHost.DebugHooks
                {
                    OverrideProtector = _ => protector,
                    CreateWireHandler = () => new OfflineHttpHandler()
                });
            window.SetView(host);
            await SettleAsync(window);
            var erase = interruptedLogin.FindControl<Button>("EraseDeviceButton")!;
            Require(erase.IsEffectivelyVisible && !interruptedLogin.FindControl<TextBox>("PasswordBox")!.IsEffectivelyVisible &&
                    !interruptedLogin.FindControl<Button>("RetryStorageButton")!.IsEffectivelyVisible,
                "An interrupted vault offers one erase action and no unusable password or retry.");
            erase
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            Require(host.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                    (t.Text ?? "").Contains("Cannot be undone", StringComparison.OrdinalIgnoreCase)),
                "Erase confirmation warns that local erase cannot be undone.");
            host.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Cancel"))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            Require(File.Exists(strayTemp), "Cancelling local vault erase leaves local vault files completely intact.");
            Require(ReferenceEquals(host.Content, interruptedLogin) && !File.Exists(Path.Combine(accountDir, "signed.out")),
                "Cancelling returns to entry without marking the account signed out.");
            await host.StopAsync();
            host = null;

            File.WriteAllText(blockedPath, "blocking-file");
            var blockedLogin = new LoginView();
            host = new AccountHost(blockedLogin, blockedPath, new Uri("https://yinwyr.test"), _ => null, true,
                deviceKeyProtector: () => deviceProtector,
                debugHooks: new AccountHost.DebugHooks
                {
                    OverrideProtector = _ => protector,
                    CreateWireHandler = () => new OfflineHttpHandler()
                });
            window.SetView(host);
            await SettleAsync(window);
            var retry = blockedLogin.FindControl<Button>("RetryStorageButton")!;
            Require(retry.IsEffectivelyVisible && !blockedLogin.FindControl<Button>("EraseDeviceButton")!.IsEffectivelyVisible,
                "Inaccessible storage offers retry and never offers erase.");
            File.Delete(blockedPath);
            retry.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            Require(ReferenceEquals(host.Content, blockedLogin) &&
                    !blockedLogin.FindControl<Button>("RetryStorageButton")!.IsEffectivelyVisible &&
                    !blockedLogin.FindControl<Button>("CreateButton")!.IsEffectivelyVisible &&
                    blockedLogin.FindControl<TextBlock>("AccessNotice")!.Text == "Account access is unavailable.",
                "Retrying after storage recovers returns to guest entry with enrollment still held.");
            await host.StopAsync();
            host = null;

            // 4. WS3 Local Profile persistence in SettingsPane + ProtectedVault.
            string profileDir = Path.Combine(root, "profile");
            Directory.CreateDirectory(profileDir);
            var store = new ProtectedVault(profileDir, protector);
            using (var seeded = await store.CreateAsync())
            {
                seeded.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    byte[] zero = new byte[32];
                    using var serviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    cmd.CommandText = """
                        INSERT INTO account_meta(id,account_id,handle,display_name,own_device_id,is_approving_device,
                            service_p256_priv,service_p256_pub,mls_sig_priv,mls_sig_pub,archive_writer_priv,archive_writer_pub,
                            wrapped_admin_priv,head_digest,hw_recovery_gen,hw_sequence,hw_deletion_floor,hw_witness_ts,
                            is_retired,is_frozen)
                        VALUES(1,$account,'me','Account Name',$device,1,$servicePriv,$servicePub,$zero,$zero,$zero,$zero,NULL,$zero,1,1,0,0,0,0);
                        INSERT INTO account_enrollment(id,service_origin,credential_id,password_salt,password_iterations,
                            inbox_write_capability,is_confirmed,stay_signed_in)
                        VALUES(1,'https://yinwyr.test',X'',$salt,$iterations,$capability,1,1);
                        """;
                    cmd.Parameters.AddWithValue("$account", RandomNumberGenerator.GetBytes(32));
                    cmd.Parameters.AddWithValue("$device", new byte[16]);
                    cmd.Parameters.AddWithValue("$zero", zero);
                    cmd.Parameters.AddWithValue("$servicePriv", serviceKey.ExportPkcs8PrivateKey());
                    cmd.Parameters.AddWithValue("$servicePub", serviceKey.ExportSubjectPublicKeyInfo());
                    cmd.Parameters.AddWithValue("$salt", RandomNumberGenerator.GetBytes(AccountPassword.SaltLength));
                    cmd.Parameters.AddWithValue("$iterations", AccountPassword.KdfIterations);
                    cmd.Parameters.AddWithValue("$capability", RandomNumberGenerator.GetBytes(32));
                    cmd.ExecuteNonQuery();
                });
            }
            var profileLogin = new LoginView();
            host = new AccountHost(profileLogin, profileDir, new Uri("https://yinwyr.test"), _ => null, true,
                deviceKeyProtector: () => deviceProtector,
                debugHooks: new AccountHost.DebugHooks
                {
                    OverrideProtector = _ => protector,
                    CreateWireHandler = () => new OfflineHttpHandler()
                });
            window.Width = 1120;
            window.Height = 740;
            window.SetView(host);
            await SettleAsync(window);
            host.DebugStartOpen();
            for (int i = 0; i < 100 && host.DebugShell is null; i++)
            {
                await Task.Delay(50);
                await SettleAsync(window);
            }
            Require(host.DebugShell is not null && host.DebugVault is not null, "Seeded profile host opens workspace.");
            var shell = host.DebugShell!;
            shell.SetServiceAccess(true, false, signInNeeded: false);
            shell.SetConnectionState(false);
            shell.Navigate(AppRoute.Settings);
            shell.SelectSettings(SettingsSection.Account);
            await SettleAsync(window);
            var settingsPane = shell.GetVisualDescendants().OfType<SettingsPane>().Single();
            settingsPane.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Edit profile")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            var nameBox = shell.GetVisualDescendants().OfType<TextBox>()
                .Single(t => AutomationProperties.GetName(t) == "Display name");
            Require(shell.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Save profile"),
                "Edit Profile panel presents a single Save profile action.");
            var changePhotoBtn = shell.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Change photo");
            Require(changePhotoBtn.IsEnabled &&
                    shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Currently shared with verified friends."),
                "Local profile photo stays editable offline and the editor describes its current sharing audience.");
            nameBox.Text = "My Local Alias";
            shell.GetVisualDescendants().OfType<EditProfileView>().Single().GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Friends")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            shell.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Save profile")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            bool ProfileSaveConfirmed() =>
                !shell.GetVisualDescendants().OfType<EditProfileView>().Any() &&
                shell.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                    t.IsEffectivelyVisible && t.Text == "Profile saved on this device.");
            for (int i = 0; i < 60 && !ProfileSaveConfirmed(); i++)
            {
                await SettleAsync(window);
            }
            Require(host.DebugVault!.ReadLocalProfile().DisplayNameOverride == "My Local Alias" &&
                    host.DebugVault!.ReadLocalProfile().Visibility == ProfileVisibility.ContactsOnly && ProfileSaveConfirmed(),
                "Saving persists the profile and confirms the local save after the editor closes.");

            // Reserved name shows error and preserves the previous valid local override.
            settingsPane = shell.GetVisualDescendants().OfType<SettingsPane>().Single();
            settingsPane.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Edit profile")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            nameBox = shell.GetVisualDescendants().OfType<TextBox>()
                .Single(t => AutomationProperties.GetName(t) == "Display name");
            nameBox.Text = "admin";
            await SettleAsync(window);
            shell.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Save profile")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 60 && !shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
                     (t.Text ?? "").Contains("reserved", StringComparison.OrdinalIgnoreCase)); i++)
            {
                await Task.Delay(50);
                await SettleAsync(window);
            }
            Require(host.DebugVault!.ReadLocalProfile().DisplayNameOverride == "My Local Alias" &&
                    shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
                        (t.Text ?? "").Contains("reserved", StringComparison.OrdinalIgnoreCase)),
                "A reserved display name surfaces an inline error in Edit Profile without overwriting the saved name.");

            // Clearing display name and resetting visibility back to Everyone restores defaults in the vault.
            nameBox = shell.GetVisualDescendants().OfType<TextBox>()
                .Single(t => AutomationProperties.GetName(t) == "Display name");
            nameBox.Text = "";
            shell.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Everyone")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            shell.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Save profile")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 60 && host.DebugVault!.ReadLocalProfile().DisplayNameOverride is not null; i++)
            {
                await Task.Delay(50);
                await SettleAsync(window);
            }
            Require(host.DebugVault!.ReadLocalProfile().DisplayNameOverride is null &&
                    host.DebugVault!.ReadLocalProfile().Visibility == ProfileVisibility.Everyone,
                "Clearing the display name and visibility resets to Everyone with null override.");
            await host.StopAsync();
            host = null;
        }
        finally
        {
            AccountAvailability.SetDebugOverride(false);
            if (host is not null) await host.StopAsync();
            if (File.Exists(blockedPath)) File.Delete(blockedPath);
            if (Directory.Exists(root)) Directory.Delete(root, true);
            window.Width = 1120;
            window.Height = 740;
        }
    }

    private static async Task ExerciseThemeAsync(MainWindow window, string? captures)
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-theme-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] peer = FixtureId("peer");
        EncryptedVault? vault = null;
        AppShellView? shell = null;
        try
        {
            vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            vault.EnsureConversation(new StoredConversation("chat", peer, new byte[32], false, false, false, 1));
            window.Width = 1120;
            window.Height = 740;
            shell = await AppShellView.OpenLocalWorkspaceAsync(vault);
            window.SetView(shell);
            await SettleAsync(window);
            shell.Navigate(AppRoute.Settings);
            shell.SelectSettings(SettingsSection.Appearance);
            await SettleAsync(window);
            var pane = shell.GetVisualDescendants().OfType<SettingsPane>().Single();
            Require(UiTheme.Current == UiTheme.Obsidian, "Appearance starts on the dark theme.");
            var darkPressOverlay = Palette.PressOverlay.Color;
            Require(((ISolidColorBrush)pane.Background!).Color == Color.Parse("#080808"),
                "The default theme paints the dark canvas.");
            pane.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Snow theme")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            Require(UiTheme.Current == UiTheme.Snow, "Choosing Snow switches the live theme.");
            Require(Palette.PressOverlay.Color != darkPressOverlay && Palette.PressOverlay.Color.R < 32 &&
                    Palette.PressOverlay.Color.A is > 0 and < 90,
                "Message press feedback uses a dark translucent tint on Snow instead of the dark-theme white tint.");
            Require(((ISolidColorBrush)pane.Background!).Color == Color.Parse("#F7F7F5"),
                "Snow repaints the canvas brush, not just the stored preference.");
            var primary = pane.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("primary"));
            Require(((ISolidColorBrush)primary.Background!).Color == Color.Parse("#1A1A19"),
                "Style-level primary brushes follow the Snow theme.");
            for (int i = 0; i < 60 && vault.ReadAppearance().Theme != UiTheme.Snow; i++) await Task.Delay(50);
            Require(vault.ReadAppearance().Theme == UiTheme.Snow, "The Snow choice is saved to the vault.");
            Capture(window, captures, "settings-snow-theme.png");
            shell.SelectConversation("chat");
            await SettleAsync(window);
            var chat = shell.GetVisualDescendants().OfType<ChatPane>().Single();
            Require(((ISolidColorBrush)chat.Background!).Color == Color.Parse("#F7F7F5"),
                "The chat canvas repaints with the Snow theme.");
            var emptyLabel = chat.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Text == "No messages yet.");
            var emptyOverlay = emptyLabel.GetVisualAncestors().OfType<Border>().First();
            Require(emptyOverlay.IsEffectivelyVisible && emptyOverlay.VerticalAlignment == VerticalAlignment.Stretch,
                "The empty conversation state centers over the timeline viewport without reserved indicator rows.");
            Capture(window, captures, "chat-snow-theme.png");
            await shell.CloseLocalWorkspaceAsync();
            shell = null;

            UiTheme.Apply(UiTheme.Obsidian);
            shell = await AppShellView.OpenLocalWorkspaceAsync(vault);
            window.SetView(shell);
            await SettleAsync(window);
            Require(UiTheme.Current == UiTheme.Snow, "Reopening the workspace restores the saved Snow theme.");
            shell.Navigate(AppRoute.Settings);
            shell.SelectSettings(SettingsSection.Appearance);
            await SettleAsync(window);
            pane = shell.GetVisualDescendants().OfType<SettingsPane>().Single();
            pane.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Obsidian theme")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            Require(UiTheme.Current == UiTheme.Obsidian, "Switching back to Dark restores the dark palette.");
            for (int i = 0; i < 60 && vault.ReadAppearance().Theme != UiTheme.Obsidian; i++) await Task.Delay(50);
            Require(vault.ReadAppearance().Theme == UiTheme.Obsidian, "The Dark choice is saved to the vault.");
            await shell.CloseLocalWorkspaceAsync();
            shell = null;
        }
        finally
        {
            UiTheme.Apply(UiTheme.Obsidian);
            if (shell is not null) await shell.CloseLocalWorkspaceAsync();
            vault?.Dispose();
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(peer);
            if (Directory.Exists(directory.FullName)) directory.Delete(true);
        }
    }

    private static async Task ExerciseEntryAsync(MainWindow window, string? captures)
    {
        string root = Path.Combine(Path.GetTempPath(), "yinwyr-product-fixture-" + Guid.NewGuid().ToString("N"));
        string account = Path.Combine(root, "account");
        try
        {
            var login = new LoginView();
            var host = new AccountHost(login, account, null, _ => null, false);
            window.SetView(host);
            await SettleAsync(window);
            await host.ShowWelcomeOnceAsync(root, true);
            Require(File.Exists(Path.Combine(root, "welcome.shown")), "First launch must be recorded even with reduced motion.");
            Require(login.FindControl<Border>("Wordmark")!.Opacity == 1, "Reduced motion renders the completed mark.");
            Capture(window, captures, "desktop-welcome.png");
            await host.StopAsync();

            var animated = new LoginView();
            window.SetView(animated);
            await SettleAsync(window);
            animated.PlayReveal();
            Require(animated.FindControl<Border>("Wordmark")!.Opacity == 0, "Intro begins without wordmark.");
            await Task.Delay(150);
            Capture(window, captures, "welcome-intro.png");
            await Task.Delay(600);
            Require(animated.FindControl<Border>("Wordmark")!.Opacity == 1, "Intro completes.");
            window.Width = 410;
            window.Height = 780;
            await SettleAsync(window);
            Capture(window, captures, "compact-welcome.png");

            Directory.CreateDirectory(account);
            File.WriteAllBytes(Path.Combine(account, "orphan.vault"), [1, 2, 3]);
            var orphan = new AccountHost(new LoginView(), account, null, _ => null, false);
            window.SetView(orphan);
            await SettleAsync(window);
            Require(orphan.Content is LoginView, "Interrupted vault falls back to sign-in with an explanation.");
            Require(!orphan.TryNavigateBack(), "Back at the sign-in root remains available to the OS.");
            Require(!orphan.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && Equals(b.Content, "Create account")), "Interrupted vault cannot create over local data.");
            var orphanLogin = (LoginView)orphan.Content!;
            Require(orphanLogin.FindControl<Button>("SignInButton") is { IsEnabled: false } signInBtn && Equals(signInBtn.Content, "Unlock"),
                "Unlock stays disabled while the vault is incomplete.");
            Require(orphanLogin.FindControl<Button>("EraseDeviceButton") is { IsEffectivelyVisible: true, IsEnabled: true },
                "Interrupted local vault still allows panic-clean local erase.");
            Require(orphan.GetVisualDescendants().OfType<TextBlock>().Any(t => (t.Text ?? "").Contains("incomplete", StringComparison.OrdinalIgnoreCase)),
                "Interrupted vault explains what happened.");
            Capture(window, captures, "compact-lock.png");
            await orphan.StopAsync();
            var mockInput = new TextBox { PlaceholderText = "Username", MaxLength = 32 };
            mockInput.Classes.Add("login");
            var mockName = new TextBox { PlaceholderText = "Display name (optional)", MaxLength = 64 };
            mockName.Classes.Add("login");
            var mockPassword = new PasswordInput("Password", AccountPassword.MaxLength, "Password", "password");
            var mockConfirm = new PasswordInput("Confirm password", AccountPassword.MaxLength, "Confirm password", "password");
            var next = new Button { Content = "Create account", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
            next.Classes.Add("primary");
            var back = new Button { Content = "Back" };
            back.Classes.Add("link");
            window.SetView(AccountHost.Page("Create account", "", mockInput, mockName, mockPassword, mockConfirm, next, back));
            await SettleAsync(window);
            Require(mockInput.Bounds.Width > 0 && mockPassword.Bounds.Width > 0 && next.Bounds.Height >= 44,
                "Compact account form has usable input and action sizes.");
            Capture(window, captures, "compact-account-form-fixture.png");
            Require(File.Exists(Path.Combine(account, "orphan.vault")), "Lock must preserve interrupted data.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            window.Width = 1120;
            window.Height = 740;
        }
    }


    private static async Task ExerciseMilestone1AccountLifecycleAsync(MainWindow window, string? captures)
    {
        string root = Path.Combine(Path.GetTempPath(), "yinwyr-m1-lifecycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var protector = new TestVaultProtector();
        using var deviceProtector = new TestDeviceProtector();
        var signInHandler = new SignInFixtureHandler { AllowSignIn = true };
        AccountAvailability.SetDebugOverride(true);
        AccountHost? host = null;
        try
        {
            // 1. First-launch Get started + existing-vault hidden username + password-only unlock + locked panic erase (offline).
            string approvingDir = Path.Combine(root, "approving", "account");
            string approvingWelcome = Path.Combine(root, "approving", "welcome.shown");
            Directory.CreateDirectory(approvingDir);
            File.WriteAllText(approvingWelcome, "1");
            string platformMarker = Path.Combine(root, "approving", "cache-marker.tmp");
            File.WriteAllText(platformMarker, "cached");

            var login = new LoginView();
            window.Width = 1120;
            window.Height = 740;
            host = new AccountHost(login, approvingDir, new Uri("https://yinwyr.test"), _ => null, true,
                deviceKeyProtector: () => deviceProtector,
                erasePlatformArtifacts: _ =>
                {
                    if (File.Exists(approvingWelcome)) File.Delete(approvingWelcome);
                    if (File.Exists(platformMarker)) File.Delete(platformMarker);
                    return Task.CompletedTask;
                },
                debugHooks: new AccountHost.DebugHooks
                {
                    OverrideProtector = _ => protector,
                    OverrideDeviceProtector = () => deviceProtector,
                    CreateWireHandler = () => new OfflineHttpHandler()
                });

            // First-launch empty state shows clean Get started copy.
            window.SetView(host);
            await SettleAsync(window);
            Require(string.Concat(login.FindControl<TextBlock>("Heading")!.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text)) == "Do you believe in security?",
                "First-launch entry uses the restored security tagline.");
            Require(!login.FindControl<Button>("CreateButton")!.IsEffectivelyVisible &&
                    !login.FindControl<Button>("LinkButton")!.IsEffectivelyVisible &&
                    login.FindControl<TextBlock>("AccessNotice")!.Text == "Account access is unavailable.",
                "First-launch entry keeps enrollment and linking held without a configured witness.");

            // Seed an approving account + password.
            const string password = "correct horse battery staple 9!";
            byte[] salt = RandomNumberGenerator.GetBytes(AccountPassword.SaltLength);
            byte[] derived = AccountPassword.DeriveKey(password, salt);
            var store = new ProtectedVault(approvingDir, protector, deviceProtector);
            byte[] accountId = RandomNumberGenerator.GetBytes(32);
            byte[] deviceId = RandomNumberGenerator.GetBytes(16);
            using (var seeded = await store.CreateAsync(enableDeviceUnlock: true))
            {
                seeded.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    byte[] zero = new byte[32];
                    using var serviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    cmd.CommandText = @"
                        INSERT INTO account_meta(id,account_id,handle,display_name,own_device_id,is_approving_device,
                            service_p256_priv,service_p256_pub,mls_sig_priv,mls_sig_pub,archive_writer_priv,archive_writer_pub,
                            wrapped_admin_priv,head_digest,hw_recovery_gen,hw_sequence,hw_deletion_floor,hw_witness_ts,
                            is_retired,is_frozen)
                        VALUES(1,$account,'nadia_secure','Nadia',$device,1,$servicePriv,$servicePub,$zero,$zero,$zero,$zero,$adminKey,$zero,1,1,0,0,0,0);
                        INSERT INTO account_enrollment(id,service_origin,credential_id,password_salt,password_iterations,
                            inbox_write_capability,is_confirmed,stay_signed_in)
                        VALUES(1,'https://yinwyr.test',X'',$salt,$iterations,$capability,1,1);
                        INSERT INTO devices(device_id,label,service_pub,mls_pub,archive_pub,added_at,is_approving,pending_removal)
                        VALUES($device,'This PC',$zero,$zero,$zero,1,1,0);";
                    cmd.Parameters.AddWithValue("$account", accountId);
                    cmd.Parameters.AddWithValue("$device", deviceId);
                    cmd.Parameters.AddWithValue("$zero", zero);
                    cmd.Parameters.AddWithValue("$servicePriv", serviceKey.ExportPkcs8PrivateKey());
                    cmd.Parameters.AddWithValue("$servicePub", serviceKey.ExportSubjectPublicKeyInfo());
                    cmd.Parameters.AddWithValue("$adminKey", RandomNumberGenerator.GetBytes(64));
                    cmd.Parameters.AddWithValue("$salt", salt);
                    cmd.Parameters.AddWithValue("$iterations", AccountPassword.KdfIterations);
                    cmd.Parameters.AddWithValue("$capability", RandomNumberGenerator.GetBytes(32));
                    cmd.ExecuteNonQuery();
                });
            }
            CryptographicOperations.ZeroMemory(derived);
            store.SetSignedOut(true);
            await host.StopAsync();
            host = null;

            // Reopen on existing local vault: username MUST be hidden by default and never leaked!
            var lockedLogin = new LoginView();
            host = new AccountHost(lockedLogin, approvingDir, new Uri("https://yinwyr.test"), _ => null, true,
                deviceKeyProtector: () => deviceProtector,
                erasePlatformArtifacts: _ =>
                {
                    if (File.Exists(approvingWelcome)) File.Delete(approvingWelcome);
                    if (File.Exists(platformMarker)) File.Delete(platformMarker);
                    return Task.CompletedTask;
                },
                debugHooks: new AccountHost.DebugHooks
                {
                    OverrideProtector = _ => protector,
                    OverrideDeviceProtector = () => deviceProtector,
                    CreateWireHandler = () => signInHandler,
                    CreateWitness = () => null
                });
            window.SetView(host);
            await SettleAsync(window);
            var userBox = lockedLogin.FindControl<TextBox>("UsernameBox")!;
            var passBox = lockedLogin.FindControl<TextBox>("PasswordBox")!;
            var heading = lockedLogin.FindControl<TextBlock>("Heading")!;
            var eraseBtn = lockedLogin.FindControl<Button>("EraseDeviceButton")!;
            Require(!userBox.IsEffectivelyVisible, "Existing local vault hides UsernameBox by default.");
            Require(!heading.IsVisible && string.IsNullOrEmpty(heading.Text), "Existing local vault hides redundant unlock heading without leaking username.");
            Require(!lockedLogin.GetVisualDescendants().OfType<TextBlock>().Any(t => (t.Text ?? "").Contains("nadia_secure", StringComparison.OrdinalIgnoreCase)),
                "Default lock screen never leaks @username.");
            Require(eraseBtn.IsEffectivelyVisible && eraseBtn.IsEnabled && Equals(eraseBtn.Content, AccountHost.EraseDeviceButtonText),
                "Locked password screen visibly exposes panic-clean Erase this device & revoke access.");
            Capture(window, captures, "m1-locked-password-hidden-user.png");

            // Unlock password-only (empty username) against saved handle, open workspace, verify rail, settings, lock, sign-out, delete account.
            bool opened = false;
            host.DebugSetHooks(new AccountHost.DebugHooks
            {
                OverrideProtector = _ => protector,
                OverrideDeviceProtector = () => deviceProtector,
                CreateWireHandler = () => signInHandler,
                CreateWitness = () => null,
                OnWorkspaceOpened = (_, _, _) => opened = true
            });
            passBox.Text = password;
            lockedLogin.FindControl<Button>("SignInButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 120 && (!opened || host.DebugShell is null); i++)
            {
                await Task.Delay(50);
                await SettleAsync(window);
            }
            Require(opened && host.DebugShell is not null && host.DebugVault is not null,
                $"Password-only unlock opens existing local vault without typing username. content={string.Join("|", host.GetVisualDescendants().OfType<TextBlock>().Where(t => !string.IsNullOrWhiteSpace(t.Text)).Select(t => t.Text))}");
            var shell = host.DebugShell!;
            shell.SetServiceAccess(true, false, signInNeeded: false);
            shell.SetConnectionState(false);
            await SettleAsync(window);

            // Desktop rail shows Sign out and hides Lock now when PIN lock is off.
            Require(!shell.GetVisualDescendants().OfType<Button>().Any(b => b.IsVisible && AutomationProperties.GetName(b) == "Lock now") &&
                    shell.GetVisualDescendants().OfType<Button>().Any(b => b.IsVisible && AutomationProperties.GetName(b) == "Sign out"),
                "Desktop rail hides Lock now when PIN is off and exposes Sign out.");

            // Settings -> Account on approving device (PIN off): Sign out, Erase this device, and Delete account.
            shell.Navigate(AppRoute.Settings);
            shell.SelectSettings(SettingsSection.Account);
            await SettleAsync(window);
            var settingsPane = shell.GetVisualDescendants().OfType<SettingsPane>().Single();
            var accountBtns = settingsPane.GetVisualDescendants().OfType<Button>().ToArray();
            Require(!accountBtns.Any(b => AutomationProperties.GetName(b) == "Lock now") &&
                    accountBtns.Any(b => AutomationProperties.GetName(b) == "Sign out") &&
                    accountBtns.Any(b => AutomationProperties.GetName(b) == AccountHost.EraseDeviceButtonText) &&
                    accountBtns.Any(b => AutomationProperties.GetName(b) == "Delete account"),
                "Approving device Account settings hides Lock app now when PIN is off and shows Sign out, Erase this device, and Delete account.");
            foreach (var dangerBtn in accountBtns.Where(b => b.Classes.Contains("danger")))
            {
                foreach (var tb in dangerBtn.GetVisualDescendants().OfType<TextBlock>())
                {
                    Require(tb.Foreground is ISolidColorBrush sb && sb.Color == Color.Parse("#FFFFFF"),
                        $"Danger button '{tb.Text}' must use white foreground, not yellow/warning text.");
                }
            }
            Capture(window, captures, "m1-settings-account-approving.png");
            UiTheme.Apply(UiTheme.Snow);
            await SettleAsync(window);
            Capture(window, captures, "m1-settings-account-approving-snow.png");
            UiTheme.Apply(UiTheme.Obsidian);
            await SettleAsync(window);

            // Delete account opens ONE minimal panic-readable confirmation (Cancel focused, Delete account danger, NO wall of warnings).
            accountBtns.Single(b => AutomationProperties.GetName(b) == "Delete account")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 60 && !host.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Delete account?"); i++)
            {
                await Task.Delay(25);
                await SettleAsync(window);
            }
            var cancelDelete = host.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Cancel"));
            var confirmDelete = host.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Delete account"));
            Require(cancelDelete.IsFocused || cancelDelete.IsKeyboardFocusWithin,
                "Delete account confirmation focuses Cancel by default for panic safety.");
            Require(confirmDelete.Classes.Contains("danger"),
                "Delete account confirm button uses danger styling.");
            Capture(window, captures, "m1-delete-account-confirm.png");

            // Cancelling Delete account leaves workspace and local vault intact.
            cancelDelete.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            Require(host.DebugVault is not null && Directory.Exists(approvingDir),
                "Cancelling Delete account preserves workspace and vault untouched.");

            // Sign out opens clean 3-choice sheet: keep local data / sign out & erase / Cancel.
            shell.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Sign out")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            Require(host.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, AccountHost.SignOutKeepDataText)) &&
                    host.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, AccountHost.SignOutAndEraseText)) &&
                    host.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Cancel")),
                "Sign out presents clear 3-choice options.");
            host.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Cancel"))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);

            // Settings -> Privacy hides Lock app now when PIN is disabled and defaults Show username on lock screen to OFF.
            shell.Navigate(AppRoute.Settings);
            shell.SelectSettings(SettingsSection.Privacy);
            await SettleAsync(window);
            settingsPane = shell.GetVisualDescendants().OfType<SettingsPane>().Single();
            Require(!settingsPane.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Lock now"),
                "Privacy settings hides Lock app now when PIN is disabled.");
            Require(settingsPane.GetVisualDescendants().OfType<ToggleSwitch>().Any(t =>
                    AutomationProperties.GetName(t) == "Show username on lock screen" && t.IsChecked == false),
                "Privacy settings offers Show username on lock screen toggle defaulting to OFF.");

            string legacyNamePath = Path.Combine(approvingDir, "lock_screen_name.txt");
            File.WriteAllText(legacyNamePath, "fixture_alias");
            var showNameToggle = settingsPane.GetVisualDescendants().OfType<ToggleSwitch>()
                .Single(t => AutomationProperties.GetName(t) == "Show username on lock screen");
            showNameToggle.IsChecked = true;
            Require(host.DebugVault!.ReadPrivacyPreferences().ShowAccountNameOnLockScreen && !File.Exists(legacyNamePath),
                "The PIN screen preference is stored in the vault and removes the legacy plaintext name.");
            settingsPane.GetVisualDescendants().OfType<ToggleSwitch>()
                .Single(t => AutomationProperties.GetName(t) == "Show username on lock screen").IsChecked = false;
            Require(!host.DebugVault!.ReadPrivacyPreferences().ShowAccountNameOnLockScreen && !File.Exists(legacyNamePath),
                "Turning off the PIN screen name leaves no plaintext file.");

            // Sign out (keep data) in Normal mode returns cleanly to hidden-username password screen.
            shell.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Sign out")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            host.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, AccountHost.SignOutKeepDataText))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 100 && host.DebugShell is not null; i++)
            {
                await Task.Delay(30);
                await SettleAsync(window);
            }
            await SettleAsync(window);
            Require(host.DebugShell is null && host.Content is LoginView,
                "Sign out (keep data) returns cleanly to the password entry screen.");
            var lockedAgain = (LoginView)host.Content!;
            Require(!lockedAgain.FindControl<TextBox>("UsernameBox")!.IsEffectivelyVisible &&
                    lockedAgain.FindControl<Button>("EraseDeviceButton")!.IsEffectivelyVisible,
                "Post-lock screen hides username and exposes panic-clean Erase this device & revoke access.");

            // Panic-clean locked erase works OFFLINE, wipes vault + welcome.shown + platform artifacts!
            signInHandler.AllowSignIn = false;
            lockedAgain.FindControl<Button>("EraseDeviceButton")!
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            host.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Erase now"))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 120 && (Directory.Exists(approvingDir) || !lockedAgain.FindControl<Button>("CreateButton")!.IsEffectivelyVisible); i++)
            {
                await Task.Delay(40);
                await SettleAsync(window);
            }
            Require(!Directory.Exists(approvingDir) || Directory.GetFileSystemEntries(approvingDir).Length == 0,
                "Locked erase completely removes local vault and all vault files even offline.");
            Require(!File.Exists(approvingWelcome), "Locked erase removes welcome.shown so app looks brand new.");
            Require(!File.Exists(platformMarker), "Locked erase invokes platform artifact wipe callback.");
            Require(lockedAgain.FindControl<Button>("CreateButton")!.IsEffectivelyVisible,
                "Locked erase returns cleanly to fresh Get started screen.");

            await host.StopAsync();
            host = null;

            // 2. PinLockView panic-clean 2-tap erase offline (vault has corrupt/unreachable key or PIN lock) + linked device Account settings.
            string linkedDir = Path.Combine(root, "linked", "account");
            string linkedWelcome = Path.Combine(root, "linked", "welcome.shown");
            string linkedPlatformMarker = Path.Combine(root, "linked", "cache.tmp");
            Directory.CreateDirectory(linkedDir);
            File.WriteAllText(linkedWelcome, "1");
            File.WriteAllText(linkedPlatformMarker, "1");
            // Seed a valid vault, then corrupt its key file OR open with PIN lock so PinLockView appears.
            var linkedStore = new ProtectedVault(linkedDir, protector, deviceProtector);
            const string pinCode = "482915";
            WorkspaceSnapshot linkedSnapshot;
            using (var seededLinked = await linkedStore.CreateAsync(enableDeviceUnlock: true))
            {
                seededLinked.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    byte[] zero = new byte[32];
                    using var serviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    cmd.CommandText = @"
                        INSERT INTO account_meta(id,account_id,handle,display_name,own_device_id,is_approving_device,
                            service_p256_priv,service_p256_pub,mls_sig_priv,mls_sig_pub,archive_writer_priv,archive_writer_pub,
                            wrapped_admin_priv,head_digest,hw_recovery_gen,hw_sequence,hw_deletion_floor,hw_witness_ts,
                            is_retired,is_frozen)
                        VALUES(1,$account,'linked_user','Linked',$device,0,$servicePriv,$servicePub,$zero,$zero,$zero,$zero,NULL,$zero,1,1,0,0,0,0);
                        INSERT INTO account_enrollment(id,service_origin,credential_id,password_salt,password_iterations,
                            inbox_write_capability,is_confirmed,stay_signed_in)
                        VALUES(1,'https://yinwyr.test',X'',$salt,$iterations,$capability,1,1);
                        INSERT INTO devices(device_id,label,service_pub,mls_pub,archive_pub,added_at,is_approving,pending_removal)
                        VALUES($approving,'Desktop',$zero,$zero,$zero,1,1,0);
                        INSERT INTO devices(device_id,label,service_pub,mls_pub,archive_pub,added_at,is_approving,pending_removal)
                        VALUES($device,'Linked Phone',$zero,$zero,$zero,2,0,0);";
                    cmd.Parameters.AddWithValue("$account", RandomNumberGenerator.GetBytes(32));
                    cmd.Parameters.AddWithValue("$approving", RandomNumberGenerator.GetBytes(16));
                    cmd.Parameters.AddWithValue("$device", RandomNumberGenerator.GetBytes(16));
                    cmd.Parameters.AddWithValue("$zero", zero);
                    cmd.Parameters.AddWithValue("$servicePriv", serviceKey.ExportPkcs8PrivateKey());
                    cmd.Parameters.AddWithValue("$servicePub", serviceKey.ExportSubjectPublicKeyInfo());
                    cmd.Parameters.AddWithValue("$salt", salt);
                    cmd.Parameters.AddWithValue("$iterations", AccountPassword.KdfIterations);
                    cmd.Parameters.AddWithValue("$capability", RandomNumberGenerator.GetBytes(32));
                    cmd.ExecuteNonQuery();
                });
                seededLinked.SetPinLock(pinCode);
                seededLinked.SetStaySignedIn(true);
                seededLinked.SaveAppearance(new AppearancePreferences(130, true, false));
                linkedSnapshot = seededLinked.BuildWorkspaceSnapshot(false, true);
            }
            // Verify PinLockView hides @username and shows inline 2-tap panic erase confirmation.
            var directPin = new PinLockView();
            Require(!directPin.GetVisualDescendants().OfType<TextBlock>().Any(t => (t.Text ?? "").Contains("linked_user", StringComparison.OrdinalIgnoreCase)),
                "PinLockView never leaks @username by default.");
            bool pinEraseFired = false;
            directPin.EraseDeviceRequested += () => pinEraseFired = true;
            window.SetView(directPin);
            await SettleAsync(window);
            directPin.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, AccountHost.EraseDeviceButtonText))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            Require(directPin.IsConfirmingErase, "PinLockView shows inline 2-tap erase confirmation.");
            Capture(window, captures, "m1-pin-locked-erase-confirm.png");
            directPin.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Erase now"))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(pinEraseFired, "PinLockView Erase now fires EraseDeviceRequested.");

            // Verify linked device Account Settings hides Delete account and offers Erase this device & revoke access instead.
            var linkedShell = new AppShellView(linkedSnapshot);
            Require(linkedSnapshot.Devices.Any(d => d.IsCurrentDevice && !d.IsApprovingDevice),
                "Linked device workspace snapshot identifies current device as non-approving.");
            window.SetView(linkedShell);
            linkedShell.SetPreviewMessagingAccess(false);
            linkedShell.SetLocalWorkspace();
            linkedShell.SetServiceAccess(true, false, signInNeeded: false);
            linkedShell.SetConnectionState(false);
            linkedShell.LoadSnapshot(linkedSnapshot);
            await SettleAsync(window);
            linkedShell.Navigate(AppRoute.Settings);
            linkedShell.SelectSettings(SettingsSection.Account);
            await SettleAsync(window);
            var linkedSettingsPane = linkedShell.GetVisualDescendants().OfType<SettingsPane>().Single();
            var linkedAccountBtns = linkedSettingsPane.GetVisualDescendants().OfType<Button>().ToArray();
            Require(!linkedAccountBtns.Any(b => AutomationProperties.GetName(b) == "Delete account") &&
                    linkedAccountBtns.Any(b => AutomationProperties.GetName(b) == AccountHost.EraseDeviceButtonText),
                "Linked device Account settings hides Delete account and shows Erase this device & revoke access.");
            Capture(window, captures, "m1-settings-account-linked.png");
            linkedShell.SelectSettings(SettingsSection.Devices);
            await SettleAsync(window);
            Require(!linkedSettingsPane.GetVisualDescendants().OfType<ToggleSwitch>().Any() &&
                !linkedSettingsPane.GetVisualDescendants().OfType<Button>().Any(b =>
                    AutomationProperties.GetName(b) is string name &&
                    (name.StartsWith("Remove ", StringComparison.Ordinal) || name.Contains("Revoke all") ||
                     name.Contains("Show details"))), "Linked devices show a read-only list.");
            Capture(window, captures, "m1-settings-linked-devices.png");

            var linkedLogin = new LoginView();
            host = new AccountHost(linkedLogin, linkedDir, new Uri("https://yinwyr.test"), _ => null, true,
                deviceKeyProtector: () => deviceProtector,
                erasePlatformArtifacts: _ =>
                {
                    if (File.Exists(linkedWelcome)) File.Delete(linkedWelcome);
                    if (File.Exists(linkedPlatformMarker)) File.Delete(linkedPlatformMarker);
                    return Task.CompletedTask;
                },
                debugHooks: new AccountHost.DebugHooks
                {
                    OverrideProtector = _ => protector,
                    OverrideDeviceProtector = () => deviceProtector,
                    CreateWireHandler = () => new OfflineHttpHandler(),
                    CreateWitness = () => null
                });
            window.SetView(host);
            for (int i = 0; i < 40 && host.Content is not PinLockView; i++)
                await SettleAsync(window);
            Require(host.Content is PinLockView, "The linked device relaunches to its PIN gate.");
            var linkedPin = (PinLockView)host.Content!;
            Require(linkedPin.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Enter PIN").FontSize == 26,
                "The PIN gate uses the saved text size before mounting the workspace.");
            linkedPin.ShowEraseConfirmation();
            Require(host.TryNavigateBack() && !linkedPin.IsConfirmingErase && ReferenceEquals(host.Content, linkedPin) &&
                    Directory.Exists(linkedDir), "Native Back dismisses only the erase confirmation.");
            Click(linkedPin.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Use password instead")));
            for (int i = 0; i < 40 && !ReferenceEquals(host.Content, linkedLogin); i++)
                await SettleAsync(window);
            Require(ReferenceEquals(host.Content, linkedLogin), "Use password returns from the PIN gate to sign-in.");
            Require(!linkedLogin.GetVisualDescendants().OfType<TextBlock>().Any(t => (t.Text ?? "").Contains("linked_user", StringComparison.OrdinalIgnoreCase)),
                "Linked device lock screen hides @username by default.");
            linkedLogin.FindControl<Button>("EraseDeviceButton")!
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            host.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Erase now"))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 120 && (Directory.Exists(linkedDir) || !linkedLogin.FindControl<Button>("CreateButton")!.IsEffectivelyVisible); i++)
            {
                await Task.Delay(40);
                await SettleAsync(window);
            }
            Require(!Directory.Exists(linkedDir) || Directory.GetFileSystemEntries(linkedDir).Length == 0,
                "Linked device locked erase wipes local vault completely offline.");
            Require(!File.Exists(linkedWelcome) && !File.Exists(linkedPlatformMarker),
                "Linked device locked erase wipes welcome.shown and platform artifacts.");
            Require(linkedLogin.FindControl<Button>("CreateButton")!.IsEffectivelyVisible,
                "Linked device locked erase returns cleanly to fresh Get started screen.");
        }
        finally
        {
            AccountAvailability.SetDebugOverride(false);
            if (host is not null) await host.StopAsync();
            if (Directory.Exists(root)) Directory.Delete(root, true);
            window.Width = 1120;
            window.Height = 740;
        }
    }


    private static async Task ExerciseAndroidFullscreenAsync(MainWindow window, string? captures)
    {
        window.Width = 390;
        window.Height = 500;
        try
        {
            UiTheme.Apply(UiTheme.Snow);
            bool applied = false, wallpaperDismissed = false;
            using var wallpaper = new WallpaperPickerView(ChatWallpaperKind.Theme, null, UiTheme.Snow,
                _ => Task.FromResult<(string FileName, byte[] Bytes)?>(null),
                _ => applied = true, () => wallpaperDismissed = true, androidLayout: true);
            window.SetView(wallpaper);
            await SettleAsync(window);
            Click(wallpaper.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == "Night pines"));
            Capture(window, captures, "android-layout-wallpaper.png");
            await CheckPageAsync(wallpaper, "Apply");
            Require(wallpaperDismissed && !applied, "Back dismisses the wallpaper preview without applying it.");

            UiTheme.Apply(UiTheme.Obsidian);
            bool created = false, groupDismissed = false;
            var friends = Enumerable.Range(1, 16).Select(i =>
                new FriendEntry($"friend-{i}", $"Friend {i}", $"friend{i}", "F", FriendTrustState.Verified, "", null,
                    HasExistingChat: false)).ToArray();
            var group = new NewGroupView(friends, (_, _) => created = true, () => groupDismissed = true,
                () => { }, androidLayout: true);
            window.SetView(group);
            await SettleAsync(window);
            Capture(window, captures, "android-layout-new-group.png");
            await CheckPageAsync(group, "Create group");
            Require(groupDismissed && !created, "Back dismisses the group form without creating a group.");

            async Task CheckPageAsync(Control page, string primaryText)
            {
                var header = page.GetVisualDescendants().OfType<AndroidPageHeader>().Single();
                var scroll = page.GetVisualDescendants().OfType<ScrollViewer>().First();
                var back = header.GetVisualDescendants().OfType<Button>()
                    .Single(button => AutomationProperties.GetName(button) == "Back");
                var primary = page.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.IsEffectivelyVisible && Equals(button.Content, primaryText));
                Require(back.Bounds is { Width: >= 48, Height: >= 48 } && primary.Bounds.Height >= 48,
                    "The Back and primary actions have full touch targets.");
                var headerBefore = header.TranslatePoint(default, page);
                var primaryBefore = primary.TranslatePoint(default, page);
                scroll.Offset = new Vector(0, 160);
                await SettleAsync(window);
                Require(scroll.Offset.Y > 0 && header.TranslatePoint(default, page) == headerBefore &&
                        primary.TranslatePoint(default, page) == primaryBefore,
                    "Scrolling keeps the Back arrow and primary action in place.");
                Click(back);
            }
        }
        finally
        {
            UiTheme.Apply(UiTheme.Obsidian);
            window.Width = 1120;
            window.Height = 740;
        }
    }

    private static async Task ExerciseChatWallpaperAsync(MainWindow window, string? captures)
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-wallpaper-ui-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
        using var bitmap = new SKBitmap(180, 320);
        bitmap.Erase(new SKColor(63, 112, 104));
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        byte[] picked = png.ToArray();
        AppShellView? shell = null;
        try
        {
            vault.EnsureConversation(new StoredConversation("chat", RandomNumberGenerator.GetBytes(32),
                RandomNumberGenerator.GetBytes(32), false, false, false, 1));
            window.Width = 1120;
            window.Height = 740;
            shell = await AppShellView.OpenLocalWorkspaceAsync(vault);
            shell.PickWallpaperPhotoAsync = _ => Task.FromResult<(string FileName, byte[] Bytes)?>(("wallpaper.png", picked.ToArray()));
            window.SetView(shell);
            shell.SelectConversation("chat");
            await SettleAsync(window);
            Require(ReferenceEquals(BackgroundImage().Source, ChatWallpaperArtwork.GetImage(ChatWallpaperKind.Theme, UiTheme.Obsidian)),
                "A new workspace uses the Obsidian default wallpaper on the chat timeline.");
            Capture(window, captures, "wallpaper-chat-obsidian.png");

            await OpenChoicesAsync();
            CheckWallpaperTiles();
            Capture(window, captures, "wallpaper-picker-obsidian.png");
            Click(FindButton("Night pines"));
            Click(FindButton("Cancel"));
            Require(vault.ReadChatWallpaper().Kind == ChatWallpaperKind.Theme, "Cancel leaves the default in place.");

            await OpenChoicesAsync();
            Click(FindButton("Add wallpaper photo"));
            for (int attempt = 0; attempt < 40 && !FindButton("Apply").IsEnabled; attempt++) await SettleAsync(window);
            Require(FindButton("Apply").IsEnabled, "Import prepares a local photo before enabling Apply.");
            Click(FindButton("Apply"));
            for (int attempt = 0; attempt < 40 && vault.ReadChatWallpaper().Kind != ChatWallpaperKind.Custom; attempt++)
                await SettleAsync(window);
            Require(await shell.CloseLocalWorkspaceAsync(), "Closing the workspace finishes the wallpaper write.");

            vault.SaveAppearance(new AppearancePreferences(100, true, true, UiTheme.Snow));
            window.Width = 390;
            window.Height = 740;
            shell = await AppShellView.OpenLocalWorkspaceAsync(vault);
            shell.PickWallpaperPhotoAsync = _ => Task.FromResult<(string FileName, byte[] Bytes)?>(null);
            window.SetView(shell);
            shell.SelectConversation("chat");
            await SettleAsync(window);
            Require(BackgroundImage() is { Source: Bitmap custom, Stretch: Stretch.UniformToFill } &&
                    custom.PixelSize.Height > custom.PixelSize.Width, "The saved custom portrait fills the chat after reopening.");
            Capture(window, captures, "wallpaper-custom-chat-snow.png");
            await OpenChoicesAsync();
            CheckWallpaperTiles();
            Capture(window, captures, "wallpaper-picker-snow.png");
            Click(FindButton("No wallpaper"));
            Click(FindButton("Apply"));
            for (int attempt = 0; attempt < 40 && vault.ReadChatWallpaper().Kind != ChatWallpaperKind.Plain; attempt++)
                await SettleAsync(window);
            shell.Navigate(AppRoute.Messages);
            shell.SelectConversation("chat");
            await SettleAsync(window);
            Require(BackgroundImage().Source is null && vault.ReadChatWallpaper().Image is null,
                "No wallpaper removes the active image from both the view and the vault.");
            await OpenChoicesAsync();
            Click(FindButton("Default"));
            Click(FindButton("Apply"));
            for (int attempt = 0; attempt < 40 && vault.ReadChatWallpaper().Kind != ChatWallpaperKind.Theme; attempt++)
                await SettleAsync(window);
            shell.Navigate(AppRoute.Messages);
            shell.SelectConversation("chat");
            await SettleAsync(window);
            Require(ReferenceEquals(BackgroundImage().Source, ChatWallpaperArtwork.GetImage(ChatWallpaperKind.Snowfield, UiTheme.Snow)),
                "The theme default uses Snowfield in the Snow theme.");
            Capture(window, captures, "wallpaper-chat-snow.png");
            var editChat = shell.ShowConversationWallpaperPickerAsync("chat");
            await SettleAsync(window);
            Capture(window, captures, "wallpaper-override-snow.png");
            Click(FindButton("No wallpaper"));
            Click(FindButton("Apply"));
            await editChat;
            for (int attempt = 0; attempt < 40 && BackgroundImage().Source is not null; attempt++)
                await SettleAsync(window);
            Require(BackgroundImage().Source is null && vault.ReadChatWallpaper().Kind == ChatWallpaperKind.Theme,
                "A chat can turn off its wallpaper while the global default stays active.");
            editChat = shell.ShowConversationWallpaperPickerAsync("chat");
            await SettleAsync(window);
            Click(FindButton("Default"));
            Click(FindButton("Apply"));
            await editChat;
            Require(vault.ReadChatWallpaperOverride("chat") is null, "A chat can return to the global wallpaper.");

            Button FindButton(string name) => shell.GetVisualDescendants().OfType<Button>().Single(button =>
                button.IsEffectivelyVisible && (AutomationProperties.GetName(button) == name || Equals(button.Content, name)));
            void CheckWallpaperTiles()
            {
                var defaultTile = FindButton("Default");
                var noWallpaper = FindButton("No wallpaper");
                Require(Math.Abs(defaultTile.Bounds.Width - noWallpaper.Bounds.Width) < 1 &&
                        Math.Abs(defaultTile.Bounds.Height - noWallpaper.Bounds.Height) < 1,
                    "No wallpaper occupies the same full tile as Default.");
                foreach (var tile in new[] { defaultTile, noWallpaper })
                {
                    var label = tile.GetVisualDescendants().OfType<TextBlock>().Single();
                    Require(tile.Content is Border { Background: ISolidColorBrush background } &&
                            label.Foreground is ISolidColorBrush foreground &&
                            Math.Abs(background.Color.R - foreground.Color.R) > 100,
                        "Wallpaper tile captions remain readable in both themes and selection states.");
                }
            }
            Image BackgroundImage() => shell.GetVisualDescendants().OfType<Image>().Single(view => view.Name == "ChatWallpaper");
            async Task OpenChoicesAsync()
            {
                shell.Navigate(AppRoute.Settings);
                shell.SelectSettings(SettingsSection.Appearance);
                await SettleAsync(window);
                Click(FindButton("Chat wallpaper"));
                await SettleAsync(window);
            }
        }
        finally
        {
            if (shell is not null) await shell.CloseLocalWorkspaceAsync();
            vault.Dispose();
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(recursive: true);
            UiTheme.Apply(UiTheme.Obsidian);
            window.Width = 1120;
            window.Height = 740;
        }
    }

    private static async Task ExerciseObservedUiPolishAsync(MainWindow window, string? captures)
    {
        UiTheme.Apply(UiTheme.Obsidian);
        window.Width = 440;
        window.Height = 720;
        var shell = new AppShellView();
        shell.LoadSnapshot(WorkspaceSnapshot.Empty with
        {
            Friends = [new FriendEntry("friend", "Nadia", "nadia", "N", FriendTrustState.PendingVerification,
                "1234", null, HasExistingChat: false)]
        });
        shell.SetServiceAccess(available: true, authenticated: true);
        window.SetView(shell);
        await SettleAsync(window);
        Button? ButtonIn(Control root, string label) => root.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => button.IsEffectivelyVisible && Equals(button.Content, label));

        shell.ShowNewGroupSheet();
        await SettleAsync(window);
        Require(ButtonIn(shell, "Go to Friends") is { IsEnabled: true } && ButtonIn(shell, "Create group") is null,
            "The empty group picker offers a route to verification without offering group creation.");
        Require(TopLevel.GetTopLevel(shell)?.FocusManager?.GetFocusedElement() is Control focused &&
                focused.GetVisualAncestors().Any(ancestor => ancestor is NewGroupView),
            "The group picker moves keyboard focus into the modal.");
        Capture(window, captures, "group-no-verified-friends.png");
        Click(ButtonIn(shell, "Go to Friends")!);
        await SettleAsync(window);
        Require(shell.CurrentRoute == AppRoute.Friends && ButtonIn(shell, "Go to Friends") is null,
            "The group picker closes and opens Friends.");
        shell.SelectFriend("friend");
        await SettleAsync(window);
        Require(shell.GetVisualDescendants().OfType<Button>().Any(button => button.IsEffectivelyVisible &&
                    AutomationProperties.GetName(button) == "Compare safety codes"),
            "An unverified friend offers the existing safety code comparison.");
        shell.Navigate(AppRoute.Messages);

        Task<bool> preview = shell.ReviewAttachmentTextAsync("Notes.txt", "A one-page file."u8.ToArray(),
            CancellationToken.None, canSaveCopy: true);
        await SettleAsync(window);
        var close = ButtonIn(shell, "Close");
        var save = ButtonIn(shell, "Save a copy");
        Require(close is not null && save is not null && close.Bounds.Top == save.Bounds.Top &&
                ButtonIn(shell, "Previous") is null && ButtonIn(shell, "Next") is null,
            "A single-page received file shows the aligned Close and Save a copy actions without navigation.");
        Capture(window, captures, "file-preview-one-page.png");
        Click(save!);
        Require(await preview.WaitAsync(TimeSpan.FromSeconds(2)), "Save a copy returns the export intent after closing the preview.");

        byte[] longText = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("A longer draft.\n", 350)));
        preview = shell.ReviewAttachmentTextAsync("Text preview", longText, CancellationToken.None);
        await SettleAsync(window);
        Require(ButtonIn(shell, "Next") is { IsEnabled: true } && ButtonIn(shell, "Previous") is null &&
                ButtonIn(shell, "Save a copy") is null, "A draft can be paged without offering export.");
        Click(ButtonIn(shell, "Next")!);
        await SettleAsync(window);
        Require(ButtonIn(shell, "Previous") is { IsEnabled: true } && ButtonIn(shell, "Next") is null,
            "The last page offers only backward navigation.");
        Click(ButtonIn(shell, "Close")!);
        Require(!await preview.WaitAsync(TimeSpan.FromSeconds(2)), "Close dismisses the preview without offering an export intent.");
        UiTheme.Apply(UiTheme.Snow);
        preview = shell.ReviewAttachmentTextAsync("Notes.txt", "A one-page file."u8.ToArray(),
            CancellationToken.None, canSaveCopy: true);
        await SettleAsync(window);
        Capture(window, captures, "file-preview-one-page-snow.png");
        Click(ButtonIn(shell, "Close")!);
        await preview.WaitAsync(TimeSpan.FromSeconds(2));

        var settings = new SettingsPane();
        var snapshot = new WorkspaceSnapshot("nadia", "Nadia", true, false, [], [],
            [new DeviceEntry("owner", "Laptop", true, true, "Today", "Today")]);
        window.SetView(settings);
        foreach (string theme in new[] { UiTheme.Obsidian, UiTheme.Snow })
        {
            UiTheme.Apply(theme);
            string label = theme == UiTheme.Obsidian ? "obsidian" : "snow";
            settings.ShowSection(SettingsSection.Account, snapshot, true, 1, true, true, theme);
            await SettleAsync(window);
            Require(settings.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Closes your account and removes data on this device.") &&
                    settings.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Removes chats and files from this device. Your account stays."),
                "Account settings distinguish device erase and account deletion before either button is pressed.");
            Capture(window, captures, $"account-action-scope-{label}.png");

            settings.ShowSection(SettingsSection.Storage, snapshot, true, 1, true, true, theme);
            settings.SetStorageUsage(new LocalStorageUsage(65536, 0, 0, 1));
            await SettleAsync(window);
            Require(ButtonIn(settings, "Clear cached downloads") is null &&
                    settings.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "0 files"),
                "An empty attachment cache shows zero files and no clear action.");
            Capture(window, captures, $"storage-empty-{label}.png");
            settings.SetStorageUsage(new LocalStorageUsage(65536, 2, 16384, 2));
            await SettleAsync(window);
            Require(ButtonIn(settings, "Clear cached downloads") is { IsEnabled: true } &&
                    settings.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "2 files · 16.0 KB"),
                "A populated attachment cache shows its size and the clear action.");
            Capture(window, captures, $"storage-populated-{label}.png");
        }
        UiTheme.Apply(UiTheme.Obsidian);
        window.Width = 1120;
        window.Height = 740;
        var previewShell = PreviewWorkspace.Create();
        window.SetView(previewShell);
        previewShell.SelectConversation("mira");
        await SettleAsync(window);
        var pane = previewShell.DebugChatPane;
        var chat = previewShell.CurrentSnapshot.Conversations.First(c => c.Id == "mira");
        var own = chat.Messages.First(m => m.IsOwn && !m.IsWithdrawn && !m.IsPendingSend);
        Require(pane.BeginMessageEdit(chat, own, "Edited but not saved", new MessageRevision(1, "fixture")),
            "The preview chat has an editable message.");
        pane.ToggleSearch();
        await SettleAsync(window);
        bool SearchVisible() => pane.GetVisualDescendants().OfType<TextBox>().Any(box =>
            box.IsEffectivelyVisible && AutomationProperties.GetName(box) == "Search in conversation");
        Require(SearchVisible() && previewShell.TryBack() && !SearchVisible() && pane.IsEditingMessage,
            "The first Back closes search and preserves the edit.");
        Require(previewShell.TryBack() && !pane.IsEditingMessage, "The next Back cancels the edit.");
    }

    // Windows can't delete the vault file while it is open.
    private static async Task ExerciseOpenWorkspaceEraseAsync(MainWindow window)
    {
        string root = Path.Combine(Path.GetTempPath(), "yinwyr-open-erase-" + Guid.NewGuid().ToString("N"));
        string accountDir = Path.Combine(root, "account");
        Directory.CreateDirectory(accountDir);
        using var protector = new TestVaultProtector();
        using var deviceProtector = new TestDeviceProtector();
        AccountAvailability.SetDebugOverride(true);
        AccountHost? host = null;
        try
        {
            var store = new ProtectedVault(accountDir, protector, deviceProtector);
            using (var seeded = await store.CreateAsync(enableDeviceUnlock: true))
            {
                seeded.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    byte[] zero = new byte[32];
                    using var serviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    cmd.CommandText = @"
                        INSERT INTO account_meta(id,account_id,handle,display_name,own_device_id,is_approving_device,
                            service_p256_priv,service_p256_pub,mls_sig_priv,mls_sig_pub,archive_writer_priv,archive_writer_pub,
                            wrapped_admin_priv,head_digest,hw_recovery_gen,hw_sequence,hw_deletion_floor,hw_witness_ts,
                            is_retired,is_frozen)
                        VALUES(1,$account,'nadia_secure','Nadia',$device,0,$servicePriv,$servicePub,$zero,$zero,$zero,$zero,NULL,$zero,1,1,0,0,0,0);
                        INSERT INTO account_enrollment(id,service_origin,credential_id,password_salt,password_iterations,
                            inbox_write_capability,is_confirmed,stay_signed_in)
                        VALUES(1,'https://yinwyr.test',X'',$salt,$iterations,$capability,1,1);";
                    cmd.Parameters.AddWithValue("$account", RandomNumberGenerator.GetBytes(32));
                    cmd.Parameters.AddWithValue("$device", RandomNumberGenerator.GetBytes(16));
                    cmd.Parameters.AddWithValue("$zero", zero);
                    cmd.Parameters.AddWithValue("$servicePriv", serviceKey.ExportPkcs8PrivateKey());
                    cmd.Parameters.AddWithValue("$servicePub", serviceKey.ExportSubjectPublicKeyInfo());
                    cmd.Parameters.AddWithValue("$salt", RandomNumberGenerator.GetBytes(AccountPassword.SaltLength));
                    cmd.Parameters.AddWithValue("$iterations", AccountPassword.KdfIterations);
                    cmd.Parameters.AddWithValue("$capability", RandomNumberGenerator.GetBytes(32));
                    cmd.ExecuteNonQuery();
                });
            }
            store.SetSignedOut(true);

            var login = new LoginView();
            host = new AccountHost(login, accountDir, new Uri("https://yinwyr.test"), _ => null, true,
                deviceKeyProtector: () => deviceProtector,
                debugHooks: new AccountHost.DebugHooks
                {
                    OverrideProtector = _ => protector,
                    OverrideDeviceProtector = () => deviceProtector,
                    CreateWireHandler = () => new SignInFixtureHandler(),
                    CreateWitness = () => null
                });
            window.SetView(host);
            await SettleAsync(window);
            login.FindControl<TextBox>("PasswordBox")!.Text = "correct horse battery staple 9!";
            login.FindControl<Button>("SignInButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 120 && host.DebugShell is null; i++)
            {
                await Task.Delay(50);
                await SettleAsync(window);
            }
            Require(host.DebugVault is not null, "The workspace opens before it is erased.");
            EncryptedVault open = host.DebugVault!;

            host.RequestSignOutAndEraseDeviceAsync();
            for (int i = 0; i < 150 && (Directory.Exists(accountDir) || host.Content is not LoginView); i++)
            {
                await Task.Delay(40);
                await SettleAsync(window);
            }
            Require(!Directory.Exists(accountDir) && host.Content is LoginView, "Erasing an open workspace removes the local vault.");
            bool closed = false;
            try { _ = open.HasAccount(); }
            catch (ObjectDisposedException) { closed = true; }
            Require(closed, "Erasing an open workspace closes the vault.");
            Require((login.FindControl<TextBlock>("AccessNotice")!.Text ?? "").Contains("didn't confirm", StringComparison.Ordinal),
                "An erase that the service didn't confirm says so.");
        }
        finally
        {
            AccountAvailability.SetDebugOverride(false);
            if (host is not null) await host.StopAsync();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void ExerciseContactPictureBounds()
    {
        static byte[] Picture(int edge)
        {
            using var bitmap = new SKBitmap(edge, edge);
            bitmap.Erase(SKColors.DarkSlateGray);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }
        var cache = new PeerAvatarCache();
        byte[] usual = Picture(512), oversized = Picture(1200);
        Require(oversized.Length <= EncryptedVault.MaxSyncedAvatarBytes, "The oversized picture fits the synced byte limit.");
        Require(cache.Put("usual", 1, usual) is not null, "A contact's picture shows at the size this app sends.");
        Require(cache.Put("oversized", 1, oversized) is null, "A contact's picture larger than any this app sends is not decoded.");
        cache.Clear();
    }

    private sealed class SignInFixtureHandler : System.Net.Http.HttpMessageHandler
    {
        public bool AllowSignIn { get; set; } = true;
        public bool AllowDeviceRenewal { get; set; }
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!AllowSignIn || request.RequestUri is null)
                return Task.FromException<System.Net.Http.HttpResponseMessage>(new System.Net.Http.HttpRequestException("Offline test fixture."));
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            byte[] body;
            if (request.RequestUri.AbsolutePath == "/v1/auth/start")
            {
                using var w = new Yinwyr.Core.Encoding.CborCanonicalWriter();
                w.WriteMapHeader(3);
                w.WriteInt(1); w.WriteText(Guid.NewGuid().ToString("D"));
                w.WriteInt(2); w.WriteBytes(RandomNumberGenerator.GetBytes(32));
                w.WriteInt(3); w.WriteInt(now + 60);
                body = w.ToArray();
            }
            else if (request.RequestUri.AbsolutePath == "/v1/auth/finish" ||
                     (AllowDeviceRenewal && request.RequestUri.AbsolutePath == "/v1/auth/device"))
            {
                using var w = new Yinwyr.Core.Encoding.CborCanonicalWriter();
                w.WriteMapHeader(3);
                w.WriteInt(1); w.WriteText(new string('a', 64));
                w.WriteInt(2); w.WriteText("linked");
                w.WriteInt(3); w.WriteInt(now + 600);
                body = w.ToArray();
            }
            else
            {
                return Task.FromException<System.Net.Http.HttpResponseMessage>(new System.Net.Http.HttpRequestException("Offline endpoint in test fixture."));
            }
            var resp = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.ByteArrayContent(body)
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/cbor");
            return Task.FromResult(resp);
        }
    }

    private sealed class CallMediaFixture(DirectCallSession call) : ICallMedia
    {
        public DirectCallSession Call => call;
        public CallConnectionState State => CallConnectionState.Connected;
        public bool IsMuted => false;
        public bool IsDeafened => false;
        public bool CanUseVideo => false;
        public bool CanUseScreenShare => false;
        public CallVideoSourceKind? ActiveLocalVideoKind => null;
        public CallTrackKind? ActiveRemoteVideoKind => null;
        public event Action<CallConnectionState>? StateChanged { add { } remove { } }
        public event Action<string>? Failed { add { } remove { } }
        public event Action? VideoStateChanged { add { } remove { } }
        public event Action<CallVideoFrame>? VideoFrame { add { } remove { } }
        public event Action<string>? VideoFailed { add { } remove { } }
        public int DebugTransmitFrames => 0;
        public int DebugReceiveFrames => 0;
        public int DebugDecryptFailures => 0;
        public int Stops { get; private set; }
        public int HangUps { get; private set; }
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public void SetMuted(bool muted) { }
        public void SetDeafened(bool deafened) { }
        public Task SetVideoSourceAsync(CallVideoSourceKind? source, CancellationToken ct) => Task.CompletedTask;

        public Task StopAsync()
        {
            Stops++;
            return Task.CompletedTask;
        }

        public Task<bool> HangUpAsync()
        {
            HangUps++;
            return Task.FromResult(true);
        }

        public ValueTask DisposeAsync()
        {
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private static ConversationEntry MakeChat(string id, string name, IReadOnlyList<MessageEntry> messages) =>
        new(id, name, id, name[..1], messages.LastOrDefault()?.Body ?? "", "12:30", 0,
            false, false, false, FriendTrustState.Verified, null, messages);

    private sealed class AlertRecorder : INotificationPresenter
    {
        public List<string> Chats { get; } = [];
        public Action<string>? Reply { get; private set; }
        public string? Sender { get; private set; }
        public string? Preview { get; private set; }
        public int Count { get; private set; }
        public void ShowMessage(string chatId, string? sender, int count, string? preview, bool playSound, Action open, Action<string>? reply = null)
        {
            Chats.Add(chatId);
            Reply = reply;
            Sender = sender;
            Preview = preview;
            Count = count;
        }
        public void ShowCall(string chatId, string? caller, bool playSound, Action open, Action? answer = null, Action? decline = null, string? callToken = null) { }
        public void ClearCall() { }
        public void ClearAll() { }
        public void SetContentHidden(bool hidden) { }
    }

    private sealed class SignupConflictHandler : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Conflict)
            {
                Content = new System.Net.Http.StringContent("{\"error\":\"handle_on_hold\"}")
            });
    }

    private sealed class OfflineHttpHandler : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<System.Net.Http.HttpResponseMessage>(
                new System.Net.Http.HttpRequestException("Offline host fixture."));
    }
    private static async Task ExerciseAdministratorVerificationAsync()
    {
        using var device = new TestDeviceProtector();
        byte[] seed = RandomNumberGenerator.GetBytes(32);
        byte[] context = "administrator test"u8.ToArray();
        int approvals = 0;
        bool allowApproval = false;
        Task VerifyAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            approvals++;
            if (!allowApproval) throw new OperationCanceledException();
            return Task.CompletedTask;
        }

        var action = new VerifiedAdministratorProtector(device, VerifyAsync);
        byte[] wrapped = await action.WrapAsync(seed, context, default);
        Require(approvals == 0, "Account creation does not ask to unwrap an existing key.");
        bool refused = false;
        try
        {
            await action.UnwrapAsync(wrapped, context, default);
        }
        catch (OperationCanceledException) { refused = true; }
        Require(refused && approvals == 1 && device.UnwrapCount == 0,
            "A dismissed prompt never opens the administrator key.");

        allowApproval = true;
        byte[] first = await action.UnwrapAsync(wrapped, context, default);
        byte[] second = await action.UnwrapAsync(wrapped, context, default);
        Require(first.AsSpan().SequenceEqual(seed) && second.AsSpan().SequenceEqual(seed) && approvals == 2,
            "Admission and welcome can use one confirmation.");
        var nextAction = new VerifiedAdministratorProtector(device, VerifyAsync);
        byte[] third = await nextAction.UnwrapAsync(wrapped, context, default);
        Require(approvals == 3, "A separate administrator action needs its own confirmation.");
        using var interrupted = new CancellationTokenSource();
        var interruptedAction = new VerifiedAdministratorProtector(device, _ =>
        {
            interrupted.Cancel();
            return Task.CompletedTask;
        });
        refused = false;
        try { await interruptedAction.UnwrapAsync(wrapped, context, interrupted.Token); }
        catch (OperationCanceledException) { refused = true; }
        Require(refused && device.UnwrapCount == 3, "A cancelled action never opens the administrator key.");
        foreach (byte[] secret in new[] { seed, first, second, third })
            CryptographicOperations.ZeroMemory(secret);
    }

    private sealed class TestDeviceProtector : IVaultKeyProtector, IDisposable
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public int UnwrapCount { get; private set; }

        public PlatformQualificationReport ProbeQualification() =>
            new(KeyProtectionKind.DeviceLocalKey, false, false, "Product test fixture device key",
                IsDeviceLocalProtectionQualified: true);

        public Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            byte[] envelope = new byte[60];
            RandomNumberGenerator.Fill(envelope.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(envelope.AsSpan(0, 12), secretKey, envelope.AsSpan(12, 32), envelope.AsSpan(44, 16), purposeContext);
            return Task.FromResult(envelope);
        }

        public Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            UnwrapCount++;
            byte[] secret = new byte[32];
            try
            {
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(wrappedBlob.AsSpan(0, 12), wrappedBlob.AsSpan(12, 32), wrappedBlob.AsSpan(44, 16), secret, purposeContext);
                return Task.FromResult(secret);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(secret);
                throw;
            }
        }

        public void Dispose() => CryptographicOperations.ZeroMemory(key);
    }
    private sealed class TestVaultProtector(bool qualified = true) : IVaultKeyProtector, IDisposable
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);

        public PlatformQualificationReport ProbeQualification() =>
            new(KeyProtectionKind.ExternalSecret, false, false, "Product test fixture",
                IsExternalSecretProtectionQualified: qualified);

        public Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            byte[] envelope = new byte[60];
            RandomNumberGenerator.Fill(envelope.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(envelope.AsSpan(0, 12), secretKey, envelope.AsSpan(12, 32), envelope.AsSpan(44, 16), purposeContext);
            return Task.FromResult(envelope);
        }

        public Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            byte[] secret = new byte[32];
            try
            {
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(wrappedBlob.AsSpan(0, 12), wrappedBlob.AsSpan(12, 32), wrappedBlob.AsSpan(44, 16), secret, purposeContext);
                return Task.FromResult(secret);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(secret);
                throw;
            }
        }

        public void Dispose() => CryptographicOperations.ZeroMemory(key);
    }

    private static async Task SettleAsync(Window window)
    {
        window.UpdateLayout();
        await Task.Delay(100);
        window.UpdateLayout();
    }

    private static void Capture(MainWindow window, string? directory, string file)
    {
        if (window.Content is Control root) CaptureControl(root, directory, file);
    }

    private static void CaptureWindow(Window window, string? directory, string file)
    {
        if (directory is null) return;
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, file), RenderAtRest(window));
    }

    private static void CaptureControl(Control root, string? directory, string file)
    {
        if (directory is null) return;
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, file), RenderAtRest(root));
    }

    // Two runs should give the same pictures, so wait for motion to end. Endless motion is cut off after half a second.
    private static byte[] RenderAtRest(Visual root)
    {
        byte[] Render()
        {
            using var bitmap = new RenderTargetBitmap(new PixelSize((int)root.Bounds.Width, (int)root.Bounds.Height));
            bitmap.Render(root);
            using var png = new MemoryStream();
            bitmap.Save(png, new PngBitmapEncoderOptions());
            return png.ToArray();
        }
        byte[] picture = Render();
        for (int i = 0; i < 12; i++)
        {
            var pause = new DispatcherFrame();
            DispatcherTimer.RunOnce(() => pause.Continue = false, TimeSpan.FromMilliseconds(40));
            Dispatcher.UIThread.PushFrame(pause);
            byte[] next = Render();
            if (picture.AsSpan().SequenceEqual(next)) break;
            picture = next;
        }
        return picture;
    }

    // Avatar colours and row order follow the account ID, so fixtures use the same IDs every run.
    private static byte[] FixtureId(string name) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name));

    private static void TouchPress(Control control, Window window, IPointer pointer, Point point, ulong timestamp = 1) =>
        control.RaiseEvent(new PointerPressedEventArgs(control, pointer, window, point, timestamp,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));

    private static void TouchMove(Control control, Window window, IPointer pointer, Point point, ulong timestamp = 2) =>
        control.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, control, pointer, window, point, timestamp,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));

    private static void TouchRelease(Control control, Window window, IPointer pointer, Point point, ulong timestamp = 3) =>
        control.RaiseEvent(new PointerReleasedEventArgs(control, pointer, window, point, timestamp,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));

    private sealed class FixtureVideoHost : IVideoPlaybackHost
    {
        public List<FixtureVideoSession> Sessions { get; } = [];
        public MediaLibraryThumbnail? ReadPoster(byte[] bytes) => new(64, 36, new byte[64 * 36 * 4]);
        public IVideoPlaybackSession Open(byte[] bytes, string fileName, CancellationToken ct)
        {
            var session = new FixtureVideoSession();
            Sessions.Add(session);
            return session;
        }
    }

    private sealed class FixtureVideoSession : IVideoPlaybackSession
    {
        public Control View { get; } = new Border { Background = Brushes.Black };
        public bool IsReady => true;
        public string? Error => null;
        public int VideoWidth => 640;
        public int VideoHeight => 360;
        public TimeSpan Position { get; private set; }
        public TimeSpan Duration => TimeSpan.FromSeconds(30);
        public bool IsPlaying { get; private set; }
        public bool Disposed { get; private set; }
        public event Action? StateChanged;
        public event Action? ToggleRequested { add { } remove { } }
        public Task PlayAsync()
        {
            IsPlaying = true;
            StateChanged?.Invoke();
            return Task.CompletedTask;
        }
        public void Pause()
        {
            IsPlaying = false;
            StateChanged?.Invoke();
        }
        public Task SeekAsync(TimeSpan position)
        {
            Position = position;
            StateChanged?.Invoke();
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            IsPlaying = false;
            return ValueTask.CompletedTask;
        }
    }
    private sealed class FixtureMediaLibrary(bool withAlbums = false, bool limited = false) : IMediaLibrary
    {
        private static readonly MediaLibraryItem Beach = new("image:1", "Beach.png", "image/png", 2048, 0, false, "content://test/1");
        private static readonly MediaLibraryItem Clip = new("video:2", "Clip.mp4", "video/mp4", 8192, 42000, true, "content://test/2");
        private static readonly MediaLibraryItem Sunset = new("image:3", "Sunset.png", "image/png", 3072, 0, false, "content://test/3");
        private static readonly MediaLibraryItem Screenshot = new("image:4", "Screenshot.png", "image/png", 1024, 0, false, "content://test/4");

        public bool IsLimitedAccess => limited;
        public Task<bool> EnsureAccessAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> RequestMoreAccessAsync(CancellationToken ct = default) => Task.FromResult(false);

        public Task<IReadOnlyList<MediaLibraryAlbum>> ListAlbumsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MediaLibraryAlbum>>(withAlbums
                ? [new(null, "Recents", 3), new("10", "Camera", 2), new("20", "Screenshots", 1)]
                : [new(null, "Recents", 2)]);

        public Task<IReadOnlyList<MediaLibraryItem>> ListAsync(int offset, int limit, string? albumId, CancellationToken ct = default)
        {
            IReadOnlyList<MediaLibraryItem> items = albumId switch
            {
                "10" => [Beach, Sunset],
                "20" => [Screenshot],
                _ => withAlbums ? [Sunset, Beach, Clip] : [Beach, Clip]
            };
            return Task.FromResult<IReadOnlyList<MediaLibraryItem>>(items.Skip(offset).Take(limit).ToArray());
        }

        public Task<MediaLibraryThumbnail?> LoadThumbnailAsync(MediaLibraryItem item, int maxEdge, CancellationToken ct = default) =>
            Task.FromResult<MediaLibraryThumbnail?>(new MediaLibraryThumbnail(2, 2, Enumerable.Repeat((byte)255, 16).ToArray()));
    }

    private static async Task ExerciseProfileOverlayDismissGuardAsync(MainWindow window)
    {
        window.Width = 1120;
        window.Height = 740;
        var shell = PreviewWorkspace.Create();
        window.SetView(shell);
        await SettleAsync(window);
        bool allowDismiss = false;
        var overlay = shell.ShowProfileOverlayAsync<bool>((onDone, onDismiss) =>
            new StackPanel { Children = { new TextBlock { Text = "Profile editor fixture" } } },
            canDismiss: () => allowDismiss);
        await SettleAsync(window);
        Require(!overlay.IsCompleted, "The profile overlay stays open while it is shown.");
        Require(shell.TryBack(), "Back is consumed by the open profile overlay.");
        await SettleAsync(window);
        Require(!overlay.IsCompleted, "Back cannot dismiss a profile overlay whose guard refuses dismissal.");
        allowDismiss = true;
        shell.TryBack();
        Require(!await overlay, "Back dismisses the overlay once its guard allows it.");
    }

    private static async Task ExerciseEditProfileSaveStateAsync(MainWindow window)
    {
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        EditProfileView.ProfileEditResult? captured = null;
        int closeCalls = 0;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new EditProfileView(
            "sample", "sample-account", "Sample Name",
            new LocalProfile("Saved Alias", null, ProfileVisibility.ContactsOnly),
            isOnline: false,
            pickPhotoAsync: () => Task.FromResult<(string, byte[])?>(null),
            cropPhotoAsync: bytes => Task.FromResult<byte[]?>(bytes),
            saveAsync: edit => { captured = edit; return pending.Task; },
            closeRequested: saved =>
            {
                if (!saved) return;
                closeCalls++;
                closed.TrySetResult();
            },
            canChangeUsername: false);
        window.Width = 1120;
        window.Height = 740;
        window.SetView(view);
        await SettleAsync(window);
        Button Save() => view.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Save profile");
        TextBox Name() => view.GetVisualDescendants().OfType<TextBox>()
            .Single(t => AutomationProperties.GetName(t) == "Display name");
        Require(!view.IsBusy && Equals(Save().Content, "Save") && Save().IsEnabled, "Profile Save starts idle.");
        Name().Text = "My Local Alias";
        Save().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(view.IsBusy && !Save().IsEnabled && !Name().IsEnabled && Equals(Save().Content, "Saving…"),
            "While the local write runs, Save is disabled and reports that it is saving.");
        Require(closeCalls == 0 && captured is { DisplayName: "My Local Alias", Visibility: ProfileVisibility.ContactsOnly },
            "The editor stays open until the local write finishes and submits the edited fields.");
        pending.SetResult(null);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Require(closeCalls == 1 && !view.IsBusy && Save().IsEnabled && Equals(Save().Content, "Save"),
            "After the local write succeeds, the editor closes once and Save returns to idle.");

        var failing = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int failedCloseCalls = 0;
        var errorView = new EditProfileView(
            "sample", "sample-account", "Sample Name",
            new LocalProfile(null, null, ProfileVisibility.Everyone),
            isOnline: false,
            pickPhotoAsync: () => Task.FromResult<(string, byte[])?>(null),
            cropPhotoAsync: bytes => Task.FromResult<byte[]?>(bytes),
            saveAsync: _ => failing.Task,
            closeRequested: _ => failedCloseCalls++,
            canChangeUsername: false);
        window.SetView(errorView);
        await SettleAsync(window);
        Button ErrorSave() => errorView.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Save profile");
        ErrorSave().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        failing.SetResult("Choose a display name with 1 to 64 characters.");
        for (int i = 0; i < 40 && !errorView.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                 t.IsEffectivelyVisible && t.Text == "Choose a display name with 1 to 64 characters."); i++)
        {
            await Task.Delay(25);
            await SettleAsync(window);
        }
        var errorText = errorView.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.IsEffectivelyVisible && t.Text == "Choose a display name with 1 to 64 characters.");
        Require(failedCloseCalls == 0 && ErrorSave().IsEnabled && Equals(ErrorSave().Content, "Save") &&
                AutomationProperties.GetLiveSetting(errorText) == AutomationLiveSetting.Assertive,
            "A failed local save keeps the editor open, restores Save, and exposes the error as a live status.");
    }

    private static async Task ExerciseQrProfileAndAuditAsync(MainWindow window, string? captures)
    {
        window.Width = 1120;
        window.Height = 740;

        // 1. QrCodeView renders real ISO/IEC 18004 matrix from QrCodeCodec.Encode.
        var qrPayload = QrCodeCodec.Encode("YWQR1:demo-device-link-token");
        var qrView = new QrCodeView { Payload = "YWQR1:demo-device-link-token", Width = 220, Height = 220 };
        window.SetView(qrView);
        await SettleAsync(window);
        Require(qrPayload.GetLength(0) >= 21 && qrPayload[0, 0] && qrPayload[6, 0],
            "QrCodeCodec.Encode produces valid upright QR matrix for QrCodeView.");

        // 2. LoginView removed-device state exposes Link this device again CTA + panic erase.
        var relinkLogin = new LoginView();
        bool relinkFired = false;
        bool eraseFired = false;
        relinkLogin.LinkAgainRequested += () => relinkFired = true;
        relinkLogin.EraseDeviceRequested += () => eraseFired = true;
        relinkLogin.SetAvailability(true, false, false, "This device was removed from your account.",
            canLink: true, hasLocalVault: true, showRelink: true);
        window.SetView(relinkLogin);
        await SettleAsync(window);
        var relinkHeading = relinkLogin.FindControl<TextBlock>("Heading")!.Text;
        var passVis = relinkLogin.FindControl<TextBox>("PasswordBox")!.IsEffectivelyVisible;
        var rowVis = relinkLogin.FindControl<Grid>("PasswordRow")!.IsVisible;
        Require(relinkHeading == "Device removed" && !passVis && !rowVis,
            $"Removed-device entry state: heading={relinkHeading}, passVis={passVis}, rowVis={rowVis}");
        var relinkBtn = relinkLogin.FindControl<Button>("LinkAgainButton")!;
        Require(relinkBtn.IsEffectivelyVisible && relinkBtn.IsEnabled,
            "Removed-device entry exposes Link this device again CTA.");
        relinkBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        relinkLogin.FindControl<Button>("EraseDeviceButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(relinkFired && eraseFired, "Removed-device Link again and Erase buttons fire their events.");

        // 3. AvatarCropView decodes real PNG, zooms and renders clean 512x512 cropped PNG.
        using var srcPngStream = new MemoryStream();
        using (var srcBmp = new WriteableBitmap(new PixelSize(96, 96), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul))
        {
            using (var fb = srcBmp.Lock())
            {
                byte[] row = new byte[fb.RowBytes];
                for (int y = 0; y < 96; y++)
                {
                    for (int x = 0; x < 96; x++)
                    {
                        int o = x * 4;
                        row[o] = (byte)((x * 255) / 95);
                        row[o + 1] = (byte)((y * 255) / 95);
                        row[o + 2] = 180;
                        row[o + 3] = 255;
                    }
                    System.Runtime.InteropServices.Marshal.Copy(row, 0, IntPtr.Add(fb.Address, y * fb.RowBytes), fb.RowBytes);
                }
            }
            srcBmp.Save(srcPngStream, PngBitmapEncoderOptions.Default);
        }
        byte[]? croppedPng = null;
        var cropView = new AvatarCropView(srcPngStream.ToArray(), bytes => croppedPng = bytes, () => { });
        window.SetView(cropView);
        await SettleAsync(window);
        cropView.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Zoom in")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        cropView.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Save photo")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(croppedPng is { Length: > 64 },
            "AvatarCropView crops and saves a valid avatar PNG cleanly.");

        // 4. AddFriendView Revoke Invite UI (RA-P2-01): creates invite, revokes it cleanly.
        string? revokedCode = null;
        var addFriend = new AddFriendView(new AddFriendView.Actions(
            (_, _) => Task.FromResult<(AddFriendView.Person?, string)>((null, "")),
            (_, _) => Task.FromResult(""),
            _ => Task.FromResult<(string?, string)>(("INVITE-TEST-1234", "")),
            _ => { },
            (code, _) => { revokedCode = code; return Task.FromResult<(bool, string)>((true, "")); }));
        window.SetView(addFriend);
        await SettleAsync(window);
        addFriend.GetVisualDescendants().OfType<Button>()
            .Single(b => Equals(b.Content, "Create an invite code"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        for (int i = 0; i < 30 && !addFriend.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Revoke invite code"); i++)
        {
            await Task.Delay(25);
            await SettleAsync(window);
        }
        var revokeBtn = addFriend.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Revoke invite code");
        Require(addFriend.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Copy code")),
            "Created invite shows both Copy code and Revoke actions.");
        revokeBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        for (int i = 0; i < 30 && !addFriend.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Invite code revoked."); i++)
        {
            await Task.Delay(25);
            await SettleAsync(window);
        }
        Require(revokedCode == "INVITE-TEST-1234" &&
                addFriend.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Invite code revoked."),
            "Revoking an invite calls RevokeInvite and resets the invite section.");

        // 5. Palette.Muted vs Palette.Meta contrast separation (RA-P3-01).
        Palette.Apply(false);
        Require(Palette.Muted.Color != Palette.Meta.Color,
            "Dark theme separates Palette.Muted and Palette.Meta contrast.");
        Palette.Apply(true);
        Require(Palette.Muted.Color != Palette.Meta.Color,
            "Snow theme separates Palette.Muted and Palette.Meta contrast.");
        Palette.Apply(false);
        if (captures is not null) Capture(window, captures, "qr-profile-audit-pass.png");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static double ContrastRatio(Color first, Color second)
    {
        static double Channel(byte value)
        {
            double normalized = value / 255d;
            return normalized <= 0.04045 ? normalized / 12.92 : Math.Pow((normalized + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color color) =>
            0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
        double light = Math.Max(Luminance(first), Luminance(second));
        double dark = Math.Min(Luminance(first), Luminance(second));
        return (light + 0.05) / (dark + 0.05);
    }

    private static async Task ExerciseGroupAndPresenceViewsAsync(MainWindow window, string? captureDirectory)
    {
        var friends = new List<FriendEntry>
        {
            new("AAAA", "Nadia", "nadia", "N", FriendTrustState.Verified, "1111", null, HasExistingChat: true),
            new("BBBB", "Tariq", "tariq", "T", FriendTrustState.Verified, "2222", null, HasExistingChat: false)
        };
        var members = new List<GroupMemberEntry>
        {
            new("OWN1", "You", "owner", true),
            new("AAAA", "Nadia", "nadia", false),
            new("BBBB", "Tariq", "tariq", false)
        };
        var groupMsgs = new List<MessageEntry>
        {
            new("g1", "Nadia", "Packing snacks for Saturday.", "10:12", false, false, MessageDeliveryState.Delivered, "Today", SenderAccountId: "AAAA"),
            new("g2", "Nadia", "Meeting at the gate at 9.", "10:12", false, false, MessageDeliveryState.Delivered, "Today", SenderAccountId: "AAAA"),
            new("g3", "Tariq", "Bringing the thermos!", "10:14", false, false, MessageDeliveryState.Delivered, "Today", SenderAccountId: "BBBB"),
            new("g4", "You", "Perfect, see you both there.", "10:15", true, false, MessageDeliveryState.Delivered, "Today")
        };
        var groupChat = new ConversationEntry(
            "GRP1", "Atlas Trip", "3 members", "A", "Perfect, see you both there.", "10:15", 0,
            false, false, false, FriendTrustState.Verified, null, groupMsgs, "OWN1", "",
            Kind: ConversationKind.Group, MemberCount: 3, Members: members);
        var directChat = MakeChat("DIRECT", "Nadia", [groupMsgs[0]]);
        var snap = new WorkspaceSnapshot("owner", "You", true, false, [groupChat, directChat], friends, [], "OWN1", []);

        // 1. NewGroupView (Obsidian)
        UiTheme.Apply(UiTheme.Obsidian);
        var newGroup = new NewGroupView(friends, (_, _) => { }, () => { }, () => { });
        window.Width = 520; window.Height = 560;
        window.Content = new Border { Background = Palette.Canvas, Padding = new Thickness(24), Child = newGroup };
        await SettleAsync(window);
        if (captureDirectory is not null)
        {
            Directory.CreateDirectory(captureDirectory);
            Capture(window, captureDirectory, "groups-new-obsidian.png");
        }
        var createBtn = newGroup.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Create group"));
        Require(!createBtn.IsEnabled, "Create group must start disabled until name and member are selected.");

        // 2. Group chat view with sender avatars/names and typing subtitle (Obsidian)
        var shell = new AppShellView();
        shell.LoadSnapshot(snap);
        shell.SelectConversation("GRP1");
        var tracker = new PresenceTracker();
        var typingAt = DateTimeOffset.UtcNow;
        tracker.RecordGroupTyping("GRP1", "AAAA", typingAt.AddSeconds(3), typingAt);
        tracker.RecordGroupTyping("GRP1", "BBBB", typingAt.AddSeconds(6), typingAt);
        shell.SetPeerPresence("GRP1", tracker.DescribeGroupTyping("GRP1", members, typingAt));
        window.Width = 1040; window.Height = 680;
        window.Content = shell;
        await SettleAsync(window);
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Nadia and Tariq are typing…"),
            "The group header shows both people typing.");
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Nadia") &&
                shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Tariq"),
            "Group chat bubbles must show sender names for incoming runs.");
        var row = shell.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == "Atlas Trip, group chat");
        Require(row.GetVisualDescendants().Any(control => control.Name == "GroupRowIcon") &&
                shell.GetVisualDescendants().Any(control => control.Name == "GroupHeaderIcon" && control.IsEffectivelyVisible),
            "The group chat row and header both show a group marker.");
        if (captureDirectory is not null)
            Capture(window, captureDirectory, "groups-chat-obsidian.png");
        UiTheme.Apply(UiTheme.Snow);
        shell.SetPeerPresence("GRP1", tracker.DescribeGroupTyping("GRP1", members, typingAt.AddSeconds(3)));
        await SettleAsync(window);
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Tariq is typing…"),
            "The remaining typer stays visible after the other expires.");
        Capture(window, captureDirectory, "groups-chat-snow.png");
        shell.SetPeerPresence("GRP1", tracker.DescribeGroupTyping("GRP1", members, typingAt.AddSeconds(6)));
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "3 members"),
            "The member count returns when typing expires.");
        UiTheme.Apply(UiTheme.Obsidian);

        var longGroup = groupChat with { DisplayName = "Atlas Trip and the Saturday Mountain Trail Meeting Group" };
        shell.LoadSnapshot(snap with { Conversations = [longGroup, directChat] });
        window.Width = 390;
        shell.SelectConversation("GRP1");
        await SettleAsync(window);
        var groupMarker = shell.GetVisualDescendants().Single(control => control.Name == "GroupHeaderIcon");
        var titleRow = groupMarker.GetVisualAncestors().OfType<Grid>().First();
        var groupTitle = titleRow.Children.OfType<TextBlock>().Single();
        Require(groupMarker.IsEffectivelyVisible && groupMarker.Bounds.Right <= groupTitle.Bounds.Left &&
                groupTitle.Bounds.Right <= titleRow.Bounds.Width + 1 &&
                groupTitle.TextTrimming == TextTrimming.CharacterEllipsis,
            "A long group name trims in the narrow header and the leading marker stays visible.");
        Capture(window, captureDirectory, "groups-long-name-compact.png");
        shell.SelectConversation("DIRECT");
        await SettleAsync(window);
        Require(!groupMarker.IsEffectivelyVisible, "The group marker is hidden in a direct conversation.");

        // 3. Group info inspector (Obsidian & Snow) with crisp white ink on red Leave group button
        var inspector = new ContactInspectorView();
        inspector.ShowGroup(groupChat, friends, "OWN1");
        window.Width = 520; window.Height = 680;
        window.Content = inspector;
        await SettleAsync(window);
        var leaveBtn = inspector.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Leave group"));
        Require(leaveBtn.Classes.Contains("danger"), "Leave group must use danger button style.");
        Require(leaveBtn.Foreground is ISolidColorBrush sb && sb.Color == Color.Parse("#FFFFFF"),
            "Leave group danger button must use crisp #FFFFFF ink.");
        if (captureDirectory is not null)
            Capture(window, captureDirectory, "groups-info-obsidian.png");

        UiTheme.Apply(UiTheme.Snow);
        inspector.ShowGroup(groupChat, friends, "OWN1");
        await SettleAsync(window);
        if (captureDirectory is not null)
            Capture(window, captureDirectory, "groups-info-snow.png");

        // 4. SoundCueLibrary integrity + conservative peak gain (Blueprint sound policy)
        foreach (SoundCue cue in Enum.GetValues<SoundCue>())
        {
            byte[] wav = SoundCueLibrary.GetWav(cue);
            Require(wav.Length > 44 && wav[0] == 'R' && wav[1] == 'I' && wav[2] == 'F' && wav[3] == 'F' &&
                    wav[8] == 'W' && wav[9] == 'A' && wav[10] == 'V' && wav[11] == 'E',
                $"SoundCue.{cue} must emit valid RIFF/WAVE PCM.");
            short peak = 0;
            for (int i = 44; i + 1 < wav.Length; i += 2)
            {
                short s = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(i, 2));
                if (s == short.MinValue) s = short.MaxValue;
                if (Math.Abs(s) > peak) peak = Math.Abs(s);
            }
            Require(peak > 100 && peak <= 16_384, $"SoundCue.{cue} peak {peak} must be audible and conservative (<= -6 dBFS).");
        }

        // 5. Settings -> Notifications & Sounds (Obsidian & Snow)
        var settings = new SettingsPane();
        settings.SetNotificationsAvailable(true);
        settings.SetNotifications(enabled: true, sound: true, showPreview: true);
        settings.SetSoundSettings(callRingtone: true, callCues: true);
        settings.ShowSection(SettingsSection.Notifications, snap, compact: false, currentTextScale: 1.0, currentEnterSends: true, currentReduceMotion: false, currentTheme: UiTheme.Obsidian);
        window.Width = 520; window.Height = 640;
        window.Content = settings;
        UiTheme.Apply(UiTheme.Obsidian);
        await SettleAsync(window);
        Require(settings.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Sounds") &&
                settings.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Call ringtone") &&
                settings.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Call connected & ended"),
            "Notifications settings must show independent Sounds toggles.");
        if (captureDirectory is not null)
            Capture(window, captureDirectory, "notifications-sounds-obsidian.png");

        UiTheme.Apply(UiTheme.Snow);
        settings.ShowSection(SettingsSection.Notifications, snap, compact: false, currentTextScale: 1.0, currentEnterSends: true, currentReduceMotion: false, currentTheme: UiTheme.Snow);
        await SettleAsync(window);
        if (captureDirectory is not null)
            Capture(window, captureDirectory, "notifications-sounds-snow.png");

        // 6. PinLockView in Snow theme (verifies theme-aware wordmark & Enter PIN heading)
        var pinSnow = new PinLockView();
        window.Width = 460; window.Height = 640;
        window.Content = pinSnow;
        await SettleAsync(window);
        if (captureDirectory is not null)
            Capture(window, captureDirectory, "pinlock-snow.png");

        UiTheme.Apply(UiTheme.Obsidian);
        settings.ShowSection(SettingsSection.About, snap, compact: false, currentTextScale: 1.0, currentEnterSends: true, currentReduceMotion: false, currentTheme: UiTheme.Obsidian);
        window.Width = 520; window.Height = 680;
        window.Content = settings;
        await SettleAsync(window);
        Require(settings.GetVisualDescendants().OfType<Button>().Count(b => Equals(b.Content, "Open GitHub releases")) == 1,
            "About has one manual release action.");
        Require(settings.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Beta. Messaging security awaits independent review."),
            "About states the beta review status.");
        Require(settings.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "The service sees IP addresses, activity times and some device and call relationships."),
            "About states the service metadata disclosure.");
        Require(!settings.GetVisualDescendants().OfType<TextBlock>().Any(t => (t.Text ?? "").Contains("grab the installer", StringComparison.OrdinalIgnoreCase)),
            "About does not instruct grabbing the installer.");
        if (captureDirectory is not null)
            Capture(window, captureDirectory, "about-releases-obsidian.png");

        UiTheme.Apply(UiTheme.Obsidian);
    }
}
