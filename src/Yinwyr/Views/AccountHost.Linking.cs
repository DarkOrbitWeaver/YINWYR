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

    private bool CanLink() => platformReady && AccountAvailability.CanLinkDevices && origin is not null &&
#if DEBUG
        (AccountServiceConfiguration.HasWitnessConfiguration || debugHooks?.CreateWitness is not null) &&
#else
        AccountServiceConfiguration.HasWitnessConfiguration &&
#endif
        Store().IsProtectionQualified;

    private bool CanRecover()=>AccountAvailability.CanRecoverAccount && CanEnroll();

    private void ShowRecovery()
    {
        if (!CanRecover() || stopped || stopping || operation is not null || locking is not null ||
            vault?.HasAccount() == true || vault?.HasPendingDeviceLink() == true) return;
        ClearLinkPage();
        var record = new PasswordInput("Recovery key", 4096, "Recovery key", "recovery key");
        var password = new PasswordInput("New password", AccountPassword.MaxLength, "New password", "password");
        var confirm = new PasswordInput("Confirm password", AccountPassword.MaxLength, "Confirm password", "password");
        var check = ConfirmCheck("Old devices are signed out. Messages are not restored.");
        var error = ErrorNote();
        var recover = Primary("Recover account");
        var back = Link("Back");
        clearLinkPage = () =>
        {
            record.Clear();
            password.Clear();
            confirm.Clear();
            check.IsChecked = false;
        };
        recover.Click += (_, _) =>
        {
            if (check.IsChecked != true) { error.Text = "Confirm before recovering your account."; return; }
            string entered = record.Text.Trim();
            if (origin is null || !RecoveryKeyCodec.TryDecode(entered, origin.GetLeftPart(UriPartial.Authority), out var decoded) || decoded is null)
            {
                error.Text = "That recovery key isn't valid for this account service.";
                record.FocusInput();
                return;
            }
            decoded.Dispose();
            AccountPasswordCheck checkPassword = AccountPassword.Validate(password.Text);
            if (!checkPassword.IsValid)
            {
                error.Text = checkPassword.ErrorMessage ?? "Choose a password.";
                password.FocusInput();
                return;
            }
            string first = password.Text.Normalize(System.Text.NormalizationForm.FormC);
            string second = confirm.Text.Normalize(System.Text.NormalizationForm.FormC);
            if (!string.Equals(first, second, StringComparison.Ordinal))
            {
                error.Text = "Passwords don't match.";
                confirm.Clear();
                confirm.FocusInput();
                return;
            }
            string newPassword = password.Text;
            ClearLinkPage();
            Begin(async ct =>
            {
                if (!CanRecover()) throw new CryptographicException("Account recovery unavailable.");
                vault ??= await Store().CreateAsync(ct, enableDeviceUnlock: Store().CanCreateDeviceUnlock);
                lifecycle ??= CreateLifecycle(vault) ?? throw new CryptographicException("Account service unavailable.");
                await lifecycle.RecoverAccountAsync(entered, newPassword, OperatingSystem.IsAndroid() ? "Android" : "Windows",
                    Protector("administrator"), ct);
                ct.ThrowIfCancellationRequested();
                Store().SetSignedOut(false);
                await OpenWorkspaceAsync(ct);
            });
        };
        back.Click += (_, _) => { ClearLinkPage(); ShowEntry(); };
        record.OnKeyDown(Avalonia.Input.Key.Enter, () => password.FocusInput());
        password.OnKeyDown(Avalonia.Input.Key.Enter, () => confirm.FocusInput());
        confirm.OnKeyDown(Avalonia.Input.Key.Enter, () => recover.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)));
        Content = Page("Recover account", "Old devices are signed out and previous messages are not restored.",
            record, password, confirm, check, error, recover, back);
        record.FocusInput();
        Touch();
    }
    private void ClearLinkPage()
    {
        var clear=clearLinkPage;
        clearLinkPage=null;
        clear?.Invoke();
    }

    private void ShowNewDeviceLink()
    {
        if (!CanLink() || stopped || stopping || operation is not null || locking is not null) return;
        ClearLinkPage();
        var handle = new TextBox { PlaceholderText = "Username", MaxLength = 32, IsUndoEnabled = false };
        TextInputOptions.SetShowSuggestions(handle, false);
        TextInputOptions.SetAutoCapitalization(handle, false);
        handle.Classes.Add("login");
        AutomationProperties.SetName(handle, "Username");
        var error = ErrorNote();
        var next = Primary("Continue");
        var back = Link("Back");
        clearLinkPage = () => handle.Text = "";
        next.Click += (_, _) =>
        {
            string normalized;
            try { normalized = HandleRules.NormalizeAndValidate(handle.Text ?? ""); }
            catch (ArgumentException) { error.Text = "Use 3-32 letters, numbers or underscores."; handle.Focus(); return; }
            handle.Text = "";
            Begin(async ct =>
            {
                if (!CanLink()) throw new CryptographicException("Device linking is unavailable.");
                byte[] id = await LookupAccountIdAsync(normalized, ct);
                ct.ThrowIfCancellationRequested();
                vault ??= await Store().CreateAsync(ct, enableDeviceUnlock: Store().CanCreateDeviceUnlock);
                lifecycle ??= CreateLifecycle(vault) ?? throw new CryptographicException("Account service unavailable.");
                string label = OperatingSystem.IsAndroid() ? "Android" : "Windows";
                byte[] request = await lifecycle.BeginDeviceLinkAsync(id, label, ct);
                ct.ThrowIfCancellationRequested();
                ShowPendingDeviceLink(request);
            });
        };
        back.Click += (_, _) => { ClearLinkPage(); ShowEntry(); };
        handle.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter) { next.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); e.Handled = true; }
        };
        Content = Page("Sign in on another device",
            "Approve this device from YINWYR on a device you already use.", handle, error, next, back);
        handle.Focus();
        Touch();
    }

    private async Task<byte[]> LookupAccountIdAsync(string normalizedHandle, CancellationToken ct)
    {
        if (origin is null) throw new CryptographicException("Account service unavailable.");
        using var wire = CreateWire();
        var log = await wire.LookupControlLogAsync(null, normalizedHandle, ct).ConfigureAwait(false);
        if (log.Count == 0) throw new InvalidDataException("Account not found.");
        return ControlChainState.ReplayLog(log).AccountId.ToArray();
    }
    private void ShowPendingDeviceLink(byte[] request)
    {
        ClearLinkPage();
        var outgoing=TransferField("Link request",RequestPrefix+Convert.ToBase64String(request),readOnly:true,100_000);
        var incoming=TransferField("Approval code","",readOnly:false,8192);
        var confirmed=ConfirmCheck("I received this exact approval from my device through a channel I already trust.");
        var error=ErrorNote();
        var finish=Primary("Link device");
        var resume=Link("Retry approval");
        var lockNow=Link("Lock");
        finish.Click+=(_,_) =>
        {
            if(confirmed.IsChecked!=true){error.Text="Confirm where the approval came from.";return;}
            byte[]? approval=ParseTransfer(incoming.Text,ReturnPrefix,4096);
            if(approval is null){error.Text="Enter the full approval code.";return;}
            Begin(ct=>FinishDeviceLinkAsync(approval,ct));
        };
        resume.Click+=(_,_)=>Begin(ct=>FinishDeviceLinkAsync(null,ct));
        lockNow.Click+=(_,_)=>_=LockAsync();
        clearLinkPage=()=>{outgoing.Text=incoming.Text="";confirmed.IsChecked=false;};
        Content=Page("Approve this device",
            "Send this request privately to your trusted device. It expires in two minutes; an already approved request can still be recovered.",
            outgoing,Note("Approval code from your trusted device"),incoming,confirmed,error,finish,resume,lockNow);
        Touch();
    }

    private async Task FinishDeviceLinkAsync(byte[]? approval, CancellationToken ct)
    {
        if (!CanLink() || lifecycle is null) throw new CryptographicException("Device linking is unavailable.");
        await lifecycle.CompleteDeviceLinkAsync(approval, ct);
        ct.ThrowIfCancellationRequested();
        Store().SetSignedOut(false);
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
        var error=ErrorNote();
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
        back.Click+=(_,_)=>{ClearLinkPage();ShowShellContent();};
        Content=Page("Link a device","Enter this account ID on your new device, then paste its request from a channel you already trust.",id,input,error,review,back);
        Touch();
    }

    private void ShowLinkConfirmation(byte[] request,string description)
    {
        ClearLinkPage();
        var digest=TransferField("Safety code",Convert.ToHexString(PairingCeremony.ComputeRequestCommitment(request)).ToLowerInvariant(),true,96);
        var check=ConfirmCheck("I checked this exact request directly with the device I want to link.");
        var error=ErrorNote();
        var approve=Primary("Approve");
        var back=Link("Back");
        clearLinkPage=()=>{digest.Text="";check.IsChecked=false;};
        approve.Click+=(_,_) =>
        {
            if(check.IsChecked!=true){error.Text="Check the request on your new device first.";return;}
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
            ShowShellContent();
        });
        cancel.Click+=(_,_)=>{ ClearLinkPage(); ShowShellContent(); };
        Content=Page("Remove "+target.Label+"?",
            "This device will lose account access. Copies it already received remain. Some chats may need to reconnect.",
            remove,cancel);
        Touch();
    }

    private void ShowApprovalReturn(byte[] approval,byte[] request)
    {
        ClearLinkPage();
        var output=TransferField("Approval code",ReturnPrefix+Convert.ToBase64String(approval),true,8192);
        var done=Primary("Done");
        var welcome=Primary("Continue linking");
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
            ShowShellContent();
        };
        Content=Page("Approval recorded","Send this approval code directly to the new device. Then continue linking; approval alone does not give it access to chats or history.",output,welcome,done);
        Touch();
    }

    private void ShowOwnerWelcome(byte[] record)
    {
        ClearLinkPage();
        var output=TransferField("Device connection code",OwnerWelcomePrefix+Convert.ToBase64String(record),true,180_000);
        var done=Primary("Done");
        clearLinkPage=()=>output.Text="";
        done.Click+=(_,_)=>BeginWorkspace(async ct=>
        {
            bool ready=await SynchronizeOwnDevicesAsync(ct);
            ct.ThrowIfCancellationRequested();
            ReturnToWorkspace();
            if(!ready)shell!.ShowOperationError("Other devices still need to connect.");
        });
        Content=Page("Finish linking","Send this code privately to your linked device. It does not restore previous chats.",output,done);
        Touch();
    }

    private void ShowJoinOwnerGroup()
    {
        if(!CanLink()||!CanUseWorkspace())return;
        ClearLinkPage();
        var input=TransferField("Device connection code","",false,180_000);
        var check=ConfirmCheck("I received this code directly from my trusted device.");
        var error=ErrorNote();
        var join=Primary("Connect");
        var back=Link("Back");
        clearLinkPage=()=>{input.Text="";check.IsChecked=false;};
        join.Click+=(_,_)=>
        {
            if(check.IsChecked!=true){error.Text="Confirm the record source.";return;}
            byte[]? record=ParseTransfer(input.Text,OwnerWelcomePrefix,128*1024);
            if(record is null){error.Text="Enter the full connection code.";return;}
            BeginWorkspace(async ct=>
            {
                await lifecycle!.CompleteOwnerGroupAdmissionAsync(record,ct);
                bool ready=await SynchronizeOwnDevicesAsync(ct);
                ct.ThrowIfCancellationRequested();
                shell!.RefreshAccountSummary();
                ReturnToWorkspace();
                if(!ready)shell.ShowOperationError("Other devices still need to connect.");
            });
        };
        back.Click+=(_,_)=>ReturnToWorkspace();
        Content=Page("Finish linking","Enter the connection code from your trusted device.",input,check,error,join,back);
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
            if(!ready)shell.ShowOperationError("Other devices still need to connect.");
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
