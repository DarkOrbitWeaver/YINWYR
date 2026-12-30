using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using System.Security.Cryptography;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Yinwyr.Views;

namespace Yinwyr.Product.Tests;

internal static partial class Program
{
    private static async Task ExerciseChatNavigationAsync(MainWindow window, string? captures)
    {
        await ExerciseJumpToLatestAsync(window, captures);
        await ExerciseChatShortcutsAsync(window, captures);
    }

    private static async Task ExerciseJumpToLatestAsync(MainWindow window, string? captures)
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-jump-");
        byte[] peer = FixtureId("peer");
        EncryptedVault? vault = null;
        AppShellView? shell = null;
        try
        {
            vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), RandomNumberGenerator.GetBytes(32));
            vault.EnsureConversation(new StoredConversation("chat", peer, new byte[32], false, false, false, 1));
            vault.EnsureConversation(new StoredConversation("other", FixtureId("other"), new byte[32], false, false, false, 2));
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n<400)
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at,is_unread)
                    SELECT printf('m%04d',n),'chat',$peer,$device,n,'text','History '||printf('%04d',n),5,1700000000+n*60,0 FROM numbers;
                    """;
                cmd.Parameters.AddWithValue("$peer", peer);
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
            var jump = pane.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "JumpToLatest");
            var button = jump.GetVisualDescendants().OfType<Button>().Single();
            var list = pane.GetVisualDescendants().OfType<ItemsControl>()
                .Single(c => c.ItemsPanelRoot is VirtualizingStackPanel);
            var scroll = list.GetVisualAncestors().OfType<ScrollViewer>().First();
            double FromEnd() => scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y;
            Require(!jump.IsVisible, "A chat opened at its newest message has no jump button.");

            scroll.Offset = new Vector(0, scroll.Offset.Y - 80);
            await SettleAsync(window);
            Require(!jump.IsVisible, "A small scroll doesn't bring up the jump button.");
            scroll.Offset = new Vector(0, scroll.Offset.Y - 900);
            await SettleAsync(window);
            Require(jump.IsVisible, "Reading history shows the jump button.");
            pane.SetUnreadBelow("chat", 3);
            Require(AutomationProperties.GetName(button) == "Jump to latest message, 3 unread",
                "The jump button announces the unread count.");
            Capture(window, captures, "jump-to-latest.png");
            UiTheme.Apply(UiTheme.Snow);
            await SettleAsync(window);
            Capture(window, captures, "jump-to-latest-snow.png");
            UiTheme.Apply(UiTheme.Obsidian);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await SettleAsync(window);
            Require(!jump.IsVisible && FromEnd() < 2, $"Jumping reaches the end (left {FromEnd():F0}).");

            // Come back to a saved position whose window leaves out the newest message.
            int rowsBeforePaging = list.ItemCount;
            scroll.Offset = new Vector(0, 0);
            await SettleAsync(window);
            await SettleAsync(window);
            var oldest = list.ItemCount;
            Require(oldest == rowsBeforePaging + 150, $"Expected one older page after {rowsBeforePaging} rows, found {oldest}.");
            scroll.Offset = new Vector(0, 2000);
            await SettleAsync(window);
            shell.SelectConversation("other");
            await SettleAsync(window);
            shell.SelectConversation("chat");
            await SettleAsync(window);
            bool HasNewest() => pane.GetVisualDescendants().OfType<Border>().Any(b => b.Tag is MessageEntry { Id: "m0400" });
            Require(jump.IsVisible && !HasNewest(), "A restored historical window offers the jump.");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (!HasNewest() && watch.ElapsedMilliseconds < 5000) await Task.Delay(10);
            Console.WriteLine($"Jump to latest from a historical window: {watch.ElapsedMilliseconds} ms (400-message vault).");
            await SettleAsync(window);
            Require(HasNewest() && !jump.IsVisible && FromEnd() < 2,
                $"Jumping loads the newest page and follows its end (left {FromEnd():F0}).");
            Require(list.ItemCount == 48, $"A late page from the old window isn't appended ({list.ItemCount} rows).");
        }
        finally
        {
            window.SetView(new UserControl());
            vault?.Dispose();
            directory.Delete(recursive: true);
        }
    }

    private static async Task ExerciseChatShortcutsAsync(MainWindow window, string? captures)
    {
        static ConversationEntry Chat(string id, string name, char account, params MessageEntry[] messages) =>
            new(id, name, id, name[..1], messages[^1].Body, "12:30", 0, false, false, false,
                FriendTrustState.Verified, null, messages, PeerAccountId: new string(account, 64));
        var chats = new[]
        {
            Chat("mira", "Mira", 'a',
                new MessageEntry("a1", "Mira", "Are we still on?", "12:00", false, false, MessageDeliveryState.Delivered),
                new MessageEntry("a2", "You", "Yes, see you at six.", "12:01", true, false, MessageDeliveryState.Delivered,
                    Revision: new MessageRevision(1, "a2"))),
            Chat("ren", "Ren", 'b',
                new MessageEntry("b1", "Ren", "Send it when you can.", "11:00", false, false, MessageDeliveryState.Delivered),
                new MessageEntry("b2", "You", "This one didn't go out.", "11:01", true, false, MessageDeliveryState.Failed,
                    IsPendingSend: true, DeliveryNote: "Couldn't send. Check your connection."))
        };
        var shell = new AppShellView(WorkspaceSnapshot.Empty with { AccountHandle = "preview", Conversations = chats });
        shell.SetPreviewMessagingAccess(true);
        window.Width = 1120;
        window.Height = 740;
        window.SetView(shell);
        shell.SelectConversation("mira", focusComposer: true);
        await SettleAsync(window);
        var pane = shell.GetVisualDescendants().OfType<ChatPane>().Single();
        TextBox Composer() => pane.GetVisualDescendants().OfType<TextBox>()
            .Single(b => b.PlaceholderText is { } hint && hint.StartsWith("Message", StringComparison.Ordinal));
        void Press(Control target, Key key, KeyModifiers modifiers = KeyModifiers.None) =>
            target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers });

        var texts = shell.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
        Require(texts.Contains("You: Yes, see you at six."), "The list says which preview is yours.");

        MessageEntry? edited = null;
        pane.EditMessageRequested += (_, message) => edited = message;
        Composer().Text = "half a thought";
        Press(Composer(), Key.Up);
        Require(edited is null, "Up doesn't replace text that is being written.");
        Composer().Text = "";
        Press(Composer(), Key.Up);
        Require(edited?.Id == "a2", "Up in an empty composer edits your last message.");

        pane.SelectReply(chats[0].Messages[0]);
        await SettleAsync(window);
        Press(Composer(), Key.Escape);
        await SettleAsync(window);
        Require(!shell.TryBack(), "Escape cancelled the reply, leaving nothing else to close.");

        Composer().Text = "kept draft";
        Press(Composer(), Key.Down, KeyModifiers.Alt);
        await SettleAsync(window);
        Require(pane.CurrentConversationId == "ren", "Alt+Down opens the next chat.");
        Capture(window, captures, "failed-send-retry.png");
        var retried = new List<string>();
        pane.RetryPendingSendRequested += (_, message) => retried.Add(message.Id);
        var retry = pane.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RetrySend");
        retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(retried.SequenceEqual(["b2"]), "The failed bubble retries its own message.");

        Press(Composer(), Key.Tab, KeyModifiers.Control | KeyModifiers.Shift);
        await SettleAsync(window);
        Require(pane.CurrentConversationId == "mira" && Composer().Text == "kept draft",
            "Ctrl+Shift+Tab returns to the previous chat with its draft.");

        Composer().Text = "";
        var list = shell.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("list-row"));
        list.Focus();
        list.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "H" });
        Require(Composer().Text == "H" && Composer().IsFocused, "Typing with a chat row focused writes in the composer.");

        var search = shell.GetVisualDescendants().OfType<TextBox>()
            .Single(b => b.PlaceholderText == "Search chats and friends");
        Press(Composer(), Key.K, KeyModifiers.Control);
        search.Text = "ren";
        Press(search, Key.Enter);
        await SettleAsync(window);
        Require(pane.CurrentConversationId == "ren", "Ctrl+K, a name and Enter opens that chat.");

        pane.ToggleSearch();
        await SettleAsync(window);
        var find = pane.GetVisualDescendants().OfType<TextBox>().Single(b => b.PlaceholderText == "Search in conversation");
        find.Focus();
        Press(find, Key.Escape);
        await SettleAsync(window);
        Require(Composer().IsFocused, "Closing chat search returns to the composer.");

        var unreadShell = new AppShellView(WorkspaceSnapshot.Empty with
        {
            AccountHandle = "preview",
            Conversations = [chats[0] with { UnreadCount = 4 }, chats[1] with { UnreadCount = 2, IsMuted = true }]
        });
        window.SetView(unreadShell);
        unreadShell.Navigate(AppRoute.Settings);
        await SettleAsync(window);
        Require(unreadShell.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible &&
            AutomationProperties.GetName(b) == "Messages, 1 unread chat"),
            "Settings still shows that one unmuted chat is waiting.");
        Capture(window, captures, "unread-badge-rail.png");
        window.Width = 400;
        await SettleAsync(window);
        unreadShell.Back();
        unreadShell.Navigate(AppRoute.Friends);
        await SettleAsync(window);
        Capture(window, captures, "unread-badge-tabs.png");
        window.Width = 1120;
    }
}
