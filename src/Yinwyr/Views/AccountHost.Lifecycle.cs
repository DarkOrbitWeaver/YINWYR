using System.Security.Cryptography;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    internal const string EraseDeviceButtonText = "Erase this device & revoke access";
    internal const string SignOutKeepDataText = "Sign out (keep local data)";
    internal const string SignOutAndEraseText = "Sign out & erase this device";
    internal const string DeleteAccountActionText = "Delete account";

    private static Button SecondaryAction(string text)
    {
        var button = new Button
        {
            Content = text,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 44
        };
        button.Classes.Add("secondary");
        return button;
    }

    private static Button DangerAction(string text)
    {
        var button = new Button
        {
            Content = text,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 44
        };
        button.Classes.Add("danger");
        AutomationProperties.SetName(button, text);
        return button;
    }

    internal void ShowSignOutOptions()
    {
        if (!CanUseWorkspace() || shell is null || vault is null) return;
        ClearLinkPage();
        EnterSensitiveSurface();

        var keepData = SecondaryAction(SignOutKeepDataText);
        AutomationProperties.SetName(keepData, SignOutKeepDataText);
        var eraseDevice = DangerAction(SignOutAndEraseText);
        var cancel = Primary("Cancel");

        void ClosePrompt()
        {
            clearPrompt = null;
            LeaveSensitiveSurface();
            ReturnToWorkspace();
        }

        keepData.Click += (_, _) =>
        {
            clearPrompt = null;
            LeaveSensitiveSurface();
            RequestSignOutCore(null, destroyLocalVault: false);
        };
        eraseDevice.Click += (_, _) =>
        {
            clearPrompt = null;
            LeaveSensitiveSurface();
            RequestSignOutAndEraseDeviceAsync();
        };
        cancel.Click += (_, _) => ClosePrompt();

        clearPrompt = ClosePrompt;
        Content = Page(
            "Sign out of this device",
            "Choose how you want to sign out of YINWYR on this device.",
            keepData,
            eraseDevice,
            cancel);
        Dispatcher.UIThread.Post(() => cancel.Focus(), DispatcherPriority.Loaded);
        Touch();
    }

    internal void ShowEraseDeviceConfirmation()
    {
        if (!CanUseWorkspace() || shell is null || vault is null) return;
        ClearLinkPage();
        EnterSensitiveSurface();

        var cancel = Primary("Cancel");
        var confirm = DangerAction("Erase now");
        var error = ErrorNote();

        void ClosePrompt()
        {
            clearPrompt = null;
            LeaveSensitiveSurface();
            ReturnToWorkspace();
        }

        cancel.Click += (_, _) => ClosePrompt();
        confirm.Click += (_, _) =>
        {
            clearPrompt = null;
            LeaveSensitiveSurface();
            RequestSignOutAndEraseDeviceAsync();
        };

        clearPrompt = ClosePrompt;
        Content = Page(
            "Erase this device?",
            "Deletes all local chats, keys, and data on this device and revokes this device's server access if reachable. Cannot be undone.",
            error,
            cancel,
            confirm);
        Dispatcher.UIThread.Post(() => cancel.Focus(), DispatcherPriority.Loaded);
        Touch();
    }

    internal void RequestLockedEraseAndRevoke()
    {
        if (stopped || stopping || locking is not null) return;
        suppressAutoOpen = true;
        ClearPendingDocumentSelection();
        notifications?.ClearAll();
        _ = ClearOwnedSensitiveClipboardAsync();
        if (activeCall is not null || incomingCall is not null) BeginCallShutdownAsync(notifyServer: true);
        operationCancellation?.Cancel();
        Begin(RunEraseDeviceAndRevokeAsync);
    }

    internal void RequestSignOutAndEraseDeviceAsync()
    {
        if (stopped || stopping || locking is not null) return;
        suppressAutoOpen = true;
        ClearPendingDocumentSelection();
        notifications?.ClearAll();
        _ = ClearOwnedSensitiveClipboardAsync();
        if (activeCall is not null || incomingCall is not null) BeginCallShutdownAsync(notifyServer: true);
        Begin(RunEraseDeviceAndRevokeAsync);
    }

    private async Task RunEraseDeviceAndRevokeAsync(CancellationToken ct)
    {
        pinLocked = false;
        pinLockView = null;
        pendingChatAfterUnlock = null;
        clearPrompt = null;
        ClearLinkPage();
        Content = Page("Erasing this device", "", Progress());

        ProtectedVault store = Store();
        AccountLifecycle? activeLifecycle = lifecycle;
        EncryptedVault? activeVault = vault;
        lifecycle = null;
        vault = null;
        pinLocked = false;
        if (activeVault is not null)
        {
            try { await DisposeWorkspaceAsync(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
            {
                System.Diagnostics.Trace.TraceWarning($"Workspace cleanup before erase failed ({ex.GetType().Name}).");
            }
        }

        bool cleared = true;
        try
        {
            if (activeLifecycle is not null)
            {
                try { await activeLifecycle.EraseLocalVaultAndSignOutAsync(revokeOnlineFirst: true, onlineTimeout: TimeSpan.FromSeconds(2.5), ct: CancellationToken.None); }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or OperationCanceledException or ObjectDisposedException) { }
            }
            else if (origin is not null && store.Presence == VaultPresence.Present)
            {
                try
                {
                    var identity = await store.TryReadDeviceIdentityForSelfRevocationAsync(CancellationToken.None);
                    if (identity is var (accountId, deviceId, serviceKey))
                    {
                        try
                        {
                            await AccountLifecycle.TryRevokeOwnDeviceAccessAsync(origin, accountId, deviceId, serviceKey,
                                TimeSpan.FromSeconds(2.5), ct: CancellationToken.None);
                        }
                        finally { CryptographicOperations.ZeroMemory(serviceKey); }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or OperationCanceledException) { }
            }

            await store.DestroyAsync(CancellationToken.None, eraseAllAppArtifacts: true);
            if (erasePlatformArtifacts is not null)
            {
                try { await erasePlatformArtifacts(CancellationToken.None); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    System.Diagnostics.Trace.TraceWarning($"Platform artifact cleanup failed ({ex.GetType().Name}).");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
        {
            cleared = false;
            System.Diagnostics.Trace.TraceWarning($"Local erase failed ({ex.GetType().Name}).");
        }

        lockMode = AppLockMode.Normal;
        signInNeeded = false;
        shell = null;
        if (!cleared) Store().SetSignedOut(true);
        ShowEntry(cleared
            ? "All local data on this device was erased."
            : "Local data could not be fully cleared. Clear this app's storage before continuing.",
            allowAutoOpen: false);
    }

    internal void ShowDeleteAccountConfirmation()
    {
        if (!CanUseWorkspace() || shell is null || vault is null || lifecycle is null) return;
        BeginWorkspace(PrepareDeleteAccountConfirmationAsync);
    }

    private async Task PrepareDeleteAccountConfirmationAsync(CancellationToken ct)
    {
        // Running inside BeginWorkspace, so `operation` is already active and CanUseWorkspace() is false here.
        if (stopped || stopping || locking is not null || shell is null || vault is null || lifecycle is null) return;
        AccountDeletionEligibility eligibility;
        try
        {
            eligibility = await lifecycle.GetAccountDeletionEligibilityAsync(ct);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            shell?.ShowOperationError("Couldn't verify account permissions on this device.");
            return;
        }
        if (!eligibility.IsApprovingDevice)
        {
            ShowEraseDeviceConfirmation();
            return;
        }
        if (!eligibility.CanDelete)
        {
            shell?.ShowOperationError(eligibility.BlockedReason ?? "Account deletion is unavailable on this device.");
            return;
        }

        ClearLinkPage();
        EnterSensitiveSurface();

        bool needsPassword = !AccountAvailability.CanSendMessages ||
            lifecycle.SessionExpiresAtUnixSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool needsDeviceCheck = verifyDevice is not null && Store().CanUseDeviceUnlock &&
            lockMode != AppLockMode.RequireUnlockKey;

        var error = ErrorNote();
        PasswordInput? passwordInput = needsPassword
            ? new PasswordInput("Password", AccountPassword.MaxLength, "Password", "Password to confirm")
            : null;

        var cancel = Primary("Cancel");
        var confirm = DangerAction(DeleteAccountActionText);

        var details = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Note("This permanently deletes your account from YINWYR."),
                Note("Your messages, contacts, and devices are removed and cannot be recovered."),
                Note("All local data on this device is erased.")
            }
        };
        if (needsDeviceCheck)
            details.Children.Add(Note("You will be asked to confirm your device identity once."));

        void ClosePrompt()
        {
            clearPrompt = null;
            passwordInput?.Clear();
            LeaveSensitiveSurface();
            ReturnToWorkspace();
        }

        cancel.Click += (_, _) => ClosePrompt();
        if (passwordInput is not null)
            passwordInput.OnKeyDown(Key.Enter, () => confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)));
        confirm.Click += async (_, _) =>
        {
            confirm.IsEnabled = false;
            cancel.IsEnabled = false;
            passwordInput?.SetEnabled(false);
            error.Text = "";
            try
            {
                await ExecuteDeleteAccountAsync(passwordInput, error, CancellationToken.None);
            }
            finally
            {
                passwordInput?.Clear();
                if (!stopped && !stopping && shell is not null && ReferenceEquals(Content, shell) == false && clearPrompt is not null)
                {
                    confirm.IsEnabled = true;
                    cancel.IsEnabled = true;
                    passwordInput?.SetEnabled(true);
                }
            }
        };

        var controls = new List<Control> { details };
        if (passwordInput is not null) controls.Add(passwordInput);
        controls.Add(error);
        controls.Add(cancel);
        controls.Add(confirm);

        clearPrompt = () =>
        {
            passwordInput?.Clear();
            ClosePrompt();
        };
        Content = Page("Delete account?", "", controls.ToArray());
        if (passwordInput is not null) Dispatcher.UIThread.Post(() => passwordInput.FocusInput(), DispatcherPriority.Loaded);
        else Dispatcher.UIThread.Post(() => cancel.Focus(), DispatcherPriority.Loaded);
        Touch();
    }

    private async Task ExecuteDeleteAccountAsync(PasswordInput? passwordInput, TextBlock error, CancellationToken ct)
    {
        if (stopped || stopping || vault is null || lifecycle is null || shell is null) return;
        var activeVault = vault;
        var activeLifecycle = lifecycle;
        string? password = passwordInput?.Text;
        if (passwordInput is not null && string.IsNullOrEmpty(password))
        {
            error.Text = "Enter your password to confirm.";
            passwordInput.FocusInput();
            return;
        }

        try
        {
            if (!await activeLifecycle.CanRetireAccountAsync(ct))
            {
                error.Text = "Only your approving device can delete this account.";
                return;
            }

            if (verifyDevice is not null && Store().CanUseDeviceUnlock && lockMode != AppLockMode.RequireUnlockKey)
            {
                if (!await ConfirmDevicePresenceAsync("Delete your YINWYR account permanently.", ct))
                    return;
            }

            Content = Page("Deleting account", "", Progress());
            await activeLifecycle.RetireAccountAsync(AdminProtector(), password, ct);
            password = null;
            passwordInput?.Clear();
            clearPrompt = null;
            LeaveSensitiveSurface();
            suppressAutoOpen = true;
            await DisposeWorkspaceAsync();
            bool cleared = true;
            try
            {
                await Store().DestroyAsync(CancellationToken.None);
                if (erasePlatformArtifacts is not null)
                {
                    try { await erasePlatformArtifacts(CancellationToken.None); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        System.Diagnostics.Trace.TraceWarning($"Platform artifact cleanup failed ({ex.GetType().Name}).");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
            {
                cleared = false;
                System.Diagnostics.Trace.TraceWarning($"Local erase after account deletion failed ({ex.GetType().Name}).");
            }
            lockMode = AppLockMode.Normal;
            signInNeeded = false;
            ShowEntry(cleared
                ? "Account deleted and local data erased."
                : "Account deleted. Local data could not be fully cleared; clear this app's storage.",
                allowAutoOpen: false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (passwordInput is not null) passwordInput.Clear();
            // User cancelled OS biometric/device verification — restore the confirmation card.
            ShowDeleteAccountConfirmationCardRestore(passwordInput, error);
        }
        catch (UnauthorizedAccessException)
        {
            if (passwordInput is not null)
            {
                error.Text = "Incorrect password.";
                passwordInput.FocusInput();
            }
            else
            {
                error.Text = "Account deletion could not be authorized on this device.";
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or CryptographicException or DeviceVerificationUnavailableException)
        {
            if (passwordInput is not null) passwordInput.Clear();
            error.Text = ex is DeviceVerificationUnavailableException
                ? ex.Message
                : "Account wasn't deleted. Check your connection and try again.";
            ShowDeleteAccountConfirmationCardRestore(passwordInput, error);
        }
    }

    private void ShowDeleteAccountConfirmationCardRestore(PasswordInput? passwordInput, TextBlock error)
    {
        if (stopped || stopping || shell is null || vault is null || lifecycle is null) return;
        var confirmBtn = DangerAction(DeleteAccountActionText);
        var cancelBtn = Primary("Cancel");
        var details = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Note("This permanently deletes your account from YINWYR."),
                Note("Your messages, contacts, and devices are removed and cannot be recovered."),
                Note("All local data on this device is erased.")
            }
        };
        if (verifyDevice is not null && Store().CanUseDeviceUnlock && lockMode != AppLockMode.RequireUnlockKey)
            details.Children.Add(Note("You will be asked to confirm your device identity once."));
        void ClosePrompt()
        {
            clearPrompt = null;
            passwordInput?.Clear();
            LeaveSensitiveSurface();
            ReturnToWorkspace();
        }
        cancelBtn.Click += (_, _) => ClosePrompt();
        confirmBtn.Click += async (_, _) =>
        {
            confirmBtn.IsEnabled = false;
            cancelBtn.IsEnabled = false;
            passwordInput?.SetEnabled(false);
            error.Text = "";
            try { await ExecuteDeleteAccountAsync(passwordInput, error, CancellationToken.None); }
            finally
            {
                passwordInput?.Clear();
                if (!stopped && !stopping && shell is not null && clearPrompt is not null)
                {
                    confirmBtn.IsEnabled = true;
                    cancelBtn.IsEnabled = true;
                    passwordInput?.SetEnabled(true);
                }
            }
        };
        var controls = new List<Control> { details };
        if (passwordInput is not null) controls.Add(passwordInput);
        controls.Add(error);
        controls.Add(cancelBtn);
        controls.Add(confirmBtn);
        clearPrompt = () => { passwordInput?.Clear(); ClosePrompt(); };
        Content = Page("Delete account?", "", controls.ToArray());
    }

    internal void RequestShowAccountNameOnLockScreen(bool enabled)
    {
        if (!CanUseWorkspace() || vault is null || shell is null) return;
        try
        {
            vault.SetShowAccountNameOnLockScreen(enabled);
            UpdateOptionalLockScreenHandleFile(enabled, vault.ReadAccountHandle());
            PresentPrivacy(vault.ReadPrivacyPreferences());
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            shell.ShowOperationError("Couldn't save the lock screen setting.");
            shell.RefreshPrivacy();
        }
    }

    private string LockScreenHandlePath()
    {
        string path = directory;
#if DEBUG
        if (debugHooks?.OverrideDirectory?.Invoke(directory) is { } overriddenDir) path = overriddenDir;
#endif
        return Path.Combine(path, "lock_screen_name.txt");
    }

    // Default is OFF: no username is ever written or shown on the lock screen unless
    // the user explicitly opts in via Settings -> Privacy. Turning it off or erasing the
    // device deletes the file immediately.
    private bool TryReadShowAccountNameOnLockScreen()
    {
        if (vault is not null)
        {
            try { return vault.ReadPrivacyPreferences().ShowAccountNameOnLockScreen; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { }
        }
        try { return File.Exists(LockScreenHandlePath()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private string? TryReadOptionalLockScreenHandle()
    {
        if (!TryReadShowAccountNameOnLockScreen()) return null;
        try
        {
            string path = LockScreenHandlePath();
            if (!File.Exists(path)) return null;
            string handle = File.ReadAllText(path).Trim();
            return string.IsNullOrWhiteSpace(handle) ? null : handle;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private void UpdateOptionalLockScreenHandleFile(bool enabled, string? accountHandle)
    {
        try
        {
            string path = LockScreenHandlePath();
            if (enabled && !string.IsNullOrWhiteSpace(accountHandle))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, accountHandle);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"Lock screen handle preference file update skipped ({ex.GetType().Name}).");
        }
    }
}
