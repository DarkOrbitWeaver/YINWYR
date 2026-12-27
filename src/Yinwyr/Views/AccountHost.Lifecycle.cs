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
    internal const string EraseDeviceButtonText = "Erase this device";
    internal const string SignOutKeepDataText = "Sign out (keep data)";
    internal const string SignOutAndEraseText = "Sign out & erase";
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
        eraseDevice.Click += (_, _) => ShowEraseDeviceConfirmationCore();
        cancel.Click += (_, _) => ClosePrompt();

        clearPrompt = ClosePrompt;
        Content = Page(
            "Sign out",
            "Keep data leaves messages and files on this device. Erase removes them.",
            keepData,
            eraseDevice,
            cancel);
        Dispatcher.UIThread.Post(() => cancel.Focus(), DispatcherPriority.Loaded);
        Touch();
    }

    internal void ShowEraseDeviceConfirmation()
    {
        if (!CanUseWorkspace() || shell is null || vault is null) return;
        ShowEraseDeviceConfirmationCore();
    }

    private void ShowEraseDeviceConfirmationCore()
    {
        if (shell is null || vault is null) return;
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
            "Erases local data and revokes this device if online. Cannot be undone.",
            error,
            cancel,
            confirm);
        Dispatcher.UIThread.Post(() => cancel.Focus(), DispatcherPriority.Loaded);
        Touch();
    }

    internal void ShowLockedEraseConfirmation()
    {
        if (stopped || stopping || locking is not null) return;
        ClearLinkPage();
        EnterSensitiveSurface();

        var cancel = Primary("Cancel");
        var confirm = DangerAction("Erase now");

        void ClosePrompt()
        {
            clearPrompt = null;
            LeaveSensitiveSurface();
            ShowEntry(null, allowAutoOpen: false);
        }

        cancel.Click += (_, _) => ClosePrompt();
        confirm.Click += (_, _) =>
        {
            clearPrompt = null;
            LeaveSensitiveSurface();
            RequestLockedEraseAndRevoke();
        };

        clearPrompt = ClosePrompt;
        Content = Page(
            "Erase this device?",
            "Erases local data and revokes this device if online. Cannot be undone.",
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
        bool revoked = false;
        if (activeLifecycle is not null)
        {
            try
            {
                revoked = await activeLifecycle.EraseLocalVaultAndSignOutAsync(
                    revokeOnlineFirst: true, onlineTimeout: TimeSpan.FromSeconds(2.5), ct: CancellationToken.None);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or
                InvalidOperationException or OperationCanceledException or CryptographicException or Microsoft.Data.Sqlite.SqliteException) { }
        }
        await CloseWorkspaceForEraseAsync();

        if (activeLifecycle is null && origin is not null && store.Presence == VaultPresence.Present)
        {
            try
            {
                var identity = await store.TryReadDeviceIdentityForSelfRevocationAsync(CancellationToken.None);
                if (identity is var (accountId, deviceId, serviceKey))
                {
                    try
                    {
                        revoked = await AccountLifecycle.TryRevokeOwnDeviceAccessAsync(origin, accountId, deviceId, serviceKey,
                            TimeSpan.FromSeconds(2.5), ct: CancellationToken.None);
                    }
                    finally { CryptographicOperations.ZeroMemory(serviceKey); }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or
                InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or OperationCanceledException) { }
        }

        bool cleared = await DestroyLocalAppArtifactsAsync(store);
        lockMode = AppLockMode.Normal;
        signInNeeded = false;
        if (store.Presence != VaultPresence.Absent) store.SetSignedOut(true);
        ShowEntry(EraseResultMessage(cleared, revoked), allowAutoOpen: false);
    }

    private async Task CloseWorkspaceForEraseAsync()
    {
        if (shell is null && lifecycle is null && vault is null) return;
        var closingLifecycle = lifecycle;
        var closingVault = vault;
        try { await DisposeWorkspaceAsync(); }
        catch (Exception ex) when (IsEraseCleanupFailure(ex))
        {
            System.Diagnostics.Trace.TraceWarning($"Workspace cleanup before erase failed ({ex.GetType().Name}).");
            shell = null;
            lifecycle = null;
            vault = null;
            try
            {
                if (closingLifecycle is not null) await closingLifecycle.DisposeAsync();
                closingVault?.Dispose();
            }
            catch (Exception closeError) when (IsEraseCleanupFailure(closeError))
            {
                System.Diagnostics.Trace.TraceWarning($"Vault close before erase failed ({closeError.GetType().Name}).");
            }
        }
    }

    private static bool IsEraseCleanupFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or
        CryptographicException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or OperationCanceledException;

    private async Task<bool> DestroyLocalAppArtifactsAsync(ProtectedVault store)
    {
        bool cleared = true;
        try
        {
            await store.DestroyAsync(CancellationToken.None, eraseAllAppArtifacts: true);
        }
        catch (Exception ex) when (IsEraseCleanupFailure(ex))
        {
            cleared = false;
            System.Diagnostics.Trace.TraceWarning($"Local erase failed ({ex.GetType().Name}).");
        }
        if (erasePlatformArtifacts is not null)
        {
            try { await erasePlatformArtifacts(CancellationToken.None); }
            catch (Exception ex) when (IsEraseCleanupFailure(ex))
            {
                cleared = false;
                System.Diagnostics.Trace.TraceWarning($"Platform artifact cleanup failed ({ex.GetType().Name}).");
            }
        }
        return cleared && store.Presence == VaultPresence.Absent;
    }

    internal static string EraseResultMessage(bool cleared, bool revoked) =>
        !cleared && !revoked ? "Couldn't clear all local data. Clear app storage. Online removal was not confirmed."
        : !cleared ? "Couldn't clear all local data. Clear app storage before continuing."
        : revoked ? "Local data erased."
        : "Local data erased. The service didn't confirm that this device was removed. Remove it from your approving device.";

    internal void ShowDeleteAccountConfirmation()
    {
        if (!CanUseWorkspace() || shell is null || vault is null || lifecycle is null) return;
        BeginWorkspace(PrepareDeleteAccountConfirmationAsync);
    }

    private CancellationTokenSource? deleteAccountCancellation;

    private async Task PrepareDeleteAccountConfirmationAsync(CancellationToken ct)
    {
        // Running inside BeginWorkspace, so `operation` is already active and CanUseWorkspace() is false here.
        if (stopped || stopping || locking is not null || pinLocked || platformContentHidden ||
            shell is null || vault is null || lifecycle is null) return;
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
            ShowEraseDeviceConfirmationCore();
            return;
        }
        if (!eligibility.CanDelete)
        {
            shell?.ShowOperationError(eligibility.BlockedReason ?? "Account deletion is unavailable on this device.");
            return;
        }

        ct.ThrowIfCancellationRequested();
        ClearLinkPage();
        EnterSensitiveSurface();

        bool needsPassword = !AccountAvailability.CanSendMessages ||
            lifecycle.SessionExpiresAtUnixSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var error = ErrorNote();
        PasswordInput? passwordInput = needsPassword
            ? new PasswordInput("Password", AccountPassword.MaxLength, "Password", "password")
            : null;
        RenderDeleteAccountConfirmation(passwordInput, error);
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

            ct.ThrowIfCancellationRequested();
            await activeLifecycle.RetireAccountAsync(AdminProtector(), password, ct);
            password = null;
            passwordInput?.Clear();
            clearPrompt = null;
            LeaveSensitiveSurface();
            suppressAutoOpen = true;
            await CloseWorkspaceForEraseAsync();
            bool cleared = await DestroyLocalAppArtifactsAsync(Store());
            lockMode = AppLockMode.Normal;
            signInNeeded = false;
            ShowEntry(cleared
                ? "Account deleted."
                : "Account deleted. Clear app storage to finish erasing local data.",
                allowAutoOpen: false);
        }
        catch (OperationCanceledException)
        {
            passwordInput?.Clear();
        }
        catch (UnauthorizedAccessException)
        {
            if (passwordInput is not null)
            {
                passwordInput.Clear();
                error.Text = "Incorrect password.";
            }
            else
            {
                error.Text = "Account deletion could not be authorized on this device.";
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or
            InvalidOperationException or CryptographicException or DeviceVerificationUnavailableException or
            TimeoutException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (passwordInput is not null) passwordInput.Clear();
            error.Text = ex is DeviceVerificationUnavailableException
                ? ex.Message
                : "Couldn't confirm deletion. Check your connection and try again.";
        }
    }

    private void RenderDeleteAccountConfirmation(PasswordInput? passwordInput, TextBlock error)
    {
        if (stopped || stopping || pinLocked || platformContentHidden || shell is null || vault is null || lifecycle is null)
            return;
        var cancel = Primary("Cancel");
        var confirm = DangerAction(DeleteAccountActionText);
        var controls = new List<Control>();
        if (passwordInput is not null) controls.Add(passwordInput);
        controls.Add(error);
        controls.Add(cancel);
        controls.Add(confirm);
        var page = Page("Delete account?", "Permanently deletes your account and local data. Cannot be undone.", controls.ToArray());

        void ClosePrompt()
        {
            clearPrompt = null;
            deleteAccountCancellation?.Cancel();
            passwordInput?.Clear();
            LeaveSensitiveSurface();
            ReturnToWorkspace();
        }

        cancel.Click += (_, _) => ClosePrompt();
        if (passwordInput is not null)
            passwordInput.OnKeyDown(Key.Enter, () => confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)));
        confirm.Click += async (_, _) =>
        {
            if (!ReferenceEquals(Content, page) || !CanUseWorkspace() || pinLocked || platformContentHidden ||
                deleteAccountCancellation is not null) return;
            using var deletion = new CancellationTokenSource();
            deleteAccountCancellation = deletion;
            confirm.IsEnabled = false;
            confirm.Content = "Deleting…";
            cancel.IsEnabled = false;
            passwordInput?.SetEnabled(false);
            error.Text = "";
            try
            {
                await ExecuteDeleteAccountAsync(passwordInput, error, deletion.Token);
            }
            finally
            {
                deleteAccountCancellation = null;
                passwordInput?.Clear();
                if (ReferenceEquals(Content, page))
                {
                    confirm.Content = DeleteAccountActionText;
                    confirm.IsEnabled = true;
                    cancel.IsEnabled = true;
                    passwordInput?.SetEnabled(true);
                }
            }
        };

        clearPrompt = ClosePrompt;
        Content = page;
        if (passwordInput is not null) Dispatcher.UIThread.Post(() => passwordInput.FocusInput(), DispatcherPriority.Loaded);
        else Dispatcher.UIThread.Post(() => cancel.Focus(), DispatcherPriority.Loaded);
        Touch();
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
                if (Path.GetDirectoryName(path) is { } parent)
                    Directory.CreateDirectory(parent);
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
