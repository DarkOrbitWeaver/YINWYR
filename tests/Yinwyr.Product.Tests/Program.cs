using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.VisualTree;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;
using Yinwyr.Controls;
using Yinwyr.Views;

namespace Yinwyr.Product.Tests;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.SequenceEqual(new[] { "--preview" }))
        {
            App.ConfigureDesktop = (window, _) => window.Opened += (_, _) => OpenPreview(window);
            return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        string? captureDirectory = args.Length == 1 ? Path.GetFullPath(args[0]) : null;
        App.ConfigureDesktop = (window, _) => window.Opened += async (_, _) =>
        {
            int exitCode = 0;
            try
            {
                await ExerciseAsync(window, captureDirectory);
                Console.WriteLine("Product interaction checks passed.");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                exitCode = 1;
            }
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
                lifetime.Shutdown(exitCode);
        };
        return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime([]);
    }

    private static void OpenPreview(MainWindow window)
    {
        window.Title = "YINWYR — Layout preview (sample data)";
        var shell = PreviewWorkspace.Create();
        window.SetView(shell);
        shell.SelectConversation("mira");
    }

    private static async Task ExerciseAsync(MainWindow window, string? captures)
    {
        var voice = new VoiceGesture();
        Require(voice.Begin() == VoiceGestureAction.Begin && voice.State == VoiceGestureState.Held, "Voice hold begins.");
        Require(voice.Move(new Vector(1, -70)) == VoiceGestureAction.Lock && voice.State == VoiceGestureState.Locked, "Upward swipe locks hands-free voice.");
        Require(voice.Release() == VoiceGestureAction.None && voice.State == VoiceGestureState.Locked, "Releasing after lock does not finish.");
        Require(voice.Cancel() == VoiceGestureAction.Cancel && voice.State == VoiceGestureState.Idle, "Locked voice can cancel.");
        voice.Begin();
        Require(voice.Move(new Vector(-70, -2)) == VoiceGestureAction.Cancel, "Left swipe cancels.");
        Require(voice.Release() == VoiceGestureAction.None, "Release after cancellation cannot finish.");
        voice.Begin();
        Require(voice.Move(new Vector(8, -10)) == VoiceGestureAction.None && voice.Release() == VoiceGestureAction.Finish, "Ordinary release finishes a hold.");
        voice.Begin();
        Require(voice.Move(new Vector(-70, -70)) == VoiceGestureAction.None, "Diagonal movement does not accidentally lock or cancel.");
        voice.Cancel();
        await ExerciseEntryAsync(window, captures);
        var defaultPicker = new MediaPicker(_ => { }, 340);
        window.SetView(defaultPicker);
        await SettleAsync(window);
        Require(defaultPicker.GetVisualDescendants().OfType<TextBox>().Any(b => AutomationProperties.GetName(b) == "Search emoji"),
            "Emoji search is visible without preview features.");
        Require(!defaultPicker.GetVisualDescendants().OfType<Button>().Any(b => b.Content is "GIFs" or "Stickers"),
            "The default picker only exposes available media.");
        var voiceShell = PreviewWorkspace.Create();
        window.SetView(voiceShell);
        voiceShell.SelectConversation("mira");
        await SettleAsync(window);
        var mic = voiceShell.GetVisualDescendants().OfType<Button>().Single(b =>
            AutomationProperties.GetName(b) == "Voice message gesture preview");
        Require(mic.IsEffectivelyVisible, "Voice preview available only in synthetic fixture.");
        var micPoint = mic.TranslatePoint(new Point(mic.Bounds.Width / 2, mic.Bounds.Height / 2), window)!.Value;
        var voicePointer = new Pointer(101, PointerType.Touch, true);
        TouchPress(mic, window, voicePointer, micPoint);
        Require(voiceShell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text?.Contains("Slide up to lock") == true),
            "Routed touch press begins voice hold.");
        TouchMove(mic, window, voicePointer, micPoint + new Vector(0, -80));
        TouchRelease(mic, window, voicePointer, micPoint + new Vector(0, -80));
        await SettleAsync(window);
        Require(voiceShell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
            t.Text == "Preview · Hands-free"), "Accessible voice activation enters locked preview.");
        Capture(window, captures, "voice-hands-free.png");
        voiceShell.SelectConversation("ren");
        await SettleAsync(window);
        Require(!voiceShell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
            t.Text == "Preview · Hands-free"), "Switching chat cancels voice preview.");
        voiceShell.SelectConversation("mira");
        await SettleAsync(window);
        var callButton = voiceShell.GetVisualDescendants().OfType<Button>().Single(b =>
            AutomationProperties.GetName(b) == "Call layout preview");
        callButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        var call = voiceShell.GetVisualDescendants().OfType<CallLayoutPreview>().Single();
        Require(call.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Layout preview · No live media"), "Call preview explicitly identified.");
        Capture(window, captures, "desktop-call-preview.png");
        call.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Mute")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(call.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Unmute"), "Preview mute toggles locally.");
        Require(voiceShell.TryBack() && !call.IsVisible, "Back minimizes call preview without ending.");
        await SettleAsync(window);
        Capture(window, captures, "desktop-call-strip-preview.png");
        var stripAudio = voiceShell.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Deafen");
        stripAudio.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(AutomationProperties.GetName(stripAudio) == "Undeafen", "Compact call audio toggles.");
        var returnCall = voiceShell.GetVisualDescendants().OfType<Button>().Single(b =>
            AutomationProperties.GetName(b) == "Return to call preview");
        returnCall.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(call.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Undeafen"), "Compact audio state is shared with full call.");
        Require(call.IsVisible && call.GetVisualDescendants().OfType<Button>().Any(b =>
            AutomationProperties.GetName(b) == "Unmute"), "Returning to preview preserves its state.");
        call.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "End")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(!voiceShell.GetVisualDescendants().OfType<CallLayoutPreview>().Any(), "End removes the call preview.");
        voiceShell.OpenCallPreview("Studio", true);
        await SettleAsync(window);
        call = voiceShell.GetVisualDescendants().OfType<CallLayoutPreview>().Single();
        Require(call.Title == "Studio · Group call", "Group call belongs to its conversation.");
        Capture(window, captures, "desktop-room-preview.png");
        call.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Share screen")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Capture(window, captures, "desktop-share-picker-preview.png");
        call.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Preview layout"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Capture(window, captures, "desktop-share-viewer-preview.png");
        window.Width = 410;
        window.Height = 780;
        await SettleAsync(window);
        Capture(window, captures, "compact-share-viewer-preview.png");
        call.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Close share preview")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Capture(window, captures, "compact-room-preview.png");
        call.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Audio settings")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Capture(window, captures, "compact-audio-preview.png");
        Require(voiceShell.TryBack() && call.IsVisible, "Back closes audio settings before leaving the group call.");
        call.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Leave")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(!voiceShell.GetVisualDescendants().OfType<CallLayoutPreview>().Any(), "Leave removes group call preview.");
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
        pane.EnableMediaPickerPreview();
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
        Require(media.Width > 440 && emojiRows.ItemCount < 643 && emojiRealized > 0 && emojiRealized < 20,
            "The wide picker fits more columns and realizes only visible rows.");
        Console.WriteLine($"OpenMoji: {MediaPicker.CatalogCount} catalog entries, {emojiRows.ItemCount} virtual rows, {emojiRealized} realized.");
        var emojiSearch = media.GetVisualDescendants().OfType<TextBox>().Single(b => AutomationProperties.GetName(b) == "Search emoji");
        emojiSearch.Text = "goldfish";
        await SettleAsync(window);
        var extra = media.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Goldfish");
        extra.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(composer.Text == "hello world", "Private-use icons cannot be sent as text.");
        emojiSearch.Text = "grinning face";
        await SettleAsync(window);
        Require(media.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Grinning face"), "Full-catalog search works.");
        var gifs = media.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "GIFs"));
        gifs.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(media.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "GIFs aren’t available yet"), "GIF tab has honest unavailable state.");
        CaptureControl(media, captures, "media-gifs-placeholder.png");
        var stickers = media.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Stickers"));
        stickers.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(media.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Stickers aren’t available yet"), "Sticker tab has honest unavailable state.");
        CaptureControl(media, captures, "media-stickers-placeholder.png");
        var emojiTab = media.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Emoji"));
        emojiTab.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        emojiSearch.Text = "";
        media.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Smileys")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        CaptureControl((Control)picker.Content!, captures, "emoji-picker.png");
        var smile = ((Control)picker.Content!).GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Grinning face");
        smile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(composer.Text == "hello 😀", "Emoji replaces selection in draft.");
        Require(picker.IsOpen, "Picker remains open after insertion.");
        smile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(composer.Text == "hello 😀😀" && picker.IsOpen, "Repeated emoji insertion keeps the picker open.");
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
        Require(stateText.Contains("Edited · 12:32") && stateText.Contains("👍 🤍") && stateText.Contains("3"), "Authoritative edited and reaction states render.");
        Require(stateText.Contains("Message withdrawn") && !stateText.Contains("Must never be displayed"),
            "Withdrawn body must not render.");
        var withdrawn = pane.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Tag is MessageEntry m && m.Id == "withdrawn");
        Require(!(AutomationProperties.GetName(withdrawn) ?? "").Contains("Must never be displayed"), "Withdrawn content must not enter accessibility name.");
        Require(!withdrawn.ContextMenu!.Items.OfType<MenuItem>().Any(m => Equals(m.Header, "Copy")), "Withdrawn content cannot be copied.");
        var editedBubble = pane.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Tag is MessageEntry m && m.Id == "edited");
        var reactionText = editedBubble.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "👍 🤍");
        var timestamp = editedBubble.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Edited · 12:32");
        Require(Math.Abs(reactionText.TranslatePoint(default, editedBubble)!.Value.Y -
            timestamp.TranslatePoint(default, editedBubble)!.Value.Y) < 8, "Reactions and time share one line.");
        Capture(window, captures, "message-states.png");
        var touchTarget = editedBubble.TranslatePoint(new Point(20, editedBubble.Bounds.Height / 2), window)!.Value;
        var verticalPointer = new Pointer(102, PointerType.Touch, true);
        TouchPress(editedBubble, window, verticalPointer, touchTarget);
        TouchMove(editedBubble, window, verticalPointer, touchTarget + new Vector(2, 80));
        TouchRelease(editedBubble, window, verticalPointer, touchTarget + new Vector(2, 80));
        Require(!pane.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible &&
            AutomationProperties.GetName(b) == "Cancel reply"), "Vertical movement does not trigger reply.");
        var replyPointer = new Pointer(103, PointerType.Touch, true);
        TouchPress(editedBubble, window, replyPointer, touchTarget);
        TouchMove(editedBubble, window, replyPointer, touchTarget + new Vector(80, 2));
        var captured = replyPointer.Captured as Control ?? editedBubble;
        TouchRelease(captured, window, replyPointer, touchTarget + new Vector(80, 2));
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
        pane.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Delete for me"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(selectedIds?.Order().SequenceEqual(new[] { "edited", "withdrawn" }) == true, "Selection keeps message IDs in the current chat.");
        Require(pane.CloseTransientSearch(), "Back exits message selection.");
        Require(!pane.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && Equals(b.Content, "Delete for me")),
            "Selection controls close after cancel.");
        var savable = states with { Messages = [states.Messages[0] with { CanSave = true }, states.Messages[1]] };
        pane.LoadConversation(savable, "", null, false);
        await SettleAsync(window);
        var saveBubble = pane.GetVisualDescendants().OfType<Border>().Single(b => b.Tag is MessageEntry m && m.Id == "edited");
        bool saveRequested = false;
        pane.SaveMessageRequested += (_, m, saved) => saveRequested = m.Id == "edited" && saved;
        saveBubble.ContextMenu!.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Save on this device"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Require(saveRequested, "Saving a message requests a local bookmark for the selected message.");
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
        pane.LoadConversation(historyChat, "", null, false);
        await SettleAsync(window);
        MessageCursor? requestedPage = null, requestedMatch = null;
        string? searched = null;
        void Page(string _, MessageCursor c, bool older) { if (older) requestedPage = c; }
        void Search(string _, string term) => searched = term;
        void Target(string _, MessageCursor c) => requestedMatch = c;
        pane.HistoryPageRequested += Page;
        pane.HistorySearchRequested += Search;
        pane.SearchTargetRequested += Target;
        pane.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Load earlier messages"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(requestedPage == cursor, "History paging uses the visible boundary.");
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
        var countText = crowdedBubble.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "30");
        Require(countText.Bounds.Width > 0 && countText.TranslatePoint(default, crowdedBubble)!.Value.X + countText.Bounds.Width <= crowdedBubble.Bounds.Width,
            "Reaction count fits at compact width with large text.");
        Require(crowdedBubble.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "👍 🤍 😂"),
            "Many reaction types collapse to three glyphs with total count.");
        Capture(window, captures, "compact-reactions-large-text.png");
        var attachmentChat = other with { PeerAccountId = new string('a', 64) };
        pane.SetMessagingAccess(true, false, true);
        string oversized = new('x', 9000);
        string? reviewed = null;
        pane.TextAttachmentReviewRequested += (_, text) => reviewed = text;
        pane.LoadConversation(attachmentChat, oversized, null, false);
        await SettleAsync(window);
        composer.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Require(reviewed == oversized && composer.Text == oversized, "Oversized text is reviewed without clearing the draft.");
        var attachment = new AttachmentDraft(Guid.NewGuid(), new AttachmentInfo("Message.txt", AttachmentKind.Text, 9000), true);
        pane.LoadConversation(attachmentChat with { AttachmentDraft = attachment }, oversized, null, false);
        await SettleAsync(window);
        var sendFile = pane.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Send file"));
        string? sentDraft = null;
        pane.AttachmentSendRequested += (_, _, text) => sentDraft = text;
        sendFile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(sentDraft == oversized, "The reviewed draft is passed to the authenticated send path.");
        Capture(window, captures, "attachment-draft.png");
        pane.LoadConversation(attachmentChat with { AttachmentDraft = attachment }, oversized + "y", null, false);
        await SettleAsync(window);
        Require(pane.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Review again")),
            "Changed text must be reviewed again.");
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
        var shared = new SharedAttachmentsView((filter, offset, count) => sharedItems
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
            Body = i % 3 == 0 ? "The notes are ready. I’ll send the rest tomorrow." : "That works for me.",
            Timestamp = $"12:{30 + i:D2}"
        }).ToArray(), LastPreview = "That works for me.", LastTime = "12:45" };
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
            Friends = [new FriendEntry("mira", "Mira", "mira", "M", FriendTrustState.Verified, "fixture", null, true)]
        };
        var shell = new AppShellView(snapshot);
        window.SetView(shell);
        shell.SelectConversation("mira");
        await SettleAsync(window);
        shell.WriteDraft("A draft that stays with this chat.");
        await SettleAsync(window);
        Require(shell.ChatVisible && shell.ListVisible, "Desktop split view.");
        Capture(window, captures, "desktop-chat.png");
        shell.OpenContactDetails();
        await SettleAsync(window);
        var inspector = shell.GetVisualDescendants().OfType<ContactInspectorView>().Single();
        Require(!inspector.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Identity verified" || t.Text == "fixture"), "Verified contact has no verification card.");
        Capture(window, captures, "desktop-contact-clean.png");
        shell.Back();
        shell.Navigate(AppRoute.Settings);
        shell.SelectSettings(SettingsSection.Appearance);
        await SettleAsync(window);
        Capture(window, captures, "desktop-settings-clean.png");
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
        var deviceRow = devicePane.GetVisualDescendants().OfType<Button>().Single(b =>
            (AutomationProperties.GetName(b) ?? "").StartsWith("Samsung Galaxy A52,", StringComparison.Ordinal));
        deviceRow.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await SettleAsync(window);
        Require(devicePane.GetVisualDescendants().OfType<TextBlock>().Any(t =>
            t.IsEffectivelyVisible && t.Text == "Added 15 December"), "Device row reveals its actual activity details.");
        Capture(window, captures, "desktop-device-expanded.png");
        deviceRow.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        window.Width = 410;
        window.Height = 780;
        await SettleAsync(window);
        Capture(window, captures, "compact-devices-clean.png");
        window.Width = 1120;
        window.Height = 740;
        await SettleAsync(window);
        shell.Navigate(AppRoute.Messages);
        shell.SelectConversation("mira");
        await SettleAsync(window);
        window.Width = 410;
        window.Height = 780;
        await SettleAsync(window);
        Require(shell.Compact && shell.ChatVisible && !shell.ListVisible, "Compact chat projection.");
        Require(shell.Draft == "A draft that stays with this chat.", "Resize must preserve draft.");
        var compactPane = shell.GetVisualDescendants().OfType<ChatPane>().Single();
        Require(compactPane.CaptureHistoryPosition().FollowLatest, "Resize retains latest-message follow mode.");
        Capture(window, captures, "compact-chat.png");
        Require(shell.TryBack(), "Back must consume compact conversation navigation.");
        await SettleAsync(window);
        Require(shell.ListVisible && !shell.ChatVisible, "Back returns to the list.");
        Require(!shell.TryBack(), "Back at the message root remains available to the OS.");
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
            .First(b => AutomationProperties.GetName(b) == "Mira" && b.ContextMenu is not null);
        var delete = chatRow.ContextMenu!.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Delete chat"));
        delete.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        await SettleAsync(window);
        Require(shell.SheetVisible, "Delete opens a confirmation.");
        var confirm = shell.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Delete"));
        Capture(window, captures, "delete-chat-clean.png");
        window.Width = 410;
        window.Height = 780;
        await SettleAsync(window);
        Capture(window, captures, "compact-delete-chat-clean.png");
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

    private static async Task ExerciseEntryAsync(MainWindow window, string? captures)
    {
        string root = Path.Combine(Path.GetTempPath(), "yinwyr-product-fixture-" + Guid.NewGuid().ToString("N"));
        string account = Path.Combine(root, "account");
        try
        {
            var login = new LoginView();
            var host = new AccountHost(login, account, null, () => null, _ => null, false);
            window.SetView(host);
            await SettleAsync(window);
            host.ShowWelcomeOnce(root, true);
            Require(File.Exists(Path.Combine(root, "welcome.shown")), "First launch must be recorded even with reduced motion.");
            Require(login.FindControl<Image>("Wordmark")!.Opacity == 1, "Reduced motion renders the completed mark.");
            Capture(window, captures, "desktop-welcome.png");
            await host.StopAsync();

            var animated = new LoginView();
            window.SetView(animated);
            await SettleAsync(window);
            animated.PlayReveal();
            Require(animated.FindControl<Image>("Wordmark")!.Opacity == 0, "Intro begins without wordmark.");
            await Task.Delay(150);
            Capture(window, captures, "welcome-intro.png");
            await Task.Delay(600);
            Require(animated.FindControl<Image>("Wordmark")!.Opacity == 1, "Intro completes.");
            window.Width = 410;
            window.Height = 780;
            await SettleAsync(window);
            Capture(window, captures, "compact-welcome.png");

            Directory.CreateDirectory(account);
            File.WriteAllBytes(Path.Combine(account, "orphan.vault"), [1, 2, 3]);
            var orphan = new AccountHost(new LoginView(), account, null, () => null, _ => null, false);
            window.SetView(orphan);
            await SettleAsync(window);
            Require(orphan.Content is LockView, "Interrupted vault must use the lock screen.");
            Require(!orphan.TryNavigateBack(), "Back at the lock root remains available to the OS.");
            Require(!orphan.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Create an account")), "Interrupted vault cannot create over local data.");
            Require(orphan.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Unlock")).IsEnabled == false,
                "Unqualified unlock must stay disabled.");
            Capture(window, captures, "compact-lock.png");
            await orphan.StopAsync();
            var mockInput = new TextBox { PlaceholderText = "Username", MaxLength = 32 };
            mockInput.Classes.Add("login");
            var mockName = new TextBox { PlaceholderText = "Display name (optional)", MaxLength = 64 };
            mockName.Classes.Add("login");
            var next = new Button { Content = "Continue", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
            next.Classes.Add("primary");
            var back = new Button { Content = "Back" };
            back.Classes.Add("link");
            window.SetView(AccountHost.Page("Create an account", "", mockInput, mockName, next, back));
            await SettleAsync(window);
            Require(mockInput.Bounds.Width > 0 && next.Bounds.Height >= 44, "Compact account form has usable input and action sizes.");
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

    private static ConversationEntry MakeChat(string id, string name, IReadOnlyList<MessageEntry> messages) =>
        new(id, name, id, name[..1], messages.LastOrDefault()?.Body ?? "", "12:30", 0,
            false, false, false, FriendTrustState.Verified, null, messages);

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

    private static void CaptureControl(Control root, string? directory, string file)
    {
        if (directory is null) return;
        Directory.CreateDirectory(directory);
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)root.Bounds.Width, (int)root.Bounds.Height));
        bitmap.Render(root);
        bitmap.Save(Path.Combine(directory, file), new PngBitmapEncoderOptions());
    }

    private static void TouchPress(Control control, Window window, IPointer pointer, Point point) =>
        control.RaiseEvent(new PointerPressedEventArgs(control, pointer, window, point, 1,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));

    private static void TouchMove(Control control, Window window, IPointer pointer, Point point) =>
        control.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, control, pointer, window, point, 2,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));

    private static void TouchRelease(Control control, Window window, IPointer pointer, Point point) =>
        control.RaiseEvent(new PointerReleasedEventArgs(control, pointer, window, point, 3,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
