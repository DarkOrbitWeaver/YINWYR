using System.Security.Cryptography;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Core;
using Yinwyr.Core.Identity;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private Action? clearLinkPage;
    private const string RequestPrefix="YW-LINK-REQUEST-2:";
    private const string ReturnPrefix="YW-LINK-RETURN-2:";
    private const string OwnerWelcomePrefix="YW-OWNER-WELCOME-2:";

    private bool CanLink()=>AccountAvailability.CanLinkDevices && CanUnlock() &&
        origin is not null && passkeys() is not null && AccountServiceConfiguration.HasWitnessConfiguration;

    private bool CanRecover()=>AccountAvailability.CanRecoverAccount && CanEnroll();

    private void ShowRecovery()
    {
        if(!CanRecover() || stopped || stopping || operation is not null || locking is not null || vault?.HasAccount()==true || vault?.HasPendingDeviceLink()==true) return;
        ClearLinkPage();
        var record=new TextBox { PlaceholderText="Offline recovery record",PasswordChar='●',MaxLength=4096,IsUndoEnabled=false };
        record.Classes.Add("login");
        TextInputOptions.SetIsSensitive(record,true);
        TextInputOptions.SetShowSuggestions(record,false);
        TextInputOptions.SetAutoCapitalization(record,false);
        AutomationProperties.SetName(record,"Offline recovery record");
        var check=new CheckBox { Content="I understand that this replaces every previously authorized device and does not restore messages." };
        var error=Note("");
        var recover=Primary("Recover identity");
        var back=Link("Back");
        clearLinkPage=()=>{record.Text="";check.IsChecked=false;};
        recover.Click+=(_,_)=>
        {
            if(check.IsChecked!=true){error.Text="Confirm the consequences of recovery.";return;}
            string entered=record.Text?.Trim()??"";
            if(origin is null || !RecoveryKeyCodec.TryDecode(entered,origin.GetLeftPart(UriPartial.Authority),out var decoded) || decoded is null)
            {error.Text="Invalid recovery record for this service.";return;}
            decoded.Dispose();
            Begin(async ct=>
            {
                if(!CanRecover())throw new CryptographicException("Account recovery unavailable.");
                vault??=await Store().CreateAsync(ct);
                lifecycle??=CreateLifecycle(vault)??throw new CryptographicException("Account service unavailable.");
                await lifecycle.RecoverAccountAsync(entered,OperatingSystem.IsAndroid()?"Android":"Windows",Protector("administrator"),ct);
                ct.ThrowIfCancellationRequested();
                await OpenWorkspaceAsync(ct);
            });
        };
        back.Click+=(_,_)=>{ClearLinkPage();_=LockAsync();};
        Content=Page("Recover your identity","Only use recovery when you no longer control an approving device. Recovery invalidates old device credentials and retires prior cloud history. Keep the offline recovery record private.",record,check,error,recover,back);
        record.Focus();Touch();
    }

    private void ClearLinkPage()
    {
        var clear=clearLinkPage;
        clearLinkPage=null;
        clear?.Invoke();
    }

    private void ShowNewDeviceLink()
    {
        if(!CanLink() || stopped || stopping || operation is not null || locking is not null) return;
        ClearLinkPage();
        var account=new TextBox { PlaceholderText="Account ID (64 hexadecimal characters)",MaxLength=64,IsUndoEnabled=false };
        account.Classes.Add("login");
        AutomationProperties.SetName(account,"Account ID");
        var error=Note("");
        var next=Primary("Create link request");
        var back=Link("Back");
        clearLinkPage=()=>account.Text="";
        next.Click+=(_,_) =>
        {
            string entered=account.Text?.Trim()??"";
            byte[] id;
            try { id=Convert.FromHexString(entered); }
            catch(FormatException){ error.Text="Enter the full account ID from the approving device.";return; }
            if(id.Length!=32){ error.Text="Enter the full account ID.";return; }
            Begin(async ct=>
            {
                if(!CanLink()) throw new CryptographicException("Device linking is unavailable.");
                vault??=await Store().CreateAsync(ct);
                lifecycle??=CreateLifecycle(vault)??throw new CryptographicException("Account service unavailable.");
                string label=OperatingSystem.IsAndroid()?"Android":"Windows";
                byte[] request=await lifecycle.BeginDeviceLinkAsync(id,label,ct);
                ct.ThrowIfCancellationRequested();
                ShowPendingDeviceLink(request);
            });
        };
        back.Click+=(_,_)=>{ClearLinkPage();_=LockAsync();};
        Content=Page("Link this device","On your approving device, open Settings → Devices → Link a device. Enter the account ID shown there. Your vault and its unlock record stay separate from that account.",account,error,next,back);
        account.Focus();
        Touch();
    }

    private void ShowPendingDeviceLink(byte[] request)
    {
        ClearLinkPage();
        var outgoing=TransferField("Link request",RequestPrefix+Convert.ToBase64String(request),readOnly:true,100_000);
        var incoming=TransferField("Approval return","",readOnly:false,8192);
        var confirmed=new CheckBox { Content="I received this exact return from my approving device through an independently authenticated channel." };
        var error=Note("");
        var finish=Primary("Verify and link");
        var resume=Link("Retry previously verified return");
        var lockNow=Link("Lock");
        finish.Click+=(_,_) =>
        {
            if(confirmed.IsChecked!=true){error.Text="Confirm where the approval came from.";return;}
            byte[]? approval=ParseTransfer(incoming.Text,ReturnPrefix,4096);
            if(approval is null){error.Text="Paste the complete approval return.";return;}
            Begin(ct=>FinishDeviceLinkAsync(approval,ct));
        };
        resume.Click+=(_,_)=>Begin(ct=>FinishDeviceLinkAsync(null,ct));
        lockNow.Click+=(_,_)=>_=LockAsync();
        clearLinkPage=()=>{outgoing.Text=incoming.Text="";confirmed.IsChecked=false;};
        Content=Page("Approve this device",
            "Transfer the complete request directly to your approving device. The request is valid for two minutes. If approval already committed, the same request can recover that approval. These records reveal account metadata; avoid public or untrusted transfer channels.",
            outgoing,Note("Paste the approval return from that device."),incoming,confirmed,error,finish,resume,lockNow);
        Touch();
    }

    private async Task FinishDeviceLinkAsync(byte[]? approval,CancellationToken ct)
    {
        if(!CanLink() || lifecycle is null) throw new CryptographicException("Device linking is unavailable.");
        await lifecycle.CompleteDeviceLinkAsync(approval,ct);
        ct.ThrowIfCancellationRequested();
        await OpenWorkspaceAsync(ct);
    }

    private void ShowApproveDeviceLink()
    {
        if(!CanLink() || shell is null || lifecycle is null || vault is null ||
            stopped || stopping || operation is not null || locking is not null) return;
        ClearLinkPage();
        var chain=ControlChainState.ReplayLog(vault.LoadControlLog());
        var id=TransferField("Account ID",Convert.ToHexString(chain.AccountId).ToLowerInvariant(),true,64);
        var input=TransferField("Link request","",false,100_000);
        var error=Note("");
        var review=Primary("Review request");
        var back=Link("Back");
        clearLinkPage=()=>{id.Text=input.Text="";};
        review.Click+=(_,_) =>
        {
            byte[]? request=ParseTransfer(input.Text,RequestPrefix,70_000);
            if(request is null){error.Text="Paste the complete request.";return;}
            string description;
            try
            {
                var parsed=PairingCeremony.DecodeLinkRequest(request,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                if(!parsed.AccountId.AsSpan().SequenceEqual(chain.AccountId)){error.Text="This request targets another account.";return;}
                description=$"Device: {parsed.DeviceLabel}. Confirm that this is the exact request you received directly from the new device.";
            }
            catch(InvalidDataException)
            {
                description="This request is no longer live or is invalid. Only an exact, previously signed approval can be recovered; no new approval will be issued for an expired request.";
            }
            ShowLinkConfirmation(request,description);
        };
        back.Click+=(_,_)=>{ClearLinkPage();Content=shell;};
        Content=Page("Link a device","Share this account ID with the new device, then paste its complete request received through an independently authenticated channel.",id,input,error,review,back);
        Touch();
    }

    private void ShowLinkConfirmation(byte[] request,string description)
    {
        ClearLinkPage();
        var digest=TransferField("Request fingerprint",Convert.ToHexString(PairingCeremony.ComputeRequestCommitment(request)).ToLowerInvariant(),true,96);
        var check=new CheckBox { Content="I verified this exact request directly with the device I intend to authorize." };
        var error=Note("");
        var approve=Primary("Approve or recover approval");
        var back=Link("Back");
        clearLinkPage=()=>{digest.Text="";check.IsChecked=false;};
        approve.Click+=(_,_) =>
        {
            if(check.IsChecked!=true){error.Text="Verify the full request before approving.";return;}
            Begin(async ct=>
            {
                if(!CanLink() || lifecycle is null) throw new CryptographicException("Device linking unavailable.");
                var result=await lifecycle.ApproveDeviceRequestAsync(request,Protector("administrator"),ct);
                ct.ThrowIfCancellationRequested();
                ShowApprovalReturn(result.ApprovalReturn,request);
            });
        };
        back.Click+=(_,_)=>ShowApproveDeviceLink();
        Content=Page("Confirm device",description,digest,check,error,approve,back);
        Touch();
    }

    private void ShowRevokeDevice(string deviceId)
    {
        if(!CanLink() || shell is null || lifecycle is null || vault is null ||
            stopped || stopping || operation is not null || locking is not null) return;
        byte[] id;
        try { id=Convert.FromHexString(deviceId); }
        catch(FormatException) { return; }
        var chain=ControlChainState.ReplayLog(vault.LoadControlLog());
        var target=chain.ActiveDevices.SingleOrDefault(d=>d.DeviceId.AsSpan().SequenceEqual(id));
        if(target is null) return;
        ClearLinkPage();
        var remove=Primary("Remove device");
        var cancel=Link("Cancel");
        remove.Click+=(_,_)=>Begin(async ct=>
        {
            if(!CanLink() || lifecycle is null) throw new CryptographicException("Device removal unavailable.");
            await lifecycle.RevokeDeviceAsync(id,Protector("administrator"),ct);
            ct.ThrowIfCancellationRequested();
            shell?.RefreshAccountSummary();
            Content=shell;
        });
        cancel.Click+=(_,_)=>{ ClearLinkPage(); Content=shell; };
        Content=Page("Remove "+target.Label+"?",
            "This revokes the device’s service credentials and delivery capabilities. It cannot recall data already received. Conversations with outdated group membership remain blocked until repaired.",
            remove,cancel);
        Touch();
    }

    private void ShowApprovalReturn(byte[] approval,byte[] request)
    {
        ClearLinkPage();
        var output=TransferField("Approval return",ReturnPrefix+Convert.ToBase64String(approval),true,8192);
        var done=Primary("Done");
        var welcome=Primary("Prepare device-group Welcome");
        welcome.Click+=(_,_)=>BeginWorkspace(async ct=>
        {
            byte[] record=await lifecycle!.CreateOwnerGroupWelcomeAsync(request,Protector("administrator"),ct);
            ct.ThrowIfCancellationRequested();
            ShowOwnerWelcome(record);
        });
        clearLinkPage=()=>output.Text="";
        done.Click+=(_,_) =>
        {
            ClearLinkPage();
            shell?.RefreshAccountSummary();
            UpdateServiceAccess();
            Content=shell;
        };
        Content=Page("Approval recorded","Transfer this exact signed return directly to the new device. After enrollment, prepare its separate device-group Welcome. Directory approval does not grant conversations or history keys.",output,welcome,done);
        Touch();
    }

    private void ShowOwnerWelcome(byte[] record)
    {
        ClearLinkPage();
        var output=TransferField("Device-group Welcome",OwnerWelcomePrefix+Convert.ToBase64String(record),true,180_000);
        var done=Primary("Done");
        clearLinkPage=()=>output.Text="";
        done.Click+=(_,_)=>BeginWorkspace(async ct=>
        {
            bool ready=await SynchronizeOwnDevicesAsync(ct);
            ct.ThrowIfCancellationRequested();
            ReturnToWorkspace();
            if(!ready)shell!.ShowOperationError("Device group prepared. Secure delivery setup continues when the other devices synchronize.");
        });
        Content=Page("Private device group","Transfer this exact signed Welcome privately to the linked device. It must import and verify the record independently. This does not grant conversation membership or stored history.",output,done);
        Touch();
    }

    private void ShowJoinOwnerGroup()
    {
        if(!CanLink()||!CanUseWorkspace())return;
        ClearLinkPage();
        var input=TransferField("Device-group Welcome","",false,180_000);
        var check=new CheckBox{Content="I received this record directly from my approving device."};
        var error=Note("");
        var join=Primary("Verify and join");
        var back=Link("Back");
        clearLinkPage=()=>{input.Text="";check.IsChecked=false;};
        join.Click+=(_,_)=>
        {
            if(check.IsChecked!=true){error.Text="Confirm the record source.";return;}
            byte[]? record=ParseTransfer(input.Text,OwnerWelcomePrefix,128*1024);
            if(record is null){error.Text="Paste the complete signed Welcome.";return;}
            BeginWorkspace(async ct=>
            {
                await lifecycle!.CompleteOwnerGroupAdmissionAsync(record,ct);
                bool ready=await SynchronizeOwnDevicesAsync(ct);
                ct.ThrowIfCancellationRequested();
                shell!.RefreshAccountSummary();
                ReturnToWorkspace();
                if(!ready)shell.ShowOperationError("Device group joined. Secure delivery setup is waiting for your other devices.");
            });
        };
        back.Click+=(_,_)=>ReturnToWorkspace();
        Content=Page("Join private device group","This is a separate step after service enrollment. Import the signed Welcome from your approving device.",input,check,error,join,back);
        Touch();
    }

    private void RequestRepairOwnerGroup()
    {
        if(!CanLink()||!CanUseWorkspace())return;
        BeginWorkspace(async ct=>
        {
            await lifecycle!.RepairOwnerGroupAsync(ct);
            bool ready=await SynchronizeOwnDevicesAsync(ct);
            ct.ThrowIfCancellationRequested();
            shell!.RefreshAccountSummary();
            ReturnToWorkspace();
            if(!ready)shell.ShowOperationError("Device group repaired. Secure delivery setup is waiting for your other devices.");
        });
    }

    private static TextBox TransferField(string name,string text,bool readOnly,int limit)
    {
        var field=new TextBox
        {
            Text=text,PlaceholderText=name,IsReadOnly=readOnly,AcceptsReturn=true,
            TextWrapping=TextWrapping.Wrap,MaxLength=limit,MaxHeight=150,MinHeight=64,IsUndoEnabled=false,
            FontFamily=new FontFamily("monospace")
        };
        field.Classes.Add("login");
        TextInputOptions.SetIsSensitive(field,true);
        TextInputOptions.SetShowSuggestions(field,false);
        TextInputOptions.SetAutoCapitalization(field,false);
        AutomationProperties.SetName(field,name);
        return field;
    }

    private static byte[]? ParseTransfer(string? text,string prefix,int maxBytes)
    {
        text=text?.Trim();
        if(text is null || !text.StartsWith(prefix,StringComparison.Ordinal) ||
            text.Length>prefix.Length+4*((maxBytes+2)/3)) return null;
        try
        {
            string value=text[prefix.Length..];
            byte[] bytes=Convert.FromBase64String(value);
            return bytes.Length is >0 && bytes.Length<=maxBytes && Convert.ToBase64String(bytes)==value?bytes:null;
        }
        catch(FormatException){return null;}
    }
}
