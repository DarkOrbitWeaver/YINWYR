using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private bool verifyingDevicePresence;
    private bool platformContentHidden;
    private bool privacySurfacesHidden;
    private bool privacySurfacesSynced;

    // platformContentHidden reflects the OS/keyguard/session lock only. Ordinary
    // backgrounding stays usable in Normal mode; PIN mode locks through pinLocked.
    private bool IsContentPrivate =>
        platformContentHidden || pinLocked || stopped || stopping || locking is not null ||
        shell is null || vault is null || !ReferenceEquals(Content, shell);

    private void ApplyPrivacySurfaces(bool clearExisting = false)
    {
        bool hidden = IsContentPrivate;
        bool changed = hidden != privacySurfacesHidden;
        bool first = !privacySurfacesSynced;
        privacySurfacesSynced = true;
        privacySurfacesHidden = hidden;
        if (clearExisting || (hidden && changed)) notifications?.ClearAll();
        if (hidden && (changed || clearExisting)) _ = ClearOwnedSensitiveClipboardAsync();
        if (changed || first) notifications?.SetContentHidden(hidden);
    }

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
        // OS/keyguard lock is owned by HandleSystemLock/HandleSystemUnlock; this
        // foreground refresh must not clear lock state unconditionally.
        if (!platformContentHidden && !pinLocked && ReferenceEquals(Content, shell) &&
            (isForeground?.Invoke() ?? true) && shell?.ActiveViewer is AttachmentImageView viewer)
            viewer.ResumeForForeground();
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
        ApplyPrivacySurfaces();
        if (!platformContentHidden && (isForeground?.Invoke() ?? true) &&
            shell.ActiveViewer is AttachmentImageView viewer)
            viewer.ResumeForForeground();
        RequestPendingCallRefresh();
    }

#if YINWYR_PERFORMANCE_TRACE
    public void TraceNextFrame(string stage, long started)
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        top.RequestAnimationFrame(_ => Yinwyr.Core.PerformanceTrace.Record(stage,
            Yinwyr.Core.PerformanceTrace.Microseconds(started, Yinwyr.Core.PerformanceTrace.Timestamp())));
    }
