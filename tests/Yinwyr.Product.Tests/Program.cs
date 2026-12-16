using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Input;
using Avalonia.VisualTree;
using Yinwyr.Core;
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
        await ExerciseEntryAsync(window, captures);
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
        picker.ShowAt(emojiButton);
        await SettleAsync(window);
        CaptureControl((Control)picker.Content!, captures, "emoji-picker.png");
        var smile = ((Control)picker.Content!).GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Grinning face");
        smile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(composer.Text == "hello 😀", "Emoji replaces selection in draft.");
        Require(picker.IsOpen, "Picker remains open after insertion.");
        smile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(composer.Text == "hello 😀😀" && picker.IsOpen, "Repeated emoji insertion keeps the picker open.");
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

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
