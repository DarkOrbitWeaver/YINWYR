using System.Security.Cryptography;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.TextInput;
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

    private void ShowConnectContact()
    {
        if (!CanUseContacts()) return;
        ClearLinkPage();
        var handle = new TextBox { PlaceholderText = "Username", MaxLength = 32, IsUndoEnabled = false };
        handle.Classes.Add("login");
        TextInputOptions.SetShowSuggestions(handle, false);
        TextInputOptions.SetAutoCapitalization(handle, false);
        AutomationProperties.SetName(handle, "Username");
        var error = ErrorNote();
        var search = Primary("Search");
        var back = Link("Back");
        clearLinkPage = () => handle.Text = "";
        search.Click += (_, _) =>
        {
            string normalized;
            try { normalized = HandleRules.NormalizeAndValidate(handle.Text ?? ""); }
            catch (ReservedNameException ex)
            {
                error.Text = ex.Message;
                handle.Focus();
                return;
            }
            catch (ArgumentException)
            {
                error.Text = "Use 3-32 letters, numbers or underscores.";
                handle.Focus();
                return;
            }
            BeginWorkspace(async ct =>
            {
                var own = ControlChainState.ReplayLog(vault!.LoadControlLog());
                ContactLookup? found;
                try { found = await LookupContactAsync(normalized, ct); }
                catch (InvalidDataException)
                {
                    error.Text = "No account found with that username.";
                    handle.Focus();
                    return;
                }
                if (found is null) return;
                if (found.AccountId.AsSpan().SequenceEqual(own.AccountId))
                {
                    error.Text = "That is your own username.";
                    handle.Focus();
                    return;
                }
                ct.ThrowIfCancellationRequested();
                ShowContactVerification(found);
            });
        };
        back.Click += (_, _) => ReturnToWorkspace();
        Content = Page("Add friend", "Search by username to find someone on YINWYR.", handle, error, search, back);
        handle.Focus();
        Touch();
    }

    private sealed record ContactLookup(byte[] AccountId, byte[] Fingerprint, string Handle);

    private async Task<ContactLookup?> LookupContactAsync(string normalized, CancellationToken ct)
    {
        if (origin is null) throw new CryptographicException("Account service unavailable.");
        using var wire = CreateWire();
        var log = await wire.LookupControlLogAsync(null, normalized, ct).ConfigureAwait(false);
        if (log.Count == 0) return null;
        var chain = ControlChainState.ReplayLog(log);
        return new ContactLookup(chain.AccountId.ToArray(),
            RecoveryKeyCodec.ComputeRootFingerprint(chain.RecoveryPublicKey), chain.Handle);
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
        back.Click += (_, _) => ShowConnectContact();
        Content = Page("Verify @" + found.Handle,
            "Compare these full safety codes in person or over a channel you already trust.",
            Note("Your safety code"), ownCode, Note($"@{found.Handle}'s safety code"), peerCode,
            check, error, verify, back);
        Touch();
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
        var own = ControlChainState.ReplayLog(vault.LoadControlLog());
        var chat = vault.BuildWorkspaceSnapshot(false, true, summariesOnly: true).Conversations.FirstOrDefault(c =>
            !c.IsArchived && c.PeerAccountId is not null &&
            string.Equals(c.PeerAccountId, Convert.ToHexString(peerId), StringComparison.OrdinalIgnoreCase));
        if (vault.ReadPendingContactLink(peerId) is { } pending)
        {
            if (pending.ReplyReady) ShowCreatorReplyPage(peerId, contact.DisplayName, contact.Handle, pending.Code);
            else ShowNonCreatorInvitePage(peerId, contact.DisplayName, contact.Handle, pending.Code);
            return;
        }
        if (chat is not null)
        {
            // Already connected: finish here and open the chat instead of showing device settings.
            vault.ClearPendingContactLink(peerId);
            ReturnToWorkspace();
            shell?.SelectConversation(chat.Id);
            return;
        }
        if (PairingCeremony.ShouldCreateCanonicalGroup(own.AccountId, peerId)) ShowAcceptInvite(peerId, contact.DisplayName, contact.Handle);
        else ShowCreateInvite(peerId, contact.DisplayName, contact.Handle);
    }

    private void ShowCreateInvite(byte[] peerId, string displayName, string handle)
    {
        var create = Primary("Create invite");
        var back = Link("Back");
        back.Click += (_, _) => ReturnToWorkspace();
        create.Click += (_, _) => BeginWorkspace(async ct =>
        {
            byte[] grant = await lifecycle!.IssueMailboxGrantAsync(peerId, ct: ct);
            byte[] request = await lifecycle.CreateDirectConversationRequestAsync(peerId, ct);
            string code;
            try { code = PackTransfer(ContactInvitePrefix, GrantPrefix, grant, DirectRequestPrefix, request); }
            finally { CryptographicOperations.ZeroMemory(grant); CryptographicOperations.ZeroMemory(request); }
            ct.ThrowIfCancellationRequested();
            vault!.SavePendingContactLink(peerId, replyReady: false, code, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            ShowNonCreatorInvitePage(peerId, displayName, handle, code);
        });
        Content = Page("Add " + displayName,
            $"Create an invite for @{handle}, send it to them, then paste their reply.", create, back);
        Touch();
    }

    private void ShowNonCreatorInvitePage(byte[] peerId, string displayName, string handle, string inviteCode)
    {
        ClearLinkPage();
        var invite = TransferField("Invite code", inviteCode, true, 200_000);
        var reply = TransferField("Reply from @" + handle, "", false, 200_000);
        var check = ConfirmCheck($"I received this reply directly from @{handle}.");
        var error = ErrorNote();
        var finish = Primary("Finish connection");
        var back = Link("Back");
        clearLinkPage = () => { invite.Text = reply.Text = ""; check.IsChecked = false; };
        finish.Click += (_, _) =>
        {
            if (check.IsChecked != true) { error.Text = "Confirm where the reply came from."; return; }
            if (!UnpackTransfer(reply.Text, ContactReplyPrefix, GrantPrefix, 4096, out var grant, DirectResponsePrefix, 128 * 1024, out var response))
            {
                error.Text = "Paste the complete reply code.";
                reply.Focus();
                return;
            }
            BeginWorkspace(async ct =>
            {
                try
                {
                    await lifecycle!.AcceptMailboxGrantAsync(peerId, grant, ct);
                    await lifecycle.CompleteDirectConversationAsync(peerId, response, ct);
                }
                finally { CryptographicOperations.ZeroMemory(grant); CryptographicOperations.ZeroMemory(response); }
                ct.ThrowIfCancellationRequested();
                vault!.ClearPendingContactLink(peerId);
                await shell!.RefreshLocalWorkspaceAsync();
                ReturnToWorkspace();
            });
        };
        back.Click += (_, _) => { ClearLinkPage(); ReturnToWorkspace(); };
        Content = Page("Connect " + displayName,
            $"Send this invite to @{handle}. After they accept, paste their reply here. The invite stays saved until you finish.",
            Note("Invite code"), invite, Note("Reply code"), reply, check, error, finish, back);
        Touch();
    }

    private void ShowAcceptInvite(byte[] peerId, string displayName, string handle)
    {
        ClearLinkPage();
        var input = TransferField("Invite from @" + handle, "", false, 200_000);
        var check = ConfirmCheck($"I received this invite directly from @{handle}.");
        var error = ErrorNote();
        var reply = Primary("Create reply");
        var back = Link("Back");
        clearLinkPage = () => { input.Text = ""; check.IsChecked = false; };
        reply.Click += (_, _) =>
        {
            if (check.IsChecked != true) { error.Text = "Confirm where the invite came from."; return; }
            if (!UnpackTransfer(input.Text, ContactInvitePrefix, GrantPrefix, 4096, out var grant, DirectRequestPrefix, 128 * 1024, out var request))
            {
                error.Text = "Paste the complete invite code.";
                input.Focus();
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
                ShowCreatorReplyPage(peerId, displayName, handle, code);
            });
        };
        back.Click += (_, _) => { ClearLinkPage(); ReturnToWorkspace(); };
        Content = Page("Connect " + displayName,
            $"Paste the invite that @{handle} sent you. You will get one reply code to send back.",
            input, check, error, reply, back);
        Touch();
    }

    private void ShowCreatorReplyPage(byte[] peerId, string displayName, string handle, string replyCode)
    {
        ClearLinkPage();
        var output = TransferField("Reply code", replyCode, true, 200_000);
        var done = Primary("Done");
        var back = Link("Back");
        clearLinkPage = () => output.Text = "";
        done.Click += (_, _) => { vault?.ClearPendingContactLink(peerId); ClearLinkPage(); ReturnToWorkspace(); };
        back.Click += (_, _) => { ClearLinkPage(); ReturnToWorkspace(); };
        Content = Page("Send this reply",
            $"Send this code back to @{handle}. They will finish connecting. The reply stays saved until you tap Done.", output, done, back);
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
            if(result.EventId.Length==0)
            {
                ForgetSentDraft(chatId,draftRevision);
                workspace.ShowOperationError(result.ErrorMessage??"Couldn’t save the message. Your draft is still here.");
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
                shell.ShowOperationError(result.ErrorMessage??"Couldn’t confirm the reaction.");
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