#endif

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
        vault.ResetPinFailures();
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
            vault.ResetPinFailures();
            PresentPrivacy(vault.ReadPrivacyPreferences());
            ShowShellContent();
            Touch();
        });
    }

    private int sensitiveSurfaceDepth;
    private const string ScreenProtectionUnavailable = "Screen protection is unavailable. Try again.";
    private sealed class ScreenProtectionException() : IOException(ScreenProtectionUnavailable);

    // Recovery keys, private-key prompts and PIN setup must not be capturable
    // even when the ordinary screenshot setting is off.
    private bool EnterSensitiveSurface(bool requireProtection = false)
    {
        bool first = Interlocked.Increment(ref sensitiveSurfaceDepth) == 1;
        if (!first && !requireProtection) return true;
        if (applyScreenProtection?.Invoke(true) != false || !requireProtection) return true;
        LeaveSensitiveSurface();
        return false;
    }

    private void LeaveSensitiveSurface()
    {
        int depth = Interlocked.Decrement(ref sensitiveSurfaceDepth);
        if (depth > 0) return;
        if (depth < 0)
        {
            Interlocked.Exchange(ref sensitiveSurfaceDepth, 0);
            return;
        }
        applyScreenProtection?.Invoke(ScreenProtectionEnabledForCurrentState());
    }

    private bool ScreenProtectionEnabledForCurrentState()
    {
        if (shell?.ProtectScreenContent == true) return true;
        try { return vault?.ReadPrivacyPreferences().ProtectScreenContent == true; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            return true;
        }
    }

    private bool ApplyScreenProtectionPreference(bool enabled)
    {
        bool requested = enabled || Volatile.Read(ref sensitiveSurfaceDepth) > 0;
        notifications?.SetScreenProtected(requested);
        if (applyScreenProtection is null) return true;
        return applyScreenProtection(requested);
    }

    private void RequestFindable(bool findable)
    {
        if (!CanUseContacts()) return;
        BeginWorkspace(async ct =>
        {
            await lifecycle!.SetDiscoveryModeAsync(!findable, AdminProtector(), ct);
            shell?.RefreshPrivacy();
        });
    }

    private void RequestScreenProtection(bool enabled)
    {
        if (!CanUseWorkspace() || vault is null || shell is null) return;
        bool previous = vault.ReadPrivacyPreferences().ProtectScreenContent;
        try
        {
            vault.SetScreenProtection(enabled);
            if (!ApplyScreenProtectionPreference(enabled))
            {
                vault.SetScreenProtection(previous);
                ApplyScreenProtectionPreference(previous);
                shell.ShowOperationError("Couldn't change screen protection on this device.");
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            shell.ShowOperationError("Couldn't change screen protection.");
            return;
        }
        PresentPrivacy(vault.ReadPrivacyPreferences());
    }

    private void RequestCleanMediaMetadata(bool enabled)
    {
        if (!CanUseWorkspace() || vault is null || shell is null) return;
        try
        {
            vault.SetCleanMediaMetadata(enabled);
            PresentPrivacy(vault.ReadPrivacyPreferences());
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            shell.ShowOperationError("Couldn't save the media metadata setting.");
            shell.RefreshPrivacy();
        }
    }

    private void PresentPrivacy(PrivacyPreferences privacy)
    {
        groupTypingEnabled = AccountLifecycle.GroupTypingAvailable &&
            privacy.ShowTypingIndicators && privacy.ShowGroupTypingIndicators;
        if (!groupTypingEnabled) SuspendGroupTyping();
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
        SuspendGroupTyping();
        EndPromptsForLock();
        shell.CancelWallpaperPicker();
        StopPlaybackForLock();
        shell?.ClearHistoryCache();
        ShowPinGate(message, cancelOperation);
    }

    private void EndPromptsForLock()
    {
        CancelActiveLinkFlow(cancelRemoteOffer: true);
        ClearLinkPage();
        clearPrompt?.Invoke();
    }

    private void ShowPinGate(string? message, bool cancelOperation)
    {
        if (!pinLocked || shell is null || vault is null || lockMode != AppLockMode.Pin) return;
        if (!vault.ReadPrivacyPreferences().HasPin)
        {
            _ = LockAsync();
            return;
        }
        if (vault.ReadPinFailures() >= LocalCodePolicy.MaxFailuresBeforeCancel)
        {
            _ = SignOutFromPinGateAsync(erase: true);
            return;
        }
        if (cancelOperation) operationCancellation?.Cancel();
        bool showAccountName = vault.ReadPrivacyPreferences().ShowAccountNameOnLockScreen;
        string? lockMessage = message;
        if (showAccountName && !string.IsNullOrWhiteSpace(vault.ReadAccountHandle()))
            lockMessage = string.IsNullOrWhiteSpace(lockMessage) ? $"@{vault.ReadAccountHandle()}" : $"@{vault.ReadAccountHandle()} · {lockMessage}";
        var view = new PinLockView(lockMessage, shell.TextScale);
        view.UnlockRequested += code => _ = TryUnlockPinAsync(view, code);
        view.UsePasswordRequested += UsePasswordFromPinGate;
        view.EraseDeviceRequested += RequestLockedEraseAndRevoke;
        pinLockView = view;
        Content = view;
        ApplyPrivacySurfaces(clearExisting: true);
        UpdateBackgroundDeliveryState();
        FocusEntryPage(view.FocusPrimary);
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
#if YINWYR_PERFORMANCE_TRACE
        long started = Yinwyr.Core.PerformanceTrace.Timestamp();
#endif
        // Count the attempt before checking, so killing the app mid-check cannot skip it. A correct
        // PIN resets the counter below. Without a count there is no check, or guesses would be free.
        int failures;
        try { failures = await Task.Run(activeVault.AddPinFailure); }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidDataException or InvalidOperationException)
        {
            if (pinLocked && ReferenceEquals(pinLockView, view)) view.ShowError("Couldn't check your PIN. Try again.");
            return;
        }
        if (!pinLocked || !ReferenceEquals(pinLockView, view) || !ReferenceEquals(vault, activeVault)) return;
        if (failures > LocalCodePolicy.MaxFailuresBeforeCancel)
        {
            // Cap was already exhausted (e.g. process killed before erase completed); finish erase now.
            await SignOutFromPinGateAsync(erase: true);
            return;
        }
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
            // An unreadable vault must not grant free retries, so this keeps its counted attempt.
            if (pinLocked && ReferenceEquals(pinLockView, view))
            {
                int attemptsLeft = LocalCodePolicy.MaxFailuresBeforeCancel - failures;
                if (attemptsLeft > 0)
                    view.ShowError($"Couldn't check your PIN. {attemptsLeft} {(attemptsLeft == 1 ? "attempt" : "attempts")} left.");
                else
                    await SignOutFromPinGateAsync(erase: true);
            }
            return;
        }
        if (!pinLocked || !ReferenceEquals(pinLockView, view) || !ReferenceEquals(vault, activeVault)) return;

        if (valid)
        {
            activeVault.ResetPinFailures();
            pinLocked = false;
            pinLockView = null;
            ShowShellContent();
#if YINWYR_PERFORMANCE_TRACE
            TraceNextFrame("pin-unlock-frame-request-us", started);
#endif
            if (!platformContentHidden && shell?.ActiveViewer is AttachmentImageView viewer)
                viewer.ResumeForForeground();
            Touch();
            UpdateBackgroundDeliveryState();
            if (lifecycle is { } owner) _ = FlushGroupSendsAndRefreshAsync(owner);
            ConsumePendingChat();
            if (pendingDocumentSelection is not null || documentPickerNotice is not null)
                Dispatcher.UIThread.Post(ResumePendingDocument);
            return;
        }

        int remaining = LocalCodePolicy.MaxFailuresBeforeCancel - failures;
        if (remaining > 0)
        {
            view.ShowError($"Wrong PIN. {remaining} {(remaining == 1 ? "attempt" : "attempts")} left before this device is erased.");
            return;
        }

        await SignOutFromPinGateAsync(erase: true);
    }

    private const string PinLockoutMessage =
        "Too many PIN attempts. You were signed out and your messages on this device were deleted. Recover your account or link this device again.";

    private void UsePasswordFromPinGate() => _ = SignOutFromPinGateAsync(erase: false);

    private async Task SignOutFromPinGateAsync(bool erase)
    {
        if (!pinLocked || locking is not null || vault is not { } activeVault) return;
        pinLockView?.SetBusy(true);
        if (operation is { } pending)
        {
            operationCancellation?.Cancel();
            await pending;
        }
        if (!pinLocked || !ReferenceEquals(vault, activeVault)) return;
        RequestSignOutCore(erase ? PinLockoutMessage : null, destroyLocalVault: erase);
    }

    private void RequestLock()
    {
        if (pinLocked || stopped || stopping || locking is not null || vault is null || shell is null) return;
        if (lockMode == AppLockMode.Pin)
        {
            _ = ClearOwnedSensitiveClipboardAsync();
            EnterPinLock();
        }
        else
        {
            _ = ClearOwnedSensitiveClipboardAsync();
            _ = LockAsync();
        }
    }

    // OS/keyguard/session lock hides every surface. Android backgrounding alone
    // stays usable in Normal mode and still locks in PIN mode.
    public void HandleSystemLock()
    {
        if (stopped || stopping || vault is null) return;
        if (exportingAttachments || verifyingDevicePresence) operationCancellation?.Cancel();
        _ = ClearOwnedSensitiveClipboardAsync();
        platformContentHidden = true;
        SuspendGroupTyping();
        shell?.CancelWallpaperPicker();
        if (!pinLocked && lockMode == AppLockMode.Pin && shell is not null) EnterPinLock();
        else
        {
            EndPromptsForLock();
            StopPlaybackForLock();
        }
        ApplyPrivacySurfaces(clearExisting: true);
        RefreshIncomingCallNotificationForBackground();
    }

    public void HandleSystemUnlock()
    {
        if (stopped || stopping || vault is null || !platformContentHidden) return;
        platformContentHidden = false;
        ApplyPrivacySurfaces();
        bool foreground = isForeground?.Invoke() ?? false;
        if (incomingCall is not null)
        {
            notifications?.ClearCall();
            if (!foreground) RefreshIncomingCallNotificationForBackground();
        }
        if (!pinLocked && ReferenceEquals(Content, shell) && foreground &&
            shell?.ActiveViewer is AttachmentImageView viewer)
            viewer.ResumeForForeground();
        RequestPendingCallRefresh();
    }

    public void HandleAppBackground()
    {
        if (stopped || stopping || vault is null) return;
        SuspendGroupTyping();
        // Platform schedules a grace-period sensitive clipboard clear so users can leave to paste a recovery key.
        if (shell?.ActiveViewer is AttachmentImageView viewer) viewer.PauseForBackground();
        if (lockMode == AppLockMode.Pin && shell is not null)
        {
            pinLocked = true;
            EndPromptsForLock();
            shell.CancelWallpaperPicker();
            _ = StopMediaPlaybackAsync();
            shell?.ClearHistoryCache();
            operationCancellation?.Cancel();
            pinLockView = null;
            Content = new Border { Background = Palette.Canvas };
            ApplyPrivacySurfaces(clearExisting: true);
        }
        else
        {
            if (exportingAttachments || verifyingDevicePresence) operationCancellation?.Cancel();
            ApplyPrivacySurfaces();
        }
        UpdateBackgroundDeliveryState();
        RefreshIncomingCallNotificationForBackground();
    }

    private void StopPlaybackForLock()
    {
        if (shell?.ActiveViewer is AttachmentImageView viewer) viewer.PauseForBackground();
        _ = StopMediaPlaybackAsync();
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
        var reenter = Note("Re-enter your PIN to confirm.");
        reenter.IsVisible = false;
        var panel = Page(title, "", reenter, input, error, submit, cancel);

        bool confirming = false;
        string? first = null;

        void ResetStage()
        {
            confirming = false;
            first = null;
            input.Clear();
            input.Placeholder = "PIN";
            input.SetFieldName("App PIN");
            reenter.IsVisible = false;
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
                input.SetFieldName("Re-enter PIN");
                reenter.IsVisible = true;
                input.FocusInput();
                error.Text = "";
                submit.Content = "Confirm PIN";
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

        if (!EnterSensitiveSurface(requireProtection: true))
        {
            clearPrompt = null;
            throw new ScreenProtectionException();
        }
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(Cancel));
        Content = panel;
        Touch();
        FocusEntryPage(input.FocusInput);
        try { return await result.Task; }
        finally
        {
            input.Clear();
            clearPrompt = null;
            LeaveSensitiveSurface();
        }
    }
}
