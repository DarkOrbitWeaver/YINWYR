using System.Security.Cryptography;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Yinwyr.Core;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private const string GrantPrefix="YW-MAILBOX-GRANT-2:";
    private const string DirectRequestPrefix="YW-DIRECT-REQUEST-1:";
    private const string DirectResponsePrefix="YW-DIRECT-RESPONSE-1:";
    private const string DeviceRequestPrefix="YW-DIRECT-DEVICE-REQUEST-1:";
    private const string DeviceWelcomePrefix="YW-DIRECT-DEVICE-WELCOME-1:";
    private const string ContactInvitePrefix = "YW-CONTACT-INVITE-2:";
    private const string ContactReplyPrefix = "YW-CONTACT-REPLY-2:";

    private bool CanUseWorkspace()=>!stopped && !stopping && operation is null && locking is null &&
        shell is not null && vault is not null && lifecycle is not null;

    private bool CanUseContacts()=>CanUseWorkspace() && AccountAvailability.CanInviteContacts &&
        lifecycle!.SessionExpiresAtUnixSeconds>DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private void BeginWorkspace(Func<CancellationToken,Task> action, Action? cleanup = null)
    {
        if(!CanUseWorkspace()) { cleanup?.Invoke(); return; }
        Touch();
        ClearLinkPage();
        var cancellation=new CancellationTokenSource();
        operationCancellation=cancellation;
        long generation=fence.CurrentGeneration;
        shell!.SetWorkspaceBusy(true);
        operation=RunWorkspaceAsync(action,cancellation,generation,cleanup);
    }

    // Keep network, secure-connection and identity failures distinguishable for the user.
    private static string DescribeWorkspaceFailure(Exception ex) => ex switch
    {
        OperationCanceledException => "Cancelled.",
        Yinwyr.Core.Transport.ServiceClockException => "Check this device's date and time, then try again.",
        SessionExpiredException => "Your sign-in expired. Sign in again to continue.",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
            "Couldn't make a secure connection to the service. Don't retry on a network you don't trust.",
        HttpRequestException { StatusCode: not null } =>
            "The service didn't accept this action. Check your account and try again.",
        HttpRequestException => "Couldn't reach the service. Your draft is kept; try again when you're online.",
        CryptographicException => "Couldn't verify this contact or account. Check the contact's verification before trying again.",
        _ => "Couldn't confirm the action. Check your connection and account before trying again."
    };

    private async Task RunWorkspaceAsync(Func<CancellationToken,Task> action,CancellationTokenSource cancellation,long generation, Action? cleanup)
    {
        await Task.Yield();
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            if(shell is null || !await shell.FlushDraftsAsync()) throw new IOException("Drafts could not be saved.");
            await action(cancellation.Token);
        }
        catch(Exception ex) when(ex is CryptographicException or IOException or HttpRequestException or
            InvalidOperationException or ArgumentException or InvalidDataException or UnauthorizedAccessException or
            Microsoft.Data.Sqlite.SqliteException or OperationCanceledException or TimeoutException or System.Net.WebSockets.WebSocketException)
        {
            if(fence.IsStillValid(generation) && shell is not null)
            {
                if (ex is HttpRequestException or System.Net.WebSockets.WebSocketException)
                    shell.SetConnectionState(false);
                ClearLinkPage();
                ShowShellContent();
                try{await shell.RefreshLocalWorkspaceAsync();}catch(Exception refresh) when(refresh is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException){}
                shell.ShowOperationError(DescribeWorkspaceFailure(ex));
            }
        }
        finally
        {
            cleanup?.Invoke();
            attachmentPreviewActive = false;
            if (voiceSessionActive)
            {
                voiceSessionActive = false;
                activeVoiceGesture?.Dispose();
                activeVoiceGesture = null;
            }
            if(ReferenceEquals(operationCancellation,cancellation))
            {
                operationCancellation=null;
                operation=null;
            }
            cancellation.Dispose();
            if(fence.IsStillValid(generation))
            {
                shell?.SetWorkspaceBusy(false);
                UpdateServiceAccess();
                ResumePendingCallAction();
                // Whatever the action left queued or unconfirmed is sent again from here.
                KickPendingRetry();
                if (refreshAfterPreview)
                {
                    refreshAfterPreview = false;
                    RefreshWorkspaceAfterBackgroundChange();
                }
            }
        }
    }

    private void ReturnToWorkspace()
    {
        ClearLinkPage();
        ShowShellContent();
        Touch();
    }

    private void ShowConnectContact() => ShowConnectContact("");

    // The search runs beside the operation slot, so the page and the typed name stay put
    // while it runs and whatever it answers.
    private void ShowConnectContact(string prefill)
    {
        if (!CanUseContacts()) return;
        ClearLinkPage();
        var handle = new TextBox { PlaceholderText = "Username", MaxLength = 32, IsUndoEnabled = false, Text = prefill };
        handle.Classes.Add("login");
        TextInputOptions.SetShowSuggestions(handle, false);
        TextInputOptions.SetAutoCapitalization(handle, false);
        AutomationProperties.SetName(handle, "Username");
        var error = ErrorNote();
        var result = new StackPanel { Spacing = 8 };
        AutomationProperties.SetLiveSetting(result, AutomationLiveSetting.Polite);
        var search = Primary("Search");
        var back = Link("Back");
        CancellationTokenSource? running = null;
        Control? page = null;
        var inviteBox = new TextBox { PlaceholderText = "Invite code", MaxLength = 128, IsUndoEnabled = false };
        inviteBox.Classes.Add("login");
        TextInputOptions.SetShowSuggestions(inviteBox, false);
        TextInputOptions.SetAutoCapitalization(inviteBox, false);
        AutomationProperties.SetName(inviteBox, "Invite code");
        var useInvite = Link("Use invite code");
        AutomationProperties.SetName(useInvite, "Use invite code");
        CancellationTokenSource? inviteRunning = null;
        clearLinkPage = () => { running?.Cancel(); inviteRunning?.Cancel(); handle.Text = ""; inviteBox.Text = ""; };

        async void Search()
        {
            if (running is not null) return;
            error.Text = "";
            result.Children.Clear();
            string normalized;
            try { normalized = HandleRules.NormalizeAndValidate(handle.Text ?? ""); }
            catch (ReservedNameException ex) { error.Text = ex.Message; handle.Focus(); return; }
            catch (ArgumentException) { error.Text = "Use 3-32 letters, numbers or underscores."; handle.Focus(); return; }
            if (!CanUseContacts()) { error.Text = "Sign in to add friends."; return; }
            Touch();
            using var cancellation = new CancellationTokenSource();
            running = cancellation;
            long generation = fence.CurrentGeneration;
            search.IsEnabled = false;
            search.Content = "Searching…";
            UsernameSearchResult found;
            try
            {
                byte[] own = ControlChainState.ReplayLog(vault!.LoadControlLog()).AccountId;
                found = await UsernameSearch.RunAsync(token => LookupContactAsync(normalized, token), normalized, own,
                    cancellation.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or
                CryptographicException or Microsoft.Data.Sqlite.SqliteException)
            {
                if (ReferenceEquals(Content, page)) error.Text = "Couldn't read your account. Try again.";
                return;
            }
            finally
            {
                running = null;
                search.IsEnabled = true;
                search.Content = "Search";
            }
            // The page may have been closed, locked or replaced while the request ran.
            if (!fence.IsStillValid(generation) || !ReferenceEquals(Content, page)) return;
            if (found.Status != UsernameSearchStatus.Found)
            {
                error.Text = DescribeUsernameSearch(found, normalized);
                handle.Focus();
                return;
            }
            var lookup = new ContactLookup(found.AccountId!, found.Fingerprint!, found.Handle!);
            var messageFirst = Primary("Send a message");
            AutomationProperties.SetName(messageFirst, "Send a message to @" + found.Handle);
            messageFirst.Click += (_, _) => ShowNewPersonMessage(lookup);
            var addFriend = Primary("Add friend");
            AutomationProperties.SetName(addFriend, "Add friend @" + found.Handle);
            addFriend.Click += (_, _) => ShowContactVerification(lookup);
            result.Children.Add(Note("Found @" + found.Handle
                + ". You can message them right away, or compare safety codes and add them as a friend."));
            result.Children.Add(messageFirst);
            result.Children.Add(addFriend);
            messageFirst.Focus();
        }

        async void UseInvite()
        {
            if (inviteRunning is not null) return;
            error.Text = "";
            string code = (inviteBox.Text ?? "").Trim();
            if (code.Length == 0) { error.Text = "Paste an invite code first."; inviteBox.Focus(); return; }
            if (!CanUseContacts()) { error.Text = "Sign in to message people."; return; }
            Touch();
            using var cancellation = new CancellationTokenSource();
            inviteRunning = cancellation;
            long generation = fence.CurrentGeneration;
            useInvite.IsEnabled = false;
            try
            {
                var resolved = await lifecycle!.ResolveInviteCodeAsync(code, cancellation.Token);
                if (!fence.IsStillValid(generation) || !ReferenceEquals(Content, page)) return;
                ShowNewPersonMessage(new ContactLookup(resolved.AccountId, resolved.RecoveryFingerprint, ""));
            }
            catch (OperationCanceledException) { }
            catch (ArgumentException) { if (ReferenceEquals(Content, page)) error.Text = "That invite code doesn't look right. Paste the full code."; }
            catch (InvalidDataException) { if (ReferenceEquals(Content, page)) error.Text = "That invite code isn't valid, has expired, or was already used up."; }
            catch (Yinwyr.Core.Transport.ServiceBusyException) { if (ReferenceEquals(Content, page)) error.Text = "YINWYR is busy right now. Try again later."; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or CryptographicException or Microsoft.Data.Sqlite.SqliteException)
            {
                if (ReferenceEquals(Content, page)) error.Text = "Couldn't check that invite code. Try again.";
            }
            finally
            {
                inviteRunning = null;
                if (ReferenceEquals(Content, page)) useInvite.IsEnabled = true;
            }
        }
        useInvite.Click += (_, _) => UseInvite();
        inviteBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; UseInvite(); } };

        search.Click += (_, _) => Search();
        handle.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Search(); } };
        back.Click += (_, _) => ReturnToWorkspace();
        page = Page("Add friend", "Search by username to find someone on YINWYR.", handle, error, result, search, Note("Or paste an invite code someone sent you."), inviteBox, useInvite, back);
        Content = page;
        handle.Focus();
        Touch();
    }

    internal static string DescribeUsernameSearch(UsernameSearchResult result, string handle) => result.Status switch
    {
        UsernameSearchStatus.NotFound => "No account found with that username.",
        UsernameSearchStatus.OwnAccount => "That is your own username.",
        UsernameSearchStatus.Closed => "That account has been closed.",
        UsernameSearchStatus.Offline => "Couldn't reach YINWYR. Check your connection and try again.",
        UsernameSearchStatus.InsecureConnection =>
            "Couldn't make a secure connection to the service. Don't retry on a network you don't trust.",
        UsernameSearchStatus.RateLimited when result.RetryAfterSeconds is > 3600 =>
            "Too many searches today. Try again tomorrow.",
        UsernameSearchStatus.RateLimited => "Too many searches. Wait a minute and try again.",
        UsernameSearchStatus.Busy => "YINWYR is busy right now. Try again later.",
        UsernameSearchStatus.InvalidResponse =>
            $"The answer for @{handle} didn't pass the identity check, so it wasn't used.",
        _ => "The service couldn't complete the search. Try again."
    };

    private sealed record ContactLookup(byte[] AccountId, byte[] Fingerprint, string Handle);

    private async Task<IReadOnlyList<byte[]>> LookupContactAsync(string normalized, CancellationToken ct)
    {
        if (origin is null) throw new CryptographicException("Account service unavailable.");
        using var wire = CreateWire();
        return await wire.LookupControlLogAsync(null, normalized, ct).ConfigureAwait(false);
    }

    // Message-first flow for someone who is not a friend yet. The first
    // message carries the group setup; no safety-code comparison is required,
    // and they can still be added as a friend later from their profile.
    private void ShowNewPersonMessage(ContactLookup found)
    {
        if (!CanUseContacts()) return;
        ClearLinkPage();
        string display = found.Handle.Length > 0 ? "@" + found.Handle : "this person";
        var bodyBox = new TextBox
        {
            PlaceholderText = $"Message {display}\u2026",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 96,
            MaxLength = 8192, // AuthenticatedAppEvent.MaxBodyUtf8Bytes
            IsUndoEnabled = false
        };
        bodyBox.Classes.Add("login");
        TextInputOptions.SetShowSuggestions(bodyBox, false);
        TextInputOptions.SetAutoCapitalization(bodyBox, true);
        AutomationProperties.SetName(bodyBox, "Message to " + display);
        var error = ErrorNote();
        var send = Primary("Send message");
        var back = Link("Back");
        clearLinkPage = () => bodyBox.Text = "";
        send.Click += (_, _) =>
        {
            string text = MessageText.Normalize(bodyBox.Text ?? "");
            if (text.Length == 0) { error.Text = "Write a message first."; bodyBox.Focus(); return; }
            byte[] id = found.AccountId.ToArray();
            byte[] fingerprint = found.Fingerprint.ToArray();
            BeginWorkspace(async ct =>
            {
                await lifecycle!.IntroduceToAsync(id, fingerprint, text, ct);
                // Top up our uploaded KeyPackage stock in the background; the
                // next introduction retries if this fails.
                _ = Task.Run(async () =>
                {
                    try { await lifecycle!.ReplenishKeyPackagesAsync().ConfigureAwait(false); }
                    catch (Exception) { /* best-effort stock-keeping */ }
                });
                ct.ThrowIfCancellationRequested();
                await shell!.RefreshLocalWorkspaceAsync();
                var chat = vault!.BuildWorkspaceSnapshot(false, true, summariesOnly: true).Conversations
                    .FirstOrDefault(c => c.PeerAccountId is not null &&
                        string.Equals(c.PeerAccountId, Convert.ToHexString(id), StringComparison.OrdinalIgnoreCase));
                if (chat is not null) shell.SelectConversation(chat.Id);
                else ReturnToWorkspace();
            });
        };
        back.Click += (_, _) => ShowConnectContact(found.Handle);
        Content = Page($"Message {display}",
            "This starts a private conversation. They can reply right away; add them as a friend later from their profile.",
            bodyBox, error, send, back);
        bodyBox.Focus();
        Touch();
    }

    private void ShowContactVerification(ContactLookup found)
    {
        if (vault is null) return;
        ClearLinkPage();
        var own = ControlChainState.ReplayLog(vault.LoadControlLog());
        var ownCode = TransferField("Your safety code",
            Convert.ToHexString(RecoveryKeyCodec.ComputeRootFingerprint(own.RecoveryPublicKey)), true, 64);
        var peerCode = TransferField($"@{found.Handle}'s safety code",
            Convert.ToHexString(found.Fingerprint), true, 64);
        var check = ConfirmCheck($"I compared both full safety codes with @{found.Handle} directly.");
        var error = ErrorNote();
        check.Click += (_, _) => { if (check.IsChecked == true) error.Text = ""; };
        var verify = Primary("Add friend");
        var back = Link("Back");
        clearLinkPage = () => { ownCode.Text = peerCode.Text = ""; check.IsChecked = false; };
        verify.Click += (_, _) =>
        {
            if (check.IsChecked != true) { error.Text = "Compare both full safety codes first."; return; }
            byte[] id = found.AccountId.ToArray();
            byte[] fingerprint = found.Fingerprint.ToArray();
            BeginWorkspace(async ct =>
            {
                await lifecycle!.VerifyContactAsync(id, fingerprint, ct);
                ct.ThrowIfCancellationRequested();
                await shell!.RefreshLocalWorkspaceAsync();
                ShowContactSetupCore(id);
            });
        };
        back.Click += (_, _) => ShowConnectContact(found.Handle);
        Content = Page("Verify @" + found.Handle,
            "Compare these full safety codes in person or over a channel you already trust.",
            Note("Your safety code"), ownCode, Note($"@{found.Handle}'s safety code"), peerCode,
            check, error, verify, back);
        Touch();
    }

    // "Add friend" in a new person's profile: promote the pinned identity to
    // a verified friend. The chat (if any) stays; no new handshake is needed.
    internal void AddFriendFromInspector(string friendId)
    {
        if (vault is null || lifecycle is null || shell is null) return;
        byte[] id;
        try { id = Convert.FromHexString(friendId); }
        catch (FormatException) { return; }
        var contact = vault.FindContact(id);
        if (contact is null || !contact.IsNewPerson) return;
        byte[] fingerprint;
        try { fingerprint = Convert.FromHexString(contact.VerificationFingerprint); }
        catch (FormatException) { return; }
        BeginWorkspace(async ct =>
        {
            await lifecycle.VerifyContactAsync(id, fingerprint, ct);
            ct.ThrowIfCancellationRequested();
            await shell.RefreshLocalWorkspaceAsync();
            var conv = vault.BuildWorkspaceSnapshot(false, true, summariesOnly: true).Conversations
                .FirstOrDefault(c => c.PeerAccountId is not null &&
                    string.Equals(c.PeerAccountId, Convert.ToHexString(id), StringComparison.OrdinalIgnoreCase));
            if (conv is not null) shell.SelectConversation(conv.Id);
        });
    }

    private void ShowContactSetup(string peerId)
    {
        if(!CanUseContacts()||!TryHex(peerId,32,out var id))return;
        ShowChatDevices(id);
    }

    // Chat settings page for a direct chat: reconnect and device admission live here,
    // never in the connect flow. A friend with no chat yet falls through to connect.
    private void ShowChatDevices(byte[] peerId)
    {
        if (vault is null || lifecycle is null || shell is null) return;
        ClearLinkPage();
        var contact = vault.FindContact(peerId);
        if (contact?.Trust != FriendTrustState.Verified) { ReturnToWorkspace(); return; }
        var chat = vault.BuildWorkspaceSnapshot(false, true, summariesOnly: true).Conversations.FirstOrDefault(c =>
            !c.IsArchived && c.PeerAccountId is not null &&
            string.Equals(c.PeerAccountId, Convert.ToHexString(peerId), StringComparison.OrdinalIgnoreCase));
        if (chat is null) { ShowContactSetupCore(peerId); return; }
        vault.ClearPendingContactLink(peerId);
        var own = ControlChainState.ReplayLog(vault.LoadControlLog());
        ShowEstablishedContactOptions(peerId, contact.DisplayName, contact.Handle, own, chat.Id);
    }

    private void ShowContactSetupCore(byte[] peerId)
    {
        if (vault is null || lifecycle is null || shell is null) return;
        ClearLinkPage();
        var contact = vault.FindContact(peerId);
        if (contact?.Trust != FriendTrustState.Verified) { ReturnToWorkspace(); return; }
        if (vault.ReadPendingContactLink(peerId) is not null) { ShowConnect(peerId, contact.DisplayName, contact.Handle); return; }
        var chat = vault.BuildWorkspaceSnapshot(false, true, summariesOnly: true).Conversations.FirstOrDefault(c =>
            !c.IsArchived && c.PeerAccountId is not null &&
            string.Equals(c.PeerAccountId, Convert.ToHexString(peerId), StringComparison.OrdinalIgnoreCase));
        if (chat is not null)
        {
            // Already connected: finish here and open the chat instead of showing connect or device settings.
            vault.ClearPendingContactLink(peerId);
            ReturnToWorkspace();
            shell?.SelectConversation(chat.Id);
            return;
        }
        ShowConnect(peerId, contact.DisplayName, contact.Handle);
    }

    // One connect screen for both people: share the code at the top and paste the code the
    // other person sends back. The account IDs decide which code comes first.
    private void ShowConnect(byte[] peerId, string displayName, string handle)
    {
        if (vault is null || lifecycle is null || shell is null) return;
        ClearLinkPage();
        var own = ControlChainState.ReplayLog(vault.LoadControlLog());
        bool acceptor = PairingCeremony.ShouldCreateCanonicalGroup(own.AccountId, peerId);
        var pending = vault.ReadPendingContactLink(peerId);
        bool replyReady = pending?.ReplyReady == true;
        bool hasInvite = pending is { ReplyReady: false };
        var page = new List<Control>();
        TextBox? codeField = null;
        var createDiscoveryInvite = Link("Create a new invite code");
        createDiscoveryInvite.Click += (_, _) => BeginWorkspace(async ct =>
        {
            string code = await lifecycle!.CreateInviteCodeAsync(7, 1, ct);
            ct.ThrowIfCancellationRequested();
            ClearLinkPage();
            var field = TransferField("New invite code", code, true, 200);
            var done = Primary("Done");
            done.Click += (_, _) => ReturnToWorkspace();
            Content = Page("New invite code",
                "Send this code to someone. It expires in 7 days and can be used once. They can find you with it even if "
                + "your username is set to invite-only.",
                field, done);
            Touch();
        });
        if (pending is not null)
        {
            page.Add(Note(replyReady ? "Your reply code" : "Your invite code"));
            codeField = TransferField(replyReady ? "Reply code" : "Invite code", pending.Code, true, 200_000);
            page.Add(codeField);
            page.Add(createDiscoveryInvite);
        }
        else if (!acceptor)
        {
            var create = Primary("Create invite code");
            create.Click += (_, _) => BeginWorkspace(async ct =>
            {
                byte[] grant = await lifecycle!.IssueMailboxGrantAsync(peerId, ct: ct);
                byte[] request = await lifecycle.CreateDirectConversationRequestAsync(peerId, ct);
                string code;
                try { code = PackTransfer(ContactInvitePrefix, GrantPrefix, grant, DirectRequestPrefix, request); }
                finally { CryptographicOperations.ZeroMemory(grant); CryptographicOperations.ZeroMemory(request); }
                ct.ThrowIfCancellationRequested();
                vault!.SavePendingContactLink(peerId, replyReady: false, code, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                ShowConnect(peerId, displayName, handle);
            });
            page.Add(create);
            page.Add(createDiscoveryInvite);
            var createBack = Link("Back");
            createBack.Click += (_, _) => { ClearLinkPage(); ReturnToWorkspace(); };
            page.Add(createBack);
            Content = Page("Connect " + displayName,
                $"Create an invite code for @{handle}, send it to them, then paste their reply below.", [.. page]);
            Touch();
            return;
        }
        else
        {
            page.Add(Note("Paste their invite code below. Your reply code will appear here."));
            page.Add(createDiscoveryInvite);
        }
        var back = Link("Back");
        if (replyReady)
        {
            clearLinkPage = () => { if (codeField is not null) codeField.Text = ""; };
            var done = Primary("Done");
            done.Click += (_, _) => { vault.ClearPendingContactLink(peerId); ClearLinkPage(); ReturnToWorkspace(); };
            back.Click += (_, _) => { ClearLinkPage(); ReturnToWorkspace(); };
            page.Add(done);
            page.Add(back);
            Content = Page("Connect " + displayName,
                $"Send your reply code to @{handle}. They will finish connecting. The reply stays saved until you tap Done.", [.. page]);
            Touch();
            return;
        }
        var input = TransferField("Paste code from @" + handle, "", false, 200_000);
        var check = ConfirmCheck($"I received this code directly from @{handle}.");
        var error = ErrorNote();
        check.Click += (_, _) => { if (check.IsChecked == true) error.Text = ""; };
        var paste = Primary(acceptor ? "Create reply code" : "Finish connection");
        clearLinkPage = () => { if (codeField is not null) codeField.Text = ""; input.Text = ""; check.IsChecked = false; };
        paste.Click += (_, _) =>
        {
            string codeText = (input.Text ?? "").Trim();
            if (codeText.Length == 0) { error.Text = "Paste the code they sent you."; input.Focus(); return; }
            if (acceptor)
            {
                if (!UnpackTransfer(codeText, ContactInvitePrefix, GrantPrefix, 4096, out var grant, DirectRequestPrefix, 128 * 1024, out var request))
                {
                    error.Text = codeText.StartsWith(ContactReplyPrefix, StringComparison.Ordinal)
                        ? "That is a reply code. Ask @" + handle + " for the invite code."
                        : "Paste the complete invite code they sent you.";
                    input.Focus();
                    return;
                }
                if (check.IsChecked != true)
                {
                    CryptographicOperations.ZeroMemory(grant); CryptographicOperations.ZeroMemory(request);
                    error.Text = "Confirm where the invite came from.";
                    return;
                }
                BeginWorkspace(async ct =>
                {
                    string code;
                    try
                    {
                        await lifecycle!.AcceptMailboxGrantAsync(peerId, grant, ct);
                        byte[] response = await lifecycle.AcceptDirectConversationRequestAsync(peerId, request, ct);
                        byte[] ownGrant = await lifecycle.IssueMailboxGrantAsync(peerId, ct: ct);
                        try { code = PackTransfer(ContactReplyPrefix, GrantPrefix, ownGrant, DirectResponsePrefix, response); }
                        finally { CryptographicOperations.ZeroMemory(ownGrant); CryptographicOperations.ZeroMemory(response); }
                    }
                    finally { CryptographicOperations.ZeroMemory(grant); CryptographicOperations.ZeroMemory(request); }
                    ct.ThrowIfCancellationRequested();
                    vault!.SavePendingContactLink(peerId, replyReady: true, code, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    await shell!.RefreshLocalWorkspaceAsync();
                    ShowConnect(peerId, displayName, handle);
                });
                return;
            }
            if (!UnpackTransfer(codeText, ContactReplyPrefix, GrantPrefix, 4096, out var replyGrant, DirectResponsePrefix, 128 * 1024, out var response2))
            {
                error.Text = codeText.StartsWith(ContactInvitePrefix, StringComparison.Ordinal)
                    ? "That is an invite code. Create an invite code and send it to @" + handle + "."
                    : "Paste the complete reply code they sent you.";
                input.Focus();
                return;
            }
            if (check.IsChecked != true)
            {
                CryptographicOperations.ZeroMemory(replyGrant); CryptographicOperations.ZeroMemory(response2);
                error.Text = "Confirm where the reply came from.";
                return;
            }
            BeginWorkspace(async ct =>
            {
                try
                {
                    await lifecycle!.AcceptMailboxGrantAsync(peerId, replyGrant, ct);
                    await lifecycle.CompleteDirectConversationAsync(peerId, response2, ct);
                }
                finally { CryptographicOperations.ZeroMemory(replyGrant); CryptographicOperations.ZeroMemory(response2); }
                ct.ThrowIfCancellationRequested();
                vault!.ClearPendingContactLink(peerId);
                await shell!.RefreshLocalWorkspaceAsync();
                ReturnToWorkspace();
            });
        };
        back.Click += (_, _) => { ClearLinkPage(); ReturnToWorkspace(); };
        page.Add(Note("Paste their code"));
        page.Add(input);
        page.Add(check);
        page.Add(error);
        page.Add(paste);
        page.Add(back);
        string description = hasInvite
            ? $"Send your invite code to @{handle}. After they accept, paste their reply below. The invite stays saved until you finish."
            : $"Paste the invite code @{handle} sent you below. You will get one reply code to send back.";
        Content = Page("Connect " + displayName, description, [.. page]);
        Touch();
    }

    private void ShowEstablishedContactOptions(byte[] peerId, string displayName, string handle, ControlChainState own, string chatId)
    {
        ClearLinkPage();
        var open = Primary("Open chat");
        open.Click += (_, _) =>
        {
            ClearLinkPage();
            ReturnToWorkspace();
            shell?.SelectConversation(chatId);
        };
        var repair = new Button { Content = "Reconnect chat" };
        repair.Classes.Add("secondary");
        repair.Click += (_, _) => BeginWorkspace(async ct =>
        {
            await lifecycle!.RepairDirectGroupAsync(peerId, ct);
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
            ReturnToWorkspace();
        });
        var controls = new List<Control> { open, repair };
        if (own.ActiveDevices.Count > 1)
        {
            var devices = new StackPanel { Spacing = 8 };
            var admit = new Button { Content = "Admit another device" };
            admit.Classes.Add("secondary");
            admit.Click += (_, _) => ShowImportContactRecord(peerId, "Admit a device", DeviceRequestPrefix, 128 * 1024,
                "Import a request addressed to this installation from another device of your account. This changes future conversation membership; it does not transfer history.", async (record, ct) =>
                {
                    byte[] response = await lifecycle!.AcceptDirectDeviceRequestAsync(peerId, record, ct);
                    ct.ThrowIfCancellationRequested();
                    await shell!.RefreshLocalWorkspaceAsync();
                    ShowContactRecord(peerId, "Code for your other device", DeviceWelcomePrefix, response,
                        "Enter this code on that device only.");
                });
            var join = new Button { Content = "Join this chat on another device" };
            join.Classes.Add("secondary");
            join.Click += (_, _) => ShowConversationDeviceRequest(peerId);
            var finish = new Button { Content = "Finish connecting this device" };
            finish.Classes.Add("secondary");
            finish.Click += (_, _) => ShowImportContactRecord(peerId, "Join conversation", DeviceWelcomePrefix, 128 * 1024,
                "Enter the code from your other device.", async (record, ct) =>
                {
                    await lifecycle!.CompleteDirectDeviceAdmissionAsync(peerId, record, ct);
                    ct.ThrowIfCancellationRequested();
                    await shell!.RefreshLocalWorkspaceAsync();
                    ReturnToWorkspace();
                });
            devices.Children.Add(admit);
            devices.Children.Add(join);
            devices.Children.Add(finish);
            controls.Add(new Expander { Header = "Other devices", Content = devices });
        }
        var importGrant = new Button { Content = "Enter a new code from @" + handle };
        importGrant.Classes.Add("secondary");
        importGrant.Click += (_, _) => ShowImportContactRecord(peerId, "New code from @" + handle, GrantPrefix, 4096,
            "Paste the new code they sent you after unblocking. It replaces the old mailbox code for this device.",
            async (record, ct) =>
            {
                await lifecycle!.AcceptMailboxGrantAsync(peerId, record, ct);
                ct.ThrowIfCancellationRequested();
                await shell!.RefreshLocalWorkspaceAsync();
                ReturnToWorkspace();
            });
        controls.Add(importGrant);
        var back = Link("Back");
        back.Click += (_, _) => ReturnToWorkspace();
        Content = Page("Your devices in this chat", "For your chat with " + displayName + ".", [.. controls, back]);
        Touch();
    }

    private void ShowConversationDeviceRequest(byte[] peerId)
    {
        if(vault is null||lifecycle is null||shell is null)return;
        ClearLinkPage();
        var chain=ControlChainState.ReplayLog(vault.LoadControlLog());
        var current=vault.BuildWorkspaceSnapshot(false,true,summariesOnly:true).Devices.SingleOrDefault(d=>d.IsCurrentDevice);
        if(current is null || !TryHex(current.Id,16,out var ownDevice)){ReturnToWorkspace();return;}
        var devices=chain.ActiveDevices.Where(d=>!d.DeviceId.AsSpan().SequenceEqual(ownDevice)).ToArray();
        var choices=new ComboBox { ItemsSource=devices.Select(d=>d.Label+" · "+Convert.ToHexString(d.DeviceId)).ToArray() };
        var error=ErrorNote();
        var next=Primary("Continue");
        var back=Link("Back");
        next.Click+=(_,_) =>
        {
            int selected=choices.SelectedIndex;
            if(selected<0||selected>=devices.Length){error.Text="Select the device that already has this conversation.";return;}
            byte[] target=devices[selected].DeviceId.ToArray();
            BeginWorkspace(async ct=>
            {
                byte[] request=await lifecycle.CreateDirectDeviceRequestAsync(peerId,target,ct);
                ct.ThrowIfCancellationRequested();
                ShowContactRecord(peerId,"Conversation device request",DeviceRequestPrefix,request,
                    "Transfer this request only to the selected installation. Import its Welcome here after it confirms the ordered change.");
            });
        };
        back.Click+=(_,_)=>ShowChatDevices(peerId);
        clearLinkPage=()=>{choices.ItemsSource=null;choices.SelectedIndex=-1;};
        Content=Page("Join existing conversation","Choose a device that has this chat. Both devices must verify the contact. This will not restore older messages.",choices,error,next,back);
        Touch();
    }

    private void ShowContactRecord(byte[] peerId,string title,string prefix,byte[] record,string description)
    {
        ClearLinkPage();
        var field=TransferField(title,prefix+Convert.ToBase64String(record),true,180_000);
        var back=Link("Back");
        clearLinkPage=()=>field.Text="";
        back.Click+=(_,_)=>ShowChatDevices(peerId);
        Content=Page(title,description,field,back);
        Touch();
    }

    private void ShowImportContactRecord(byte[] peerId,string title,string prefix,int maxBytes,string description,
        Func<byte[],CancellationToken,Task> accept)
    {
        ClearLinkPage();
        var field=TransferField(title,"",false,180_000);
        var check=ConfirmCheck("I received this exact code through a channel I already trust.");
        var error=ErrorNote();
        var next=Primary("Continue");
        var back=Link("Back");
        clearLinkPage=()=>{field.Text="";check.IsChecked=false;};
        next.Click+=(_,_) =>
        {
            if(check.IsChecked!=true){error.Text="Confirm where the code came from.";return;}
            byte[]? record=ParseTransfer(field.Text,prefix,maxBytes);
            if(record is null){error.Text="Enter the full code.";return;}
            BeginWorkspace(async ct=>
            {
                try{await accept(record,ct);}
                finally{CryptographicOperations.ZeroMemory(record);}
            });
        };
        back.Click+=(_,_)=>ShowChatDevices(peerId);
        Content=Page(title,description,field,check,error,next,back);
        Touch();
    }

    private void RequestSendText(string peerId,string chatId,string body,string? replyId,long draftRevision)
    {
        if(stopped||stopping||locking is not null||shell is null||vault is null||lifecycle is null)return;
        body=MessageText.Normalize(body);
        if(body.Length==0)return;
        byte[] peer=[];
        bool saved=vault.IsSavedConversation(chatId);
        if(!saved&&(signInNeeded||!AccountAvailability.CanSendMessages||!TryHex(peerId,32,out peer)))return;
        // Until the composer clears, another tap on Send carries the same draft revision.
        if(draftRevision>0)
        {
            if(sentDrafts.TryGetValue(chatId,out long sent)&&sent==draftRevision)return;
            sentDrafts[chatId]=draftRevision;
        }
        _=SendTextAsync(shell,lifecycle,vault,saved?null:peer,chatId,body,replyId,draftRevision);
    }

    private void ForgetSentDraft(string chatId,long draftRevision)
    {
        if(draftRevision>0&&sentDrafts.TryGetValue(chatId,out long sent)&&sent==draftRevision) sentDrafts.Remove(chatId);
    }

    // Runs beside the operation slot, so an upload, an open photo or an earlier send can't swallow a text.
    // No peer means Saved messages.
    private async Task SendTextAsync(AppShellView workspace,AccountLifecycle owner,EncryptedVault store,byte[]? peer,
        string chatId,string body,string? replyId,long draftRevision)
    {
        body=MessageText.Normalize(body);
        if(body.Length==0)return;
        Touch();
        long generation=fence.CurrentGeneration;
        bool Current()=>fence.IsStillValid(generation)&&ReferenceEquals(workspace,shell);
        void ShowStored()
        {
            if(!Current())return;
            workspace.CompleteReply(chatId,replyId);
            RefreshWorkspaceAfterBackgroundChange();
        }
        try
        {
            if(!await workspace.FlushDraftsAsync()) throw new IOException("Drafts could not be saved.");
            if(peer is null)
            {
                long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                await Task.Run(()=>store.AppendSavedText(chatId,body,replyId,now,draftRevision));
                ShowStored();
                return;
            }
            var result=await owner.SendDirectTextAsync(peer,body,replyId,default,chatId,draftRevision,
                stored:()=>Avalonia.Threading.Dispatcher.UIThread.Post(ShowStored));
            if(!Current())return;
            if(result.State is MessageDeliveryState.Queued or MessageDeliveryState.Uncertain)
            {
                workspace.SetConnectionState(false);
                // An older message may have made the retry loop wait minutes.
                KickPendingRetry(restart: true);
            }
            else if(result.State is MessageDeliveryState.Sent or MessageDeliveryState.Delivered) workspace.SetConnectionState(true);
            RefreshWorkspaceAfterBackgroundChange();
            if(result.EventId.Length==0 && result.State is MessageDeliveryState.Failed)
            {
                ForgetSentDraft(chatId,draftRevision);
                workspace.ShowOperationError(result.ErrorMessage??"Couldn't save the message. Your draft is still here.");
            }
            else if(result.State is MessageDeliveryState.Failed or MessageDeliveryState.Uncertain)
                workspace.ShowOperationError(result.State==MessageDeliveryState.Uncertain
                    ?"Not confirmed yet. It will be sent again."
                    :result.ErrorMessage??"The service didn't accept this message. It was not delivered.");
        }
        catch(Exception ex) when(ex is CryptographicException or IOException or HttpRequestException or
            InvalidOperationException or ArgumentException or InvalidDataException or UnauthorizedAccessException or
            Microsoft.Data.Sqlite.SqliteException or OperationCanceledException or TimeoutException or System.Net.WebSockets.WebSocketException)
        {
            if(!Current())return;
            ForgetSentDraft(chatId,draftRevision);
            RefreshWorkspaceAfterBackgroundChange();
            workspace.ShowOperationError(DescribeWorkspaceFailure(ex));
        }
        finally { if(Current()) KickPendingRetry(); }
    }

    private void RequestSendReaction(string peerId,string chatId,string messageId,string glyph)
    {
        if(!CanUseWorkspace()||vault!.IsSavedConversation(chatId)||!AccountAvailability.CanSendMessages||!TryHex(peerId,32,out var id))return;
        BeginWorkspace(async ct=>
        {
            var result=await lifecycle!.SendDirectReactionAsync(id,chatId,messageId,glyph,ct);
            ct.ThrowIfCancellationRequested();
            if (result.State == MessageDeliveryState.Queued)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => shell?.SetConnectionState(false));
            else if (result.EventId.Length != 0 && result.State is MessageDeliveryState.Sent or MessageDeliveryState.Delivered)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => shell?.SetConnectionState(true));
            await shell!.RefreshLocalWorkspaceAsync();
            if(result.EventId.Length==0 || result.State is MessageDeliveryState.Failed or MessageDeliveryState.Uncertain)
                shell.ShowOperationError(result.ErrorMessage??"Couldn't confirm the reaction.");
        });
    }

    private void RequestCancelPendingSend(string chatId, string? peerId, string eventId)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendMessages) return;
        BeginWorkspace(async ct =>
        {
            await lifecycle!.CancelPendingTextSendAsync(chatId, eventId, ct);
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
        });
    }

    private void RequestRetryPendingSend(string chatId, string? peerId, string eventId)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendMessages || !TryHex(peerId ?? "", 32, out var peer)) return;
        BeginWorkspace(async ct =>
        {
            bool reset = await lifecycle!.RetryPendingTextSendAsync(chatId, eventId, ct);
            if (reset)
            {
                bool offline = false;
                try { await lifecycle.ReceiveDirectMessagesAsync(peer, ct); }
                catch (Exception ex) when ((ex is HttpRequestException or IOException or System.Net.WebSockets.WebSocketException) ||
                    (ex is OperationCanceledException && !ct.IsCancellationRequested)) { offline = true; }
                if (offline)
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => shell?.SetConnectionState(false));
            }
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
        });
    }

    private async Task<bool> SynchronizeOwnDevicesAsync(CancellationToken ct)
    {
        try{return await lifecycle!.SynchronizeSiblingGrantsAsync(ct);}
        catch(Exception ex) when(ex is HttpRequestException or IOException && ex is not InvalidDataException)
        {return false;}
    }

    private void ShowBlockContact(string peerId)
    {
        if(!CanUseWorkspace()||!AccountAvailability.CanInviteContacts||!TryHex(peerId,32,out var id))return;
        var contact=vault!.FindContact(id);
        if(contact is null)return;
        var confirm=Primary("Block");
        var cancel=Link("Cancel");
        confirm.Click+=(_,_)=>BeginWorkspace(async ct=>
        {
            await lifecycle!.BlockContactAsync(id,ct);
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
            ReturnToWorkspace();
        });
        cancel.Click+=(_,_)=>ReturnToWorkspace();
        Content=Page("Block "+contact.DisplayName+"?","Blocks new messages on this device. Other devices and existing copies are not affected.",confirm,cancel);
        Touch();
    }

    private void ShowUnblockContact(string peerId)
    {
        if(!CanUseWorkspace()||!AccountAvailability.CanInviteContacts||!TryHex(peerId,32,out var id))return;
        var contact=vault!.FindContact(id);
        if(contact is null||contact.Trust!=FriendTrustState.Blocked)return;
        var confirm=Primary("Unblock");
        var cancel=Link("Cancel");
        confirm.Click+=(_,_)=>BeginWorkspace(async ct=>
        {
            byte[] grant=await lifecycle!.UnblockContactAsync(id,ct);
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
            ShowUnblockGrantPage(contact.DisplayName,contact.Handle,grant);
        });
        cancel.Click+=(_,_)=>ReturnToWorkspace();
        Content=Page("Unblock "+contact.DisplayName+"?",
            "Messages can resume after the pinned identity is checked again. Existing chats stay here.",confirm,cancel);
        Touch();
    }

    private void ShowUnblockGrantPage(string displayName,string handle,byte[] grant)
    {
        ClearLinkPage();
        string code=GrantPrefix+Convert.ToBase64String(grant);
        CryptographicOperations.ZeroMemory(grant);
        var field=TransferField("Code for @"+handle,code,true,16_000);
        var done=Primary("Done");
        var back=Link("Back");
        clearLinkPage=()=>field.Text="";
        done.Click+=(_,_)=>{ClearLinkPage();ReturnToWorkspace();};
        back.Click+=(_,_)=>{ClearLinkPage();ReturnToWorkspace();};
        Content=Page("Send this code to @"+handle,
            "You unblocked "+displayName+" on this device. Send this code to @"+handle+" so they can message you again.",field,done,back);
        Touch();
    }

    private static string PackTransfer(string bundlePrefix, string firstPrefix, byte[] first,
        string secondPrefix, byte[] second) =>
        bundlePrefix + firstPrefix + Convert.ToBase64String(first) + "\n" + secondPrefix + Convert.ToBase64String(second);

    private static bool UnpackTransfer(string? text, string bundlePrefix, string firstPrefix, int firstMax,
        out byte[] first, string secondPrefix, int secondMax, out byte[] second)
    {
        first = []; second = [];
        text = text?.Trim();
        if (text is null || !text.StartsWith(bundlePrefix, StringComparison.Ordinal)) return false;
        int split = text.IndexOf('\n', bundlePrefix.Length);
        if (split < 0) return false;
        byte[]? one = ParseTransfer(text[bundlePrefix.Length..split], firstPrefix, firstMax);
        byte[]? two = ParseTransfer(text[(split + 1)..], secondPrefix, secondMax);
        if (one is null || two is null)
        {
            if (one is not null) CryptographicOperations.ZeroMemory(one);
            if (two is not null) CryptographicOperations.ZeroMemory(two);
            return false;
        }
        first = one; second = two;
        return true;
    }

    private static bool TryHex(string? value,int size,out byte[] bytes)
    {
        bytes=[];
        try{bytes=Convert.FromHexString(value?.Trim()??"");return bytes.Length==size;}
        catch(FormatException){return false;}
    }
}
