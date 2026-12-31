using System.Security.Cryptography;
using Avalonia.Automation;
using Avalonia.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private const string DeviceRequestPrefix="YW-DIRECT-DEVICE-REQUEST-1:";
    private const string DeviceWelcomePrefix="YW-DIRECT-DEVICE-WELCOME-1:";

    private bool CanUseWorkspace()=>!stopped && !stopping && operation is null && locking is null &&
        shell is not null && vault is not null && lifecycle is not null;

    private bool CanUseContacts()=>CanUseWorkspace() && CanFindPeople();

    // Lookups run beside the operation slot, so an upload in progress doesn't stop them.
    private bool CanFindPeople()=>AccountAvailability.CanInviteContacts && HasServiceSession();

    private bool HasServiceSession()=>!stopped && !stopping && locking is null && shell is not null && vault is not null &&
        lifecycle?.SessionExpiresAtUnixSeconds>DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private void BeginWorkspace(Func<CancellationToken,Task> action, Action? cleanup = null,
        Func<Exception, string>? describeFailure = null)
    {
        if(pinLocked || platformContentHidden || !CanUseWorkspace()) { cleanup?.Invoke(); return; }
        Touch();
        ClearLinkPage();
        var cancellation=new CancellationTokenSource();
        operationCancellation=cancellation;
        long generation=fence.CurrentGeneration;
        shell!.SetWorkspaceBusy(true);
        operation=RunWorkspaceAsync(action,cancellation,generation,cleanup,describeFailure);
    }

    // Keep network, secure-connection and identity failures distinguishable for the user.
    private static string DescribeWorkspaceFailure(Exception ex) => ex switch
    {
        OperationCanceledException => "Cancelled.",
        LocalProfileException => ex.Message,
        ScreenProtectionException => ex.Message,
        DeviceVerificationUnavailableException => ex.Message,
        Yinwyr.Core.Transport.ServiceClockException => "Check this device's date and time, then try again.",
        SessionExpiredException => "Your sign-in expired. Sign in again to continue.",
        Yinwyr.Core.Transport.GroupOrderingDisabledException => "The service isn't handling device changes right now, and this chat needs them. Your message is kept.",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
            "Couldn't make a secure connection to the service. Don't retry on a network you don't trust.",
        Yinwyr.Core.Transport.ServiceBusyException => "YINWYR is busy right now. Try again later.",
        HttpRequestException { StatusCode: not null } =>
            "The service didn't accept this action. Check your account and try again.",
        HttpRequestException => "Couldn't reach the service. Your draft is kept; try again when you're online.",
        CryptographicException => "Couldn't confirm this person's or this account's identity, so nothing was sent.",
        _ => "Couldn't confirm the action. Check your connection and account before trying again."
    };

    private async Task RunWorkspaceAsync(Func<CancellationToken,Task> action,CancellationTokenSource cancellation,
        long generation, Action? cleanup, Func<Exception, string>? describeFailure)
    {
        await Task.Yield();
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            if(shell is null || !await shell.FlushDraftsAsync()) throw new IOException("Drafts could not be saved.");
            await action(cancellation.Token);
        }
        catch(Exception ex) when(ex is CryptographicException or IOException or HttpRequestException or DeviceVerificationUnavailableException or
            InvalidOperationException or ArgumentException or InvalidDataException or LocalProfileException or UnauthorizedAccessException or
            Microsoft.Data.Sqlite.SqliteException or OperationCanceledException or TimeoutException or System.Net.WebSockets.WebSocketException)
            {
                if (!fence.IsStillValid(generation) || stopped || stopping || locking is not null ||
                    pinLocked || platformContentHidden) return;
                if (ex is Yinwyr.Core.Transport.ServiceBusyException)
                    shell?.SetConnectionState(false, atCapacity: true);
                else if (ex is HttpRequestException or System.Net.WebSockets.WebSocketException)
                    shell?.SetConnectionState(false);
                ClearLinkPage();
                ShowShellContent();
                if (shell is not null)
                {
                    try{await shell.RefreshLocalWorkspaceAsync();}catch(Exception refresh) when(refresh is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException){}
                    if (!IsContentPrivate && fence.IsStillValid(generation))
                        shell.ShowOperationError((describeFailure ?? DescribeWorkspaceFailure)(ex));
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
                RequestPendingSends();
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

    private AddFriendView.Actions AddFriendActions => new(FindPersonAsync, OpenChatWithPersonAsync, CreateInviteAsync, ShowSafetyCodes, RevokeInviteAsync);

    // An invite code is used up by looking at it. Keep its answer, so closing the sheet doesn't waste it.
    private (string Code, byte[] AccountId)? usedInvite;

    private async Task<(AddFriendView.Person? Person, string Problem)> FindPersonAsync(string text, CancellationToken ct)
    {
        if (!CanFindPeople()) return (null, "Sign in to add friends.");
        Touch();
        text = text.TrimStart('@');
        bool invite = InviteCodeCodec.TryDecode(text, out _, out byte[] invited);
        string handle = "";
        if (!invite)
        {
            if (text.Length > 32) return (null, "That invite code isn't complete. Paste the whole code.");
            try { handle = HandleRules.NormalizeAndValidate(text); }
            catch (ReservedNameException ex) { return (null, ex.Message); }
            catch (ArgumentException) { return (null, "Use 3-32 letters, numbers or underscores."); }
        }
        try
        {
            byte[] own = ControlChainState.ReplayLog(vault!.LoadControlLog()).AccountId;
            var found = await UsernameSearch.RunAsync(token => invite ? LookupInviteAsync(text, token) : LookupContactAsync(null, handle, token),
                invite ? null : handle, own, ct);
            if (found.Status != UsernameSearchStatus.Found)
                return (null, invite ? DescribeInvite(found) : DescribeUsernameSearch(found, handle));
            // The person who made the code put their own identity in it, so the service can't swap in someone else.
            if (invite && !CryptographicOperations.FixedTimeEquals(invited, found.Fingerprint))
                return (null, "The answer for that invite code didn't pass the identity check, so it wasn't used.");
            return (new(found.AccountId!, found.Fingerprint!, found.Handle!, vault.FindContact(found.AccountId!)?.Trust), "");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or
            CryptographicException or Microsoft.Data.Sqlite.SqliteException)
        {
            return (null, "Couldn't read your account. Try again.");
        }
    }

    private async Task<IReadOnlyList<byte[]>> LookupInviteAsync(string code, CancellationToken ct)
    {
        if (usedInvite is not { } used || used.Code != code)
        {
            byte[]? account = await lifecycle!.ResolveInviteCodeAsync(code, ct);
            if (account is null) return [];
            usedInvite = used = (code, account);
        }
        return await LookupContactAsync(used.AccountId, null, ct);
    }

    private static string DescribeInvite(UsernameSearchResult result) => result.Status switch
    {
        UsernameSearchStatus.NotFound => "That invite code has expired or was already used.",
        UsernameSearchStatus.OwnAccount => "That is your own invite code.",
        UsernameSearchStatus.InvalidResponse => "The answer for that invite code didn't pass the identity check, so it wasn't used.",
        _ => DescribeUsernameSearch(result, "")
    };

    private async Task<string> OpenChatWithPersonAsync(AddFriendView.Person person, CancellationToken ct)
    {
        if (!CanFindPeople()) return "Sign in to message people.";
        Touch();
        long generation = fence.CurrentGeneration;
        try
        {
            string chat = await lifecycle!.OpenChatWithAsync(person.AccountId, person.Fingerprint, ct);
            if (!fence.IsStillValid(generation) || shell is null || ct.IsCancellationRequested) return "";
            shell.CloseSheet();
            await shell.RefreshLocalWorkspaceAsync();
            shell.SelectConversation(chat, focusComposer: !OperatingSystem.IsAndroid());
            return "";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or
            CryptographicException or OperationCanceledException or TimeoutException or Microsoft.Data.Sqlite.SqliteException)
        {
            return DescribeWorkspaceFailure(ex);
        }
    }

    private async Task<(string? Code, string Problem)> CreateInviteAsync(CancellationToken ct)
    {
        if (!CanFindPeople()) return (null, "Sign in to create an invite code.");
        Touch();
        try { return (await lifecycle!.CreateInviteCodeAsync(7, 1, ct), ""); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or
            CryptographicException or OperationCanceledException or TimeoutException or Microsoft.Data.Sqlite.SqliteException)
        {
            return (null, DescribeWorkspaceFailure(ex));
        }
    }

    private async Task<(bool Ok, string Problem)> RevokeInviteAsync(string code, CancellationToken ct)
    {
        if (!CanFindPeople()) return (false, "Sign in to revoke an invite code.");
        Touch();
        try
        {
            await lifecycle!.RevokeInviteCodeAsync(code, ct);
            return (true, "");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or
            CryptographicException or ArgumentException or OperationCanceledException or TimeoutException or Microsoft.Data.Sqlite.SqliteException)
        {
            return (false, DescribeWorkspaceFailure(ex));
        }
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

    private async Task<IReadOnlyList<byte[]>> LookupContactAsync(byte[]? accountId, string? handle, CancellationToken ct)
    {
        if (origin is null) throw new CryptographicException("Account service unavailable.");
        using var wire = CreateWire();
        return await wire.LookupControlLogAsync(accountId, handle, ct).ConfigureAwait(false);
    }

    private void ShowSafetyCodes(string contactId)
    {
        if (!TryHex(contactId, 32, out var id) || vault?.FindContact(id) is not { } contact) return;
        // The page has to say why it opened. A recovered account is the only thing that pauses a
        // chat this way, and finding out what happened is the whole question the person has.
        string? reason = contact.Trust switch
        {
            FriendTrustState.IdentityChanged =>
                "Their account was recovered, which replaces their devices and pauses this chat. Compare the full codes over a channel you already trust, and this chat works again.",
            FriendTrustState.PendingVerification =>
                "Compare the full codes once, and this person can message you.",
            _ => null
        };
        ShowSafetyCodes(new AddFriendView.Person(id, RecoveryKeyCodec.ComputeRootFingerprint(contact.RecoveryPublicKey), contact.Handle), reason);
    }

    // After an identity change, comparing codes over another channel is the only way back to a working chat.
    private void ShowSafetyCodes(AddFriendView.Person person) => ShowSafetyCodes(person, null);

    private void ShowSafetyCodes(AddFriendView.Person person, string? reason)
    {
        if (!CanUseContacts()) return;
        shell!.CloseSheet();
        ClearLinkPage();
        var own = ControlChainState.ReplayLog(vault!.LoadControlLog());
        var ownCode = TransferField("Your safety code",
            Convert.ToHexString(RecoveryKeyCodec.ComputeRootFingerprint(own.RecoveryPublicKey)), true, 64);
        var peerCode = TransferField($"@{person.Handle}'s safety code", Convert.ToHexString(person.Fingerprint), true, 64);
        var check = ConfirmCheck($"I compared both full safety codes with @{person.Handle} directly.");
        var error = ErrorNote();
        var confirm = Primary("They match");
        confirm.IsEnabled = false;
        check.IsCheckedChanged += (_, _) =>
        {
            bool agreed = check.IsChecked == true;
            confirm.IsEnabled = agreed;
            if (agreed) error.Text = "";
        };
        var back = Link("Back");
        // When the saved code stopped matching theirs, the saved one cannot be compared with anybody.
        // This pulls the code they publish now so there is something real to compare, and the
        // confirmation below then pins exactly that code through the witness.
        var current = Link("Their code changed, show the current one");
        var target = person;
        current.Click += (_, _) =>
        {
            byte[] id = person.AccountId.ToArray();
            RunPageAction(current, async ct =>
            {
                byte[] fingerprint = await lifecycle!.ReadCurrentContactRootAsync(id, ct);
                ct.ThrowIfCancellationRequested();
                target = person with { Fingerprint = fingerprint };
                peerCode.Text = Convert.ToHexString(fingerprint);
                check.IsChecked = false;
                confirm.IsEnabled = false;
                error.Text = $"This is the code @{person.Handle} publishes now. Compare it with them before you confirm.";
            });
        };
        clearLinkPage = () => { ownCode.Text = peerCode.Text = ""; check.IsChecked = false; };
        confirm.Click += (_, _) =>
        {
            if (check.IsChecked != true) { error.Text = "Compare both full safety codes first."; return; }
            byte[] id = target.AccountId.ToArray(), fingerprint = target.Fingerprint.ToArray();
            RunPageAction(confirm, async ct =>
            {
                await lifecycle!.VerifyContactAsync(id, fingerprint, ct);
                ct.ThrowIfCancellationRequested();
                string chat = vault!.OpenDirectChat(id, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                await shell!.RefreshLocalWorkspaceAsync();
                ReturnToWorkspace();
                shell.SelectConversation(chat);
            });
        };
        back.Click += (_, _) => ReturnToWorkspace();
        Content = Page($"Compare codes with @{person.Handle}",
            reason ?? "Compare these full safety codes in person or over a channel you already trust.",
            Note("Your safety code"), ownCode, Note($"@{person.Handle}'s safety code"), peerCode,
            current, check, error, confirm, back);
        Touch();
    }

    // Reconnect and device admission for one chat.
    private void ShowChatDevices(string peerId)
    {
        if (CanUseContacts() && TryHex(peerId, 32, out var id)) ShowChatDevices(id);
    }

    private async void ShowChatDevices(byte[] peerId)
    {
        if (vault is not { } store || lifecycle is null || shell is not { } workspace) return;
        var previousPage = Content;
        long generation = fence.CurrentGeneration;
        try
        {
            var data = await Task.Run(() =>
            {
                var contact = store.FindContact(peerId);
                var chat = store.LoadConversations().FirstOrDefault(c =>
                    !c.IsArchived && c.PeerAccountId.AsSpan().SequenceEqual(peerId));
                var chain = ControlChainState.ReplayLog(store.LoadControlLog());
                return (contact, chat, chain);
            });
            if (!fence.IsStillValid(generation) || !ReferenceEquals(vault, store) ||
                !ReferenceEquals(shell, workspace) || !ReferenceEquals(Content, previousPage)) return;
            ClearLinkPage();
            if (data.contact?.Trust is not (FriendTrustState.Verified or FriendTrustState.Pinned) || data.chat is null)
            {
                ReturnToWorkspace();
                return;
            }
            ShowChatDevices(peerId, data.contact.DisplayName, data.chain, data.chat.ChatId);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or CryptographicException or
            Microsoft.Data.Sqlite.SqliteException)
        {
            if (fence.IsStillValid(generation) && ReferenceEquals(shell, workspace))
                workspace.ShowOperationError("Couldn't read chat devices.");
        }
    }

    private void ShowChatDevices(byte[] peerId, string displayName, ControlChainState own, string chatId)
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
        repair.Click += (_, _) => RunPageAction(repair, async ct =>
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
            var admit = new Button { Content = "Add another device" };
            admit.Classes.Add("secondary");
            admit.Click += (_, _) => ShowImportContactRecord(peerId, "Request from your other device", DeviceRequestPrefix, 128 * 1024,
                "Paste the request your other device shows. It can read this chat from then on, but not older messages.", async (record, ct) =>
                {
                    byte[] response = await lifecycle!.AcceptDirectDeviceRequestAsync(peerId, record, ct);
                    ct.ThrowIfCancellationRequested();
                    await shell!.RefreshLocalWorkspaceAsync();
                    ShowContactRecord(peerId, "Code for your other device", DeviceWelcomePrefix, response,
                        "Paste this on your other device under Your devices in this chat, Enter the code. It works on that device only.");
                });
            var join = new Button { Content = "Use this chat on this device" };
            join.Classes.Add("secondary");
            join.Click += (_, _) => ShowConversationDeviceRequest(peerId);
            var finish = new Button { Content = "Enter the code" };
            finish.Classes.Add("secondary");
            finish.Click += (_, _) => ShowImportContactRecord(peerId, "Code from your other device", DeviceWelcomePrefix, 128 * 1024,
                "Paste the code your other device showed after you gave it the request.", async (record, ct) =>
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
        var back = Link("Back");
        back.Click += (_, _) => ReturnToWorkspace();
        Content = Page("Your devices in this chat", "For your chat with " + displayName + ".", [.. controls, back]);
        Touch();
    }

    private async void ShowConversationDeviceRequest(byte[] peerId)
    {
        if (vault is not { } store || lifecycle is null || shell is not { } workspace) return;
        var previousPage = Content;
        long generation = fence.CurrentGeneration;
        ControlChainState chain;
        DeviceEntry? current;
        try
        {
            var data = await Task.Run(() => (ControlChainState.ReplayLog(store.LoadControlLog()),
                store.ReadAccountSummary().Devices.SingleOrDefault(d => d.IsCurrentDevice)));
            chain = data.Item1;
            current = data.Item2;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or CryptographicException or
            Microsoft.Data.Sqlite.SqliteException)
        {
            if (fence.IsStillValid(generation) && ReferenceEquals(shell, workspace))
                workspace.ShowOperationError("Couldn't read your devices.");
            return;
        }
        if (!fence.IsStillValid(generation) || !ReferenceEquals(vault, store) ||
            !ReferenceEquals(shell, workspace) || !ReferenceEquals(Content, previousPage)) return;
        ClearLinkPage();
        if(current is null || !TryHex(current.Id,16,out var ownDevice)){ReturnToWorkspace();return;}
        var devices=chain.ActiveDevices.Where(d=>!d.DeviceId.AsSpan().SequenceEqual(ownDevice)).ToArray();
        var choices=new ComboBox { ItemsSource=devices.Select(d=>d.Label+" · "+Convert.ToHexString(d.DeviceId)[..4]).ToArray() };
        AutomationProperties.SetName(choices,"Your other devices");
        var error=ErrorNote();
        var next=Primary("Continue");
        var back=Link("Back");
        next.Click+=(_,_) =>
        {
            int selected=choices.SelectedIndex;
            if(selected<0||selected>=devices.Length){error.Text="Choose the device that already has this chat.";return;}
            byte[] target=devices[selected].DeviceId.ToArray();
            RunPageAction(next, async ct=>
            {
                byte[] request=await lifecycle.CreateDirectDeviceRequestAsync(peerId,target,ct);
                ct.ThrowIfCancellationRequested();
                ShowContactRecord(peerId,"Request for your other device",DeviceRequestPrefix,request,
                    "Paste this on that device under Your devices in this chat, Add another device. Then enter the code it shows you here.");
            });
        };
        back.Click+=(_,_)=>ShowChatDevices(peerId);
        clearLinkPage=()=>{choices.ItemsSource=null;choices.SelectedIndex=-1;};
        Content=Page("Use this chat on this device","Choose a device that already has this chat. Older messages stay on that device.",choices,error,next,back);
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
        next.IsEnabled = false;
        check.IsCheckedChanged += (_, _) =>
        {
            bool agreed = check.IsChecked == true;
            next.IsEnabled = agreed;
            if (agreed) error.Text = "";
        };
        var back=Link("Back");
        clearLinkPage=()=>{field.Text="";check.IsChecked=false;};
        next.Click+=(_,_) =>
        {
            if(check.IsChecked!=true){error.Text="Confirm where the code came from.";return;}
            byte[]? record=ParseTransfer(field.Text,prefix,maxBytes);
            if(record is null){error.Text="Enter the full code.";return;}
            RunPageAction(next, async ct=>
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
        if (stopped || stopping || locking is not null || pinLocked || platformContentHidden ||
            shell is null || vault is null || lifecycle is null) return;
        body=MessageText.Normalize(body);
        if(body.Length==0)return;
        _ = SendTextAsync(shell, lifecycle, vault, peerId, chatId, body, replyId, draftRevision);
    }

    private void ForgetSentDraft(string chatId,long draftRevision)
    {
        if(draftRevision>0&&sentDrafts.TryGetValue(chatId,out long sent)&&sent==draftRevision) sentDrafts.Remove(chatId);
    }

    // Runs beside the operation slot, so an upload, an open photo or an earlier send can't swallow a text.
    private async Task<bool> SendTextAsync(AppShellView workspace,AccountLifecycle owner,EncryptedVault store,string peerId,
        string chatId,string body,string? replyId,long draftRevision)
    {
        body=MessageText.Normalize(body);
        if(body.Length==0)return false;
#if YINWYR_PERFORMANCE_TRACE
        long started = PerformanceTrace.Timestamp();
#endif
        // Until the composer clears, another tap on Send carries the same draft revision.
        if(draftRevision>0 && sentDrafts.TryGetValue(chatId,out long alreadySent) && alreadySent==draftRevision) return true;
        if(draftRevision>0) sentDrafts[chatId]=draftRevision;
        Task previousWrite = lastTextWrite;
        var localWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lastTextWrite = localWrite.Task;
        Touch();
        long generation=fence.CurrentGeneration;
        bool Current()=>fence.IsStillValid(generation)&&ReferenceEquals(workspace,shell);
        workspace.SetTextSendPending(chatId, body, true);
#if YINWYR_PERFORMANCE_TRACE
        TraceNextFrame("send-feedback-frame-request-us", started);
#endif
        bool pendingShown = true;
        void ClearPending()
        {
            if (!pendingShown || !Current()) return;
            pendingShown = false;
            workspace.SetTextSendPending(chatId, body, false);
        }
        void ShowStored()
        {
            if(!Current())return;
#if YINWYR_PERFORMANCE_TRACE
            PerformanceTrace.Record("send-stored-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()));
#endif
            ClearPending();
            workspace.CompleteReply(chatId,replyId);
            RefreshWorkspaceAfterBackgroundChange();
        }
        try
        {
            // Preserve send order without waiting for the previous message to reach the relay.
            await previousWrite;
            if (!Current()) return false;
            if(!await workspace.FlushDraftsAsync()) throw new IOException("Drafts could not be saved.");
            var conversation = await Task.Run(() => store.LoadConversation(chatId));
            if (!Current()) return false;
            if (conversation is null) throw new InvalidOperationException("Conversation unavailable.");
            bool group = conversation.Kind == ConversationKind.Group;
            bool saved = conversation.Kind == ConversationKind.SavedMessages;
            byte[]? peer = null;
            if (!saved && (signInNeeded || deviceRemoved || !AccountAvailability.CanSendMessages ||
                !group && (!TryHex(peerId, 32, out peer) || !conversation.PeerAccountId.AsSpan().SequenceEqual(peer))))
                throw new InvalidOperationException("Sending to this conversation is unavailable.");
            if (group)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                await Task.Run(() => store.QueueLocalGroupTextMessage(chatId, body, replyId, now, draftRevision));
                localWrite.TrySetResult();
                if (Current())
                {
                    ShowStored();
                    RequestGroupSends();
                }
                return true;
            }
            if(saved)
            {
                long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                await Task.Run(()=>store.AppendSavedText(chatId,body,replyId,now,draftRevision));
                localWrite.TrySetResult();
                ShowStored();
                if (Current()) KickOwnerSync();
                return true;
            }
            var result=await owner.SendDirectTextAsync(peer!,body,replyId,default,chatId,draftRevision,
                stored: () =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(ShowStored);
                    localWrite.TrySetResult();
                });
            if(!Current())
            {
                if(result.EventId.Length==0 && result.State is MessageDeliveryState.Failed) ForgetSentDraft(chatId,draftRevision);
                return false;
            }
            if(result.State is MessageDeliveryState.Queued or MessageDeliveryState.Uncertain)
            {
                // An older message may have made the retry loop wait minutes.
                RequestPendingSends();
            }
            else if(result.State is MessageDeliveryState.Sent or MessageDeliveryState.Delivered) workspace.SetConnectionState(true);
            RefreshWorkspaceAfterBackgroundChange();
            if(result.EventId.Length==0 && result.State is MessageDeliveryState.Failed)
            {
                ForgetSentDraft(chatId,draftRevision);
                workspace.ShowOperationError(result.ErrorMessage??"Couldn't save the message. Your draft is still here.");
                return false;
            }
            if(result.State is MessageDeliveryState.Failed or MessageDeliveryState.Uncertain)
                workspace.ShowOperationError(result.State==MessageDeliveryState.Uncertain
                    ?"Not confirmed yet. It will be sent again."
                    :result.ErrorMessage??"The service didn't accept this message. It was not delivered.");
            if(result.State==MessageDeliveryState.Failed)
            {
                ForgetSentDraft(chatId,draftRevision);
                return false;
            }
            return result.EventId.Length>0;
        }
        catch(Exception ex) when(ex is CryptographicException or IOException or HttpRequestException or
            InvalidOperationException or ArgumentException or InvalidDataException or LocalProfileException or UnauthorizedAccessException or
            Microsoft.Data.Sqlite.SqliteException or OperationCanceledException or TimeoutException or System.Net.WebSockets.WebSocketException)
        {
            if(!Current())
            {
                ForgetSentDraft(chatId,draftRevision);
                return false;
            }
            ForgetSentDraft(chatId,draftRevision);
            RefreshWorkspaceAfterBackgroundChange();
            workspace.ShowOperationError(DescribeWorkspaceFailure(ex));
            return false;
        }
        finally
        {
            localWrite.TrySetResult();
            if(Current())
            {
                ClearPending();
                RequestPendingSends();
            }
        }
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
        confirm.Click+=(_,_)=>RunPageAction(confirm, async ct=>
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
        confirm.Click+=(_,_)=>RunPageAction(confirm, async ct=>
        {
            await lifecycle!.UnblockContactAsync(id,ct);
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
            ReturnToWorkspace();
        });
        cancel.Click+=(_,_)=>ReturnToWorkspace();
        Content=Page("Unblock "+contact.DisplayName+"?",
            "You can message each other again once this device has checked their identity. Existing chats stay here.",confirm,cancel);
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
