using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Input.TextInput;
using Yinwyr.Core;
using Yinwyr.Core.Identity;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private const string GrantPrefix="YW-MAILBOX-GRANT-2:";
    private const string DirectRequestPrefix="YW-DIRECT-REQUEST-1:";
    private const string DirectResponsePrefix="YW-DIRECT-RESPONSE-1:";
    private const string DeviceRequestPrefix="YW-DIRECT-DEVICE-REQUEST-1:";
    private const string DeviceWelcomePrefix="YW-DIRECT-DEVICE-WELCOME-1:";

    private bool CanUseWorkspace()=>!stopped && !stopping && operation is null && locking is null &&
        shell is not null && vault is not null && lifecycle is not null;

    private bool CanUseContacts()=>CanUseWorkspace() && AccountAvailability.CanInviteContacts &&
        lifecycle!.SessionExpiresAtUnixSeconds>DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private void BeginWorkspace(Func<CancellationToken,Task> action, Action? cleanup = null, bool markActivity = true)
    {
        if(!CanUseWorkspace()) { cleanup?.Invoke(); return; }
        if (markActivity) Touch();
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
            Microsoft.Data.Sqlite.SqliteException or OperationCanceledException)
        {
            if(fence.IsStillValid(generation) && shell is not null)
            {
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
        if(!CanUseContacts())return;
        ClearLinkPage();
        var chain=ControlChainState.ReplayLog(vault!.LoadControlLog());
        var ownId=TransferField("Your account ID",Convert.ToHexString(chain.AccountId),true,64);
        var ownFp=TransferField("Your safety code",Convert.ToHexString(RecoveryKeyCodec.ComputeRootFingerprint(chain.RecoveryPublicKey)),true,64);
        var peerId=TransferField("Contact account ID","",false,64);
        var peerFp=TransferField("Contact safety code","",false,64);
        var check=ConfirmCheck("I compared both full codes directly with this person.");
        var error=ErrorNote();
        var next=Primary("Verify contact");
        var back=Link("Back");
        clearLinkPage=()=>{ownId.Text=ownFp.Text=peerId.Text=peerFp.Text="";check.IsChecked=false;};
        next.Click+=(_,_) =>
        {
            if(check.IsChecked!=true){error.Text="Compare both full codes first.";return;}
            if(!TryHex(peerId.Text,32,out var id)||!TryHex(peerFp.Text,32,out var fingerprint))
            {error.Text="Enter both full 64-character codes.";return;}
            BeginWorkspace(async ct=>
            {
                await lifecycle!.VerifyContactAsync(id,fingerprint,ct);
                ct.ThrowIfCancellationRequested();
                await shell!.RefreshLocalWorkspaceAsync();
                ShowContactSetupCore(id);
            });
        };
        back.Click+=(_,_)=>ReturnToWorkspace();
        Content=Page("Verify a contact","Compare both codes in person or using a channel you already trust. A username alone is not enough.",
            Note("Your account ID"),ownId,Note("Your safety code"),ownFp,
            Note("Their account ID"),peerId,Note("Their safety code"),peerFp,check,error,next,back);
        Touch();
    }

    private void ShowContactSetup(string peerId)
    {
        if(!CanUseContacts()||!TryHex(peerId,32,out var id))return;
        ShowContactSetupCore(id);
    }

    private void ShowContactSetupCore(byte[] peerId)
    {
        if(vault is null || lifecycle is null || shell is null)return;
        ClearLinkPage();
        var contact=vault.FindContact(peerId);
        if(contact?.Trust!=FriendTrustState.Verified){ReturnToWorkspace();return;}
        var own=ControlChainState.ReplayLog(vault.LoadControlLog());
        bool creator=PairingCeremony.ShouldCreateCanonicalGroup(own.AccountId,peerId);
        var issue=Primary("Show my connection code");
        var accept=Primary("Enter their connection code");
        var setup=Primary(creator?"Accept conversation request":"Create conversation request");
        var complete=Primary("Finish connecting");
        complete.IsVisible=!creator;
        bool established=vault.BuildWorkspaceSnapshot(false,true,summariesOnly:true).Conversations.Any(c=>!c.IsArchived&&c.PeerAccountId is not null&&string.Equals(c.PeerAccountId,Convert.ToHexString(peerId),StringComparison.OrdinalIgnoreCase));
        setup.IsVisible=!established;
        complete.IsVisible=!established&&!creator;
        var repair=Primary("Reconnect chat");
        repair.IsVisible=established;
        var admit=Primary("Connect another device");
        admit.IsVisible=established&&own.ActiveDevices.Count>1;
        admit.Click+=(_,_)=>ShowImportContactRecord(peerId,"Admit a device",DeviceRequestPrefix,128*1024,
            "Import a request addressed to this installation from another device of your account. This changes future conversation membership; it does not transfer history.",async(record,ct)=>
            {
                byte[] response=await lifecycle.AcceptDirectDeviceRequestAsync(peerId,record,ct);
                ct.ThrowIfCancellationRequested();
                await shell.RefreshLocalWorkspaceAsync();
                ShowContactRecord(peerId,"Device admission Welcome",DeviceWelcomePrefix,response,
                    "Transfer this exact signed Welcome to the requesting installation only. Existing members must reconcile the ordered epoch.");
            });
        var requestDevice=Primary("Join an existing conversation");
        requestDevice.IsVisible=!established&&own.ActiveDevices.Count>1;
        requestDevice.Click+=(_,_)=>ShowConversationDeviceRequest(peerId);
        var importDevice=Primary("Finish connecting this device");
        importDevice.IsVisible=!established&&own.ActiveDevices.Count>1;
        importDevice.Click+=(_,_)=>ShowImportContactRecord(peerId,"Join conversation",DeviceWelcomePrefix,128*1024,
            "Import the exact signed Welcome from the device you selected.",async(record,ct)=>
            {
                await lifecycle.CompleteDirectDeviceAdmissionAsync(peerId,record,ct);
                ct.ThrowIfCancellationRequested();
                await shell.RefreshLocalWorkspaceAsync();
                ReturnToWorkspace();
            });
        repair.Click+=(_,_)=>BeginWorkspace(async ct=>
        {
            await lifecycle.RepairDirectGroupAsync(peerId,ct);
            ct.ThrowIfCancellationRequested();
            await shell.RefreshLocalWorkspaceAsync();
            ReturnToWorkspace();
        });
        var back=Link("Back");
        issue.Click+=(_,_)=>BeginWorkspace(async ct=>
        {
            byte[] grant=await lifecycle.IssueMailboxGrantAsync(peerId,ct:ct);
            try{ct.ThrowIfCancellationRequested();ShowContactRecord(peerId,"Your delivery grant",GrantPrefix,grant,
                "Share this code only with the verified contact, through a channel you already trust.");}
            finally{CryptographicOperations.ZeroMemory(grant);}
        });
        accept.Click+=(_,_)=>ShowImportContactRecord(peerId,"Import delivery grant",GrantPrefix,4096,
            "Enter the code you received directly from this contact.",async (record,ct)=>
            {
                await lifecycle.AcceptMailboxGrantAsync(peerId,record,ct);
                ct.ThrowIfCancellationRequested();
                ShowContactSetupCore(peerId);
            });
        setup.Click+=(_,_) =>
        {
            if(creator)ShowImportContactRecord(peerId,"Accept conversation request",DirectRequestPrefix,128*1024,
                "Import the exact signed request from the other verified device.",async(record,ct)=>
                {
                    byte[] response=await lifecycle.AcceptDirectConversationRequestAsync(peerId,record,ct);
                    ct.ThrowIfCancellationRequested();
                    await shell.RefreshLocalWorkspaceAsync();
                    ShowContactRecord(peerId,"Conversation response",DirectResponsePrefix,response,
                        "Send this exact response privately to the device that made the request.");
                });
            else BeginWorkspace(async ct=>
            {
                byte[] request=await lifecycle.CreateDirectConversationRequestAsync(peerId,ct);
                ct.ThrowIfCancellationRequested();
                ShowContactRecord(peerId,"Conversation request",DirectRequestPrefix,request,
                    "Send this request privately to the contact, then enter their response here.");
            });
        };
        complete.Click+=(_,_)=>ShowImportContactRecord(peerId,"Complete conversation",DirectResponsePrefix,128*1024,
            "Enter the exact response from your verified contact.",async(record,ct)=>
            {
                await lifecycle.CompleteDirectConversationAsync(peerId,record,ct);
                ct.ThrowIfCancellationRequested();
                await shell.RefreshLocalWorkspaceAsync();
                ReturnToWorkspace();
            });
        back.Click+=(_,_)=>ReturnToWorkspace();
        Content=Page("Connect "+contact.DisplayName,
            established ? "" :
                "Exchange connection codes first. If a chat already exists, connect from a device that has it.",
            issue,accept,setup,complete,requestDevice,importDevice,admit,repair,back);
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
        back.Click+=(_,_)=>ShowContactSetupCore(peerId);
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
        back.Click+=(_,_)=>ShowContactSetupCore(peerId);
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
        back.Click+=(_,_)=>ShowContactSetupCore(peerId);
        Content=Page(title,description,field,check,error,next,back);
        Touch();
    }

    private void RequestSendText(string peerId,string chatId,string body,string? replyId)
    {
        if(!CanUseWorkspace()||!AccountAvailability.CanSendMessages||!TryHex(peerId,32,out var id))return;
        BeginWorkspace(async ct=>
        {
            var result=await lifecycle!.SendDirectTextAsync(id,body,replyTo:replyId,ct:ct,expectedChatId:chatId);
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
            if(result.EventId.Length!=0) shell.CompleteReply(chatId,replyId);
            else shell.ShowOperationError(result.ErrorMessage??"Message was not committed. Your draft remains local.");
            if(result.EventId.Length!=0 && (result.State is MessageDeliveryState.Failed or MessageDeliveryState.Uncertain))
                shell.ShowOperationError(result.State==MessageDeliveryState.Uncertain
                    ?"Delivery is unconfirmed. The message stays queued and retries with the same encrypted bytes."
                    :"The relay rejected this message. It stays in the chat marked as not delivered.");
        });
    }

    private void RequestSendReaction(string peerId,string chatId,string messageId,string glyph)
    {
        if(!CanUseWorkspace()||!AccountAvailability.CanSendMessages||!TryHex(peerId,32,out var id))return;
        BeginWorkspace(async ct=>
        {
            var result=await lifecycle!.SendDirectReactionAsync(id,chatId,messageId,glyph,ct);
            ct.ThrowIfCancellationRequested();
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
                try { await lifecycle.ReceiveDirectMessagesAsync(peer, ct); }
                catch (Exception ex) when ((ex is HttpRequestException or IOException or System.Net.WebSockets.WebSocketException) ||
                    (ex is OperationCanceledException && !ct.IsCancellationRequested)) { }
            }
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
        });
    }

    private void RequestRefreshMessages()
    {
        if(!CanUseWorkspace()||!AccountAvailability.CanSendMessages)return;
        BeginWorkspace(async ct=>
        {
            var peers=vault!.BuildWorkspaceSnapshot(false,true,summariesOnly:true).Conversations
                .Where(c=>!c.IsArchived&&c.Trust==FriendTrustState.Verified&&c.PeerAccountId is not null)
                .Select(c=>Convert.FromHexString(c.PeerAccountId!)).DistinctBy(Convert.ToHexString).ToArray();
            bool synchronized=await SynchronizeOwnDevicesAsync(ct);
            foreach(var peer in peers)
                await lifecycle!.ReceiveDirectMessagesAsync(peer,ct);
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
            if(!synchronized)shell.ShowOperationError("Messages checked. Other devices have not completed secure delivery setup; their copies remain pending.");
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

    private static bool TryHex(string? value,int size,out byte[] bytes)
    {
        bytes=[];
        try{bytes=Convert.FromHexString(value?.Trim()??"");return bytes.Length==size;}
        catch(FormatException){return false;}
    }
}
