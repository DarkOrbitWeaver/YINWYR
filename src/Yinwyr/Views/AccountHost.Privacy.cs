using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.Threading;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private bool verifyingDevicePresence;

    private void UpdateBackgroundDeliveryState()
    {
        if (backgroundDelivery is null) return;
        bool active = !stopped && !stopping && vault is not null && shell is not null && lifecycle is not null;
        backgroundDelivery.UpdateBackgroundDelivery(active, shell?.NotificationsEnabled == true, lockMode == AppLockMode.Pin);
    }

    private async Task<bool> RequestNotificationPermissionAsync()
    {
        if (backgroundDelivery is null) return true;
        bool granted;
        try { granted = await backgroundDelivery.RequestNotificationPermissionAsync(CancellationToken.None); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            granted = false;
        }
        shell?.SetNotificationPermissionState(backgroundDelivery.RequiresNotificationPermission, granted);
        return granted;
    }

    public void RefreshPlatformState()
    {
        if (shell is not null && backgroundDelivery is not null)
            shell.SetNotificationPermissionState(backgroundDelivery.RequiresNotificationPermission, backgroundDelivery.HasNotificationPermission);
        UpdateBackgroundDeliveryState();
    }

    private void ConsumePendingChat()
    {
        if (pinLocked || shell is null || pendingChatAfterUnlock is not { } chatId) return;
        pendingChatAfterUnlock = null;
        try { shell.SelectConversation(chatId); }
        catch (ArgumentException) { }
    }

    private void ShowShellContent()
    {
        if (stopping || locking is not null || pinLocked || shell is null) return;
        Content = shell;
        RequestPendingCallRefresh();
    }

    private void RequestLockMode(AppLockMode target)
    {
        if (!CanUseWorkspace() || target == lockMode) return;
        BeginWorkspace(ct => ChangeLockModeAsync(target, ct));
    }

    private async Task ChangeLockModeAsync(AppLockMode target, CancellationToken ct)
    {
        if (vault is null || shell is null || target == AppLockMode.RequireUnlockKey) return;
        var store = Store();
        if (target == AppLockMode.Pin)
        {
            if (!store.CanCreateDeviceUnlock)
                throw new InvalidOperationException("PIN lock is unavailable on this device.");
            string code;
            try
            {
                code = await ShowPinSetupAsync("Set PIN", "Set PIN", ct);
            }
            catch (OperationCanceledException)
            {
                var current = vault.ReadPrivacyPreferences();
                PresentPrivacy(current);
                throw;
            }
            vault.SetPinLock(code);
        }
        else if (target == AppLockMode.Normal)
        {
            vault.SetLockMode(AppLockMode.Normal);
        }

        lockMode = target;
        pinFailures = 0;
        UpdateBackgroundDeliveryState();
        var privacy = vault.ReadPrivacyPreferences();
        PresentPrivacy(privacy);
        ShowShellContent();
        Touch();
    }
    private void RequestChangePin()
    {
        if (!CanUseWorkspace() || lockMode != AppLockMode.Pin) return;
        BeginWorkspace(async ct =>
        {
            if (vault is null || shell is null) return;
            ct.ThrowIfCancellationRequested();
            string code = await ShowPinSetupAsync("Change PIN", "Change PIN", ct);
            vault.SetPinLock(code);
            lockMode = AppLockMode.Pin;
            pinFailures = 0;
            PresentPrivacy(vault.ReadPrivacyPreferences());
            ShowShellContent();
            Touch();
        });
    }

    private void RequestScreenProtection(bool enabled)
    {
        if (!CanUseWorkspace() || vault is null || shell is null) return;
        bool previous = vault.ReadPrivacyPreferences().ProtectScreenContent;
        try
        {
            vault.SetScreenProtection(enabled);
            if (applyScreenProtection is not null && !applyScreenProtection(enabled))
            {
                vault.SetScreenProtection(previous);
                applyScreenProtection(previous);
                shell.ShowOperationError("Couldn't change screenshot protection on this device.");
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            shell.ShowOperationError("Couldn't change screenshot protection.");
            return;
        }
        PresentPrivacy(vault.ReadPrivacyPreferences());
    }

    private void PresentPrivacy(PrivacyPreferences privacy)
    {
        var store = Store();
        shell?.SetPrivacyState(privacy, store.CanCreateDeviceUnlock,
            verifyDevice is not null && store.CanUseDeviceUnlock && privacy.LockMode != AppLockMode.RequireUnlockKey);
    }

    private void RequestDownloadVerification(bool enabled)
    {
        if (!CanUseWorkspace() || pinLocked || vault is not { } activeVault || !Store().CanUseDeviceUnlock ||
            lockMode == AppLockMode.RequireUnlockKey || verifyDevice is null) return;
        long generation = fence.CurrentGeneration;
        BeginWorkspace(async ct =>
        {
            var privacy = activeVault.ReadPrivacyPreferences();
            if (privacy.VerifyDownloads == enabled) return;
            try
            {
                string action = enabled ? "Turn on" : "Turn off";
                if (!await ConfirmDevicePresenceAsync($"{action} verification for downloads from YINWYR.", ct)) return;
                if (ct.IsCancellationRequested || !fence.IsStillValid(generation) || pinLocked ||
                    stopped || stopping || locking is not null || !ReferenceEquals(vault, activeVault)) return;
                activeVault.SetDownloadVerification(enabled);
                PresentPrivacy(activeVault.ReadPrivacyPreferences());
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (DeviceVerificationUnavailableException ex) { shell?.ShowOperationError(ex.Message); }
        });
    }

    private void EnterPinLock(string? message = null, bool cancelOperation = true)
    {
        if (pinLocked || shell is null || vault is null || lockMode != AppLockMode.Pin) return;
        pinLocked = true;
        pinFailures = 0;
        shell?.ClearHistoryCache();
        ShowPinGate(message, cancelOperation);
    }

    private void ShowPinGate(string? message, bool cancelOperation)
    {
        if (!pinLocked || shell is null || vault is null || lockMode != AppLockMode.Pin) return;
        if (!vault.ReadPrivacyPreferences().HasPin)
        {
            _ = LockAsync();
            return;
        }
        if (cancelOperation) operationCancellation?.Cancel();
        var view = new PinLockView(message);
        view.UnlockRequested += code => _ = TryUnlockPinAsync(view, code);
        view.UsePasswordRequested += UsePasswordFromPinGate;
        pinLockView = view;
        notifications?.ClearAll();
        Content = view;
        UpdateBackgroundDeliveryState();
        view.FocusPrimary();
    }

    // Android blanks the window in OnStop and builds the PIN gate again after the window is visible.
    public void RestorePinGate()
    {
        if (!pinLocked || pinLockView is not null) return;
        ShowPinGate(null, cancelOperation: false);
    }

    private async Task TryUnlockPinAsync(PinLockView view, string code)
    {
        if (!pinLocked || !ReferenceEquals(pinLockView, view) || vault is not { } activeVault) return;
        bool valid;
        try
        {
            valid = await Task.Run(() => activeVault.VerifyPin(code));
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidDataException or InvalidOperationException)
        {
            if (pinLocked && ReferenceEquals(pinLockView, view))
                view.ShowError("Couldn't check your PIN. Try again.");
            return;
        }
        if (!pinLocked || !ReferenceEquals(pinLockView, view) || !ReferenceEquals(vault, activeVault)) return;

        if (valid)
        {
            pinFailures = 0;
            pinLocked = false;
            pinLockView = null;
            ShowShellContent();
            Touch();
            UpdateBackgroundDeliveryState();
            ConsumePendingChat();
            if (pendingDocumentSelection is not null || documentPickerNotice is not null)
                Dispatcher.UIThread.Post(ResumePendingDocument);
            return;
        }

        pinFailures++;
        int remaining = LocalCodePolicy.MaxFailuresBeforeCancel - pinFailures;
        if (remaining > 0)
        {
            view.ShowError($"That PIN doesn't match. {remaining} {(remaining == 1 ? "attempt" : "attempts")} left.");
            return;
        }

        pinFailures = 0;
        RequestSignOutCore("Too many PIN attempts. Sign in with your password.");
    }

    private void UsePasswordFromPinGate()
    {
        if (!pinLocked || locking is not null) return;
        RequestSignOutCore(null);
    }

    private void RequestLock()
    {
        if (pinLocked) return;
        if (lockMode == AppLockMode.Pin && vault is not null && shell is not null)
            EnterPinLock();
    }

    // Windows session lock/suspend and Android backgrounding use the same policy.
    public void HandleSystemLock()
    {
        if (stopped || stopping || vault is null) return;
        if (exportingAttachments || verifyingDevicePresence) operationCancellation?.Cancel();
        if (lockMode == AppLockMode.Pin && shell is not null) EnterPinLock();
    }

    public void HandleAppBackground()
    {
        if (stopped || stopping || vault is null) return;
        if (shell?.ActiveViewer is VideoPlayerView video) video.PauseForBackground();
        else if (shell?.ActiveViewer is AttachmentImageView viewer) viewer.PauseForBackground();
        if (lockMode == AppLockMode.Pin && shell is not null)
        {
            pinLocked = true;
            pinFailures = 0;
            shell?.ClearHistoryCache();
            operationCancellation?.Cancel();
            notifications?.ClearAll();
            pinLockView = null;
            Content = new Border { Background = Palette.Canvas };
            UpdateBackgroundDeliveryState();
            RefreshIncomingCallNotificationForBackground();
            return;
        }
        HandleSystemLock();
        RefreshIncomingCallNotificationForBackground();
    }

    private async Task<string> ShowPinSetupAsync(string title, string actionLabel, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (stopped || stopping || locking is not null || clearPrompt is not null)
            throw new OperationCanceledException();

        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new PasswordInput("PIN", LocalCodePolicy.MaxLength, "App PIN", "PIN",
            fontSize: 22, minHeight: 56, centered: true);
        var error = ErrorNote();
        var submit = Primary(actionLabel);
        var cancel = Link("Cancel");
        var panel = Page(title, "", input, error, submit, cancel);

        bool confirming = false;
        string? first = null;

        void ResetStage()
        {
            confirming = false;
            first = null;
            input.Clear();
            input.Placeholder = "PIN";
            input.SetEnabled(true);
            error.Text = "";
            submit.IsEnabled = true;
            submit.Content = actionLabel;
        }

        void Cancel()
        {
            input.Clear();
            ResetStage();
            result.TrySetCanceled(ct.IsCancellationRequested ? ct : new CancellationToken(true));
        }

        clearPrompt = Cancel;
        submit.Click += (_, _) =>
        {
            if (ct.IsCancellationRequested) { Cancel(); return; }
            string raw = input.Text;
            if (!confirming)
            {
                var check = LocalCodePolicy.Validate(raw);
                if (!check.IsValid)
                {
                    error.Text = check.ErrorMessage ?? "Choose a stronger PIN.";
                    input.FocusInput();
                    return;
                }
                first = raw.Normalize(NormalizationForm.FormC);
                confirming = true;
                input.Clear();
                input.Placeholder = "Re-enter PIN";
                input.FocusInput();
                error.Text = "";
                submit.Content = actionLabel;
                return;
            }

            string normalized = raw.Normalize(NormalizationForm.FormC);
            if (!string.Equals(normalized, first, StringComparison.Ordinal))
            {
                input.Clear();
                ResetStage();
                error.Text = "PINs don't match.";
                input.FocusInput();
                return;
            }

            string code = normalized;
            input.Clear();
            ResetStage();
            result.TrySetResult(code);
        };
        cancel.Click += (_, _) => Cancel();
        input.OnKeyDown(Key.Enter, () => submit.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)));
        input.OnKeyDown(Key.Escape, Cancel);

        using var registration = ct.Register(() => Dispatcher.UIThread.Post(Cancel));
        Content = panel;
        Touch();
        input.FocusInput();
        try { return await result.Task; }
        finally
        {
            input.Clear();
            clearPrompt = null;
        }
    }
}
