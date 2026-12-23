using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Yinwyr.Core;
using Yinwyr.Core.Storage;
using Yinwyr.Views;

namespace Yinwyr.Product.Tests;

internal static partial class Program
{
    // Friends with nobody in it, Add friend on both kinds of screen, and a chat from someone new.
    private static async Task ExerciseContactsAsync(MainWindow window, string? captures)
    {
        window.Width = 1120;
        window.Height = 740;
        var directory = Directory.CreateTempSubdirectory("yinwyr-contacts-ui-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        EncryptedVault? vault = null;
        AppShellView? shell = null;
        AccountAvailability.SetDebugOverride(true);
        try
        {
            vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            shell = await AppShellView.OpenLocalWorkspaceAsync(vault);
            window.SetView(shell);
            await ExerciseEmptyFriendsAsync(window, shell);
            await ExerciseAddFriendSheetAsync(window, shell, captures);
            await ExerciseNewPersonAsync(window, shell, vault, captures);
            await ExerciseDeleteUploadAsync(window, shell, vault, captures);
            await ExerciseContactPrivacyAsync(window, shell, vault, captures);
            await ExerciseForwardToManyAsync(window, shell, vault);
        }
        finally
        {
            AccountAvailability.SetDebugOverride(false);
            if (shell is not null) await shell.CloseLocalWorkspaceAsync();
            vault?.Dispose();
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    private static async Task ExerciseEmptyFriendsAsync(MainWindow window, AppShellView shell)
    {
        shell.Navigate(AppRoute.Friends);
        foreach (var (authenticated, signIn, note) in new (bool, bool, string?)[]
        {
            (false, false, "Adding friends needs a connection."), (false, true, "Sign in to add friends."), (true, false, null),
            (false, true, "Sign in to add friends."), (false, false, "Adding friends needs a connection.")
        })
        {
            shell.SetServiceAccess(true, authenticated, signInNeeded: signIn);
            if (!authenticated && !signIn) shell.SetServiceAccess(false, false);
            await SettleAsync(window);
            var texts = shell.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToArray();
            Require(texts.Count(t => t == "No friends yet") == 1, "Friends with nobody in it says so.");
            Require(texts.Where(t => t is "Sign in to add friends." or "Adding friends needs a connection.").SequenceEqual(note is null ? [] : [note]),
                $"An empty Friends list explains a missing Add friend button (signed in {authenticated}, refused {signIn}).");
            Require(VisibleButton(shell, "Add friend") is not null == authenticated, "Add friend shows only when it can work.");
        }
        shell.SetServiceAccess(true, true);
        await SettleAsync(window);
    }

    private static async Task ExerciseAddFriendSheetAsync(MainWindow window, AppShellView shell, string? captures)
    {
        var mira = new AddFriendView.Person(Bytes(1), Bytes(2), "mira");
        string? opened = null, compared = null;
        var searched = new List<string>();
        var slow = new TaskCompletionSource();
        CancellationToken slowRequest = default;
        shell.AddFriendActions = new(
            async (text, ct) =>
            {
                searched.Add(text);
                switch (text)
                {
                    case "mira": return (mira, "");
                    case "blocked": return (mira with { Handle = "blocked", Trust = FriendTrustState.Blocked }, "");
                    case "changed": return (mira with { Handle = "changed", Trust = FriendTrustState.IdentityChanged }, "");
                    case "slow":
                        slowRequest = ct;
                        await slow.Task.WaitAsync(ct);
                        return (mira, "");
                    default: return (null, "No account found with that username.");
                }
            },
            (person, _) => { opened = person.Handle; return Task.FromResult("Couldn't reach the service."); },
            _ => Task.FromResult<(string?, string)>(("invite-code-for-one-person", "")),
            person => compared = person.Handle);

        var opener = VisibleButton(shell, "Add friend")!;
        opener.Focus();
        Click(opener);
        await SettleAsync(window);
        TextBox Field() => shell.GetVisualDescendants().OfType<TextBox>().Single(t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == "Username or invite code");
        bool Shows(string text) => shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == text);
        async Task SearchAsync(string text)
        {
            Field().Text = text;
            Field().RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await SettleAsync(window);
        }
        Require(shell.SheetVisible && Field().IsFocused, "Add friend opens as a sheet, ready to type.");
        await SearchAsync("nobody");
        Require(Shows("No account found with that username.") && Field() is { Text: "nobody", IsFocused: true }, "A failed search says why and keeps the text.");
        Field().Text = "nobod";
        Require(!Shows("No account found with that username."), "Editing the text drops the old answer.");
        await SearchAsync("mira");
        Require(Shows("@mira") && VisibleButton(shell, "Send a message to @mira") is { IsFocused: true }, "A found person can be messaged from the card.");
        Require(!Shows("No account found with that username."), "A found person replaces the earlier answer.");
        Capture(window, captures, "add-friend-found.png");
        Click(VisibleButton(shell, "Send a message to @mira")!);
        await SettleAsync(window);
        Require(opened == "mira" && Shows("Couldn't reach the service.") && shell.SheetVisible, "A chat that can't open keeps the card and says why.");
        await SearchAsync("blocked");
        Require(VisibleButton(shell, "Send a message to @blocked") is null && Shows("You blocked this person. Unblock them in Settings, Privacy to message them."),
            "A blocked person can't be messaged from the card.");
        await SearchAsync("changed");
        Click(VisibleButton(shell, "Compare safety codes with @changed")!);
        Require(compared == "changed" && VisibleButton(shell, "Send a message to @changed") is null, "A changed identity asks for a comparison, not a message.");
        Click(shell.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Create an invite code")));
        await SettleAsync(window);
        Require(shell.GetVisualDescendants().OfType<TextBox>().Any(t => t.IsEffectivelyVisible && t is { IsReadOnly: true, Text: "invite-code-for-one-person" }),
            "A new invite code is shown to copy.");
        Capture(window, captures, "add-friend-invite.png");
        Click(VisibleButton(shell, "Copy code")!);
        await SettleAsync(window);
        Require(VisibleButton(shell, "Copied") is not null, "Copying the invite code says it worked.");

        await SearchAsync("slow");
        int before = searched.Count;
        Field().RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Require(searched.Count == before && !slowRequest.IsCancellationRequested, "One search runs at a time.");
        shell.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        await SettleAsync(window);
        Require(!shell.SheetVisible && slowRequest.IsCancellationRequested, "Escape closes the sheet and stops its search.");
        Require(opener.IsFocused, "Closing the sheet gives focus back to Add friend.");

        // The phone form, at phone size and with large text.
        window.Width = 390;
        window.Height = 780;
        shell.SetPreferences(1.3, false, false);
        await SettleAsync(window);
        shell.ShowAddFriendSheet(new AddFriendView(shell.AddFriendActions!), new Button(), fullScreen: true);
        await SettleAsync(window);
        await SearchAsync("mira");
        Capture(window, captures, "add-friend-phone.png");
        var back = VisibleButton(shell, "Back")!;
        Require(back.Bounds is { Width: >= 48, Height: >= 48 }, "The phone Back button is a full touch target.");
        Require(shell.GetVisualDescendants().OfType<TextBlock>().Single(t => t.IsEffectivelyVisible && t.Text == "@mira").FontSize > 20,
            "The found person follows the text size.");
        Require(Field().TranslatePoint(new Point(Field().Bounds.Width, 0), shell)!.Value.X <= shell.Bounds.Width, "Large text keeps the field on screen.");
        var title = shell.GetVisualDescendants().OfType<TextBlock>().Single(t => t.IsEffectivelyVisible && t is { Text: "Add friend", FontSize: > 20 });
        var from = title.TranslatePoint(new Point(4, 4), window)!.Value;
        var finger = new Finger(window);
        finger.Press(from);
        for (int step = 1; step <= 6; step++) finger.Move(from + new Vector(0, step * 30), (ulong)(step * 16));
        finger.Release(from + new Vector(0, 180), 120);
        await Task.Delay(400);
        Require(!shell.SheetVisible, "Pulling the title down closes the phone sheet.");
        shell.ShowAddFriendSheet(new AddFriendView(shell.AddFriendActions!), new Button(), fullScreen: true);
        await SettleAsync(window);
        Require(shell.TryBack() && !shell.SheetVisible, "System Back closes the phone sheet.");
        shell.AddFriendActions = null;
        shell.SetPreferences(1, false, false);
        window.Width = 1120;
        window.Height = 740;
        await SettleAsync(window);
    }

    private static async Task ExerciseNewPersonAsync(MainWindow window, AppShellView shell, EncryptedVault vault, string? captures)
    {
        byte[] peer = Bytes(3), waiting = Bytes(4);
        foreach (var (id, handle) in new[] { (peer, "jonas"), (waiting, "noor") })
        {
            vault.UpsertContact(new StoredContact(id, new byte[32], handle, handle, FriendTrustState.Pinned, null, null, "fp", null, 1));
            vault.EnsureConversation(new StoredConversation(handle + "-chat", id, RandomNumberGenerator.GetBytes(32), false, false, false, 1700000300));
        }
        vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE contacts SET is_friend=0,is_new_person=1;
                INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,body_text,delivery_state,created_at,is_unread)
                    VALUES('jonas-1','jonas-chat',$peer,$device,1,'text','Hi, is this you?',5,1700000300,0);
                INSERT INTO pending_text_sends(event_id,chat_id,peer_account_id,body_text,reply_to_id,created_at,logical_seq,delivery_state,reason)
                    VALUES('noor-1','noor-chat',$waiting,'Hello Noor',NULL,1700000200,1,$queued,NULL);
                """;
            cmd.Parameters.AddWithValue("$peer", peer);
            cmd.Parameters.AddWithValue("$waiting", waiting);
            cmd.Parameters.AddWithValue("$device", new byte[16]);
            cmd.Parameters.AddWithValue("$queued", (int)MessageDeliveryState.Queued);
            cmd.ExecuteNonQuery();
        });
        await shell.RefreshLocalWorkspaceAsync();
        shell.Navigate(AppRoute.Messages);
        shell.SelectConversation("noor-chat");
        await SettleAsync(window);
        bool Shows(string text) => shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == text);
        Require(Shows("Waiting for noor to come online. Your messages send then.") && Shows("Hello Noor"), "A first message shows at once and says what it waits for.");
        Require(VisibleButton(shell, "Add friend") is null, "The waiting note doesn't compete with Add friend.");
        Capture(window, captures, "first-message-waiting.png");
        shell.SelectConversation("jonas-chat");
        await SettleAsync(window);
        Require(Shows("New") && Shows("jonas isn't in your friends yet."), "Someone new is marked in the list and in their chat.");
        Capture(window, captures, "new-person-chat.png");
        Click(VisibleButton(shell, "Add friend")!);
        await SettleAsync(window);
        var contact = vault.FindContact(peer)!;
        Require(!contact.IsNewPerson && contact.Trust == FriendTrustState.Pinned && !Shows("jonas isn't in your friends yet."),
            "Add friend in the chat adds them and changes nothing else.");
        shell.Navigate(AppRoute.Friends);
        await SettleAsync(window);
        Require(shell.VisibleNames.SequenceEqual(["jonas"]), "Only the added person is in Friends.");
    }

    private static async Task ExerciseDeleteUploadAsync(MainWindow window, AppShellView shell, EncryptedVault vault, string? captures)
    {
        vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO account_meta(id,account_id,handle,display_name,own_device_id,is_approving_device,service_p256_priv,service_p256_pub,
                    mls_sig_priv,mls_sig_pub,archive_writer_priv,archive_writer_pub,wrapped_admin_priv,head_digest,hw_recovery_gen,hw_sequence,
                    hw_deletion_floor,hw_witness_ts,is_retired,is_frozen)
                    VALUES(1,$account,'me','Me',$device,1,$zero,$zero,$zero,$zero,$zero,$zero,NULL,$zero,1,1,0,0,0,0);
                INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,body_text,delivery_state,created_at,is_unread)
                    VALUES('plan','jonas-chat',$account,$device,2,'attachment','plan.pdf',$sent,$now,0);
                INSERT INTO message_attachments(event_id,group_id,manifest,file_name,file_kind,byte_count) VALUES('plan',$zero,$zero,'plan.pdf',0,48000);
                """;
            cmd.Parameters.AddWithValue("$account", Bytes(9));
            cmd.Parameters.AddWithValue("$device", new byte[16]);
            cmd.Parameters.AddWithValue("$zero", new byte[32]);
            cmd.Parameters.AddWithValue("$sent", (int)MessageDeliveryState.Sent);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        });
        var answers = new Queue<string>(["Couldn't reach the service.", ""]);
        shell.DeleteUpload = async (_, eventId, _) =>
        {
            await Task.Yield();
            string answer = answers.Dequeue();
            if (answer.Length == 0) vault.MarkUploadDeleted(eventId);
            return answer;
        };
        await shell.RefreshLocalWorkspaceAsync();
        shell.Navigate(AppRoute.Messages);
        shell.SelectConversation("jonas-chat");
        await SettleAsync(window);
        bool Shows(string text) => shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == text);
        shell.GetVisualDescendants().OfType<Border>().Single(b => b.Tag is MessageEntry { Id: "plan" }).ContextMenu!.Items.OfType<MenuItem>()
            .Single(m => Equals(m.Header, "Info")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await SettleAsync(window);
        Click(VisibleButton(shell, "Delete uploaded file")!);
        await SettleAsync(window);
        Capture(window, captures, "delete-uploaded-file.png");
        Click(VisibleButton(shell, "Delete file")!);
        await SettleAsync(window);
        Require(Shows("Couldn't reach the service.") && VisibleButton(shell, "Try again") is { IsEnabled: true }, "A failed delete says so and can be tried again.");
        Click(VisibleButton(shell, "Try again")!);
        await SettleAsync(window);
        Require(!shell.SheetVisible && Shows("Uploaded file") && Shows("Deleted") && VisibleButton(shell, "Delete uploaded file") is null,
            "Message info shows the upload as deleted.");
    }

    private static async Task ExerciseContactPrivacyAsync(MainWindow window, AppShellView shell, EncryptedVault vault, string? captures)
    {
        // Noor was never added as a friend, so a block must be listed without that.
        vault.SetContactTrust(Bytes(4), FriendTrustState.Blocked, 1700000400);
        bool? findable = true;
        bool? asked = null;
        await shell.RefreshLocalWorkspaceAsync();
        shell.Navigate(AppRoute.Settings);
        shell.SelectSettings(SettingsSection.Privacy);
        await SettleAsync(window);
        var settings = shell.GetVisualDescendants().OfType<SettingsPane>().Single();
        settings.FindableReader = () => findable;
        settings.FindableRequested += value => asked = value;
        shell.RefreshPrivacy();
        await SettleAsync(window);
        ToggleSwitch? Toggle() => shell.GetVisualDescendants().OfType<ToggleSwitch>()
            .SingleOrDefault(t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == "Find me by username");
        bool Shows(string text) => shell.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == text);
        Require(VisibleButton(shell, "Unblock noor") is not null, "Someone blocked without being a friend can still be unblocked.");
        Require(Toggle() is { IsChecked: true, IsEnabled: false } && Shows("Change this on the device you approve other devices with."),
            "A device that can't change it says where to.");
        vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO devices(device_id,label,service_pub,mls_pub,archive_pub,added_at,is_approving) VALUES($device,'This PC',X'',X'',X'',1,1);";
            cmd.Parameters.AddWithValue("$device", new byte[16]);
            cmd.ExecuteNonQuery();
        });
        await shell.RefreshLocalWorkspaceAsync();
        shell.SelectSettings(SettingsSection.Privacy);
        await SettleAsync(window);
        Toggle()!.IsChecked = false;
        Require(asked == false && Toggle()!.IsChecked == true, "The switch waits for the service before it moves.");
        findable = false;
        shell.RefreshPrivacy();
        await SettleAsync(window);
        Require(Toggle()!.IsChecked == false && Shows("Only people with an invite code from you can find you. People you already talk to are not affected."),
            "A hidden account says who can still find it.");
        Capture(window, captures, "settings-find-me.png");
        shell.SetServiceAccess(false, false);
        await SettleAsync(window);
        Require(Toggle() is null, "Offline, the setting isn't offered.");
        shell.SetServiceAccess(true, true);
    }

    private static async Task ExerciseForwardToManyAsync(MainWindow window, AppShellView shell, EncryptedVault vault)
    {
        const int count = 400;
        vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM n WHERE i<$count-1)
                INSERT INTO contacts(account_id,recovery_pub,handle,display_name,trust_state,fingerprint,is_friend,is_new_person,updated_at)
                    SELECT CAST(printf('contact-%024d',i) AS BLOB),zeroblob(32),printf('person%d',i),printf('Person %03d',i),$pinned,'fp',1,0,1 FROM n;
                INSERT INTO conversations(chat_id,peer_account_id,group_id_hex,is_pinned,is_muted,is_archived,last_activity)
                    SELECT handle||'-chat',account_id,hex(account_id),0,0,0,1 FROM contacts WHERE handle LIKE 'person%';
                """;
            cmd.Parameters.AddWithValue("$count", count);
            cmd.Parameters.AddWithValue("$pinned", (int)FriendTrustState.Pinned);
            cmd.ExecuteNonQuery();
        });
        await shell.RefreshLocalWorkspaceAsync();
        shell.SelectConversation("jonas-chat");
        await SettleAsync(window);
        shell.GetVisualDescendants().OfType<Border>().Single(b => b.Tag is MessageEntry { Id: "jonas-1" }).ContextMenu!.Items.OfType<MenuItem>()
            .Single(m => Equals(m.Header, "Forward")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await SettleAsync(window);
        List<Button> Rows() => shell.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b)?.StartsWith("Forward to ", StringComparison.Ordinal) == true).ToList();
        Require(Rows().Count is > 3 and < 40, $"Forwarding only creates the rows near the viewport ({Rows().Count} of {count}).");
        shell.GetVisualDescendants().OfType<TextBox>().Single(t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == "Search contacts").Text = "Person 395";
        await SettleAsync(window);
        Require(Rows().Count == 1, "Searching reaches someone far down the forward list.");
        Click(Rows().Single());
        await SettleAsync(window);
        Require(Rows().Count(r => r.Classes.Contains("active")) == 1 &&
            shell.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && b.IsEnabled && Equals(b.Content, "Forward to Person 395")),
            "One destination is selected and named on the button.");
        shell.CloseSheet();
    }

    private static byte[] Bytes(byte value) => Enumerable.Repeat(value, 32).ToArray();

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static Button? VisibleButton(Visual root, string name) => root.GetVisualDescendants().OfType<Button>()
        .FirstOrDefault(b => b.IsEffectivelyVisible && (AutomationProperties.GetName(b) ?? b.Content as string) == name);
}
