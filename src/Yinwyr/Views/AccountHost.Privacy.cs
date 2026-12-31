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
    private readonly SemaphoreSlim pinCheck = new(1, 1);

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
        if (lockedWake is not null && vault is null && !stopped && !stopping)
        {
            backgroundDelivery.UpdateBackgroundDelivery(true, true, false);
            return;
        }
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
        ScheduleAttachmentOpenCleanup();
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
        if (!CanUseWorkspace() || lockMode == AppLockMode.RequireUnlockKey || target == lockMode) return;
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
    private bool screenProtectionPreference;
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
        ApplyScreenProtectionPreference(screenProtectionPreference);
    }

    private bool ApplyScreenProtectionPreference(bool enabled)
    {
        screenProtectionPreference = enabled;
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
        bool previous = screenProtectionPreference;
        try
        {
            vault.SetScreenProtection(enabled);
            if (!ApplyScreenProtectionPreference(enabled))
            {
                vault.SetScreenProtection(previous);
                ApplyScreenProtectionPreference(previous);
                shell.ShowOperationError("Couldn't change screen protection on this device.");
                shell.RefreshPrivacy();
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            shell.ShowOperationError("Couldn't change screen protection.");
            shell.RefreshPrivacy();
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
        shell?.SetPrivacyState(privacy, privacy.LockMode != AppLockMode.RequireUnlockKey && store.CanCreateDeviceUnlock,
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
        Content = new Border { Background = Palette.Canvas };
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
        if (!pinLocked || shell is null || vault is not { } activeVault || lockMode != AppLockMode.Pin) return;
        var view = new PinLockView(message, shell.TextScale);
        view.SetBusy(true);
        view.UnlockRequested += code => _ = TryUnlockPinAsync(view, code);
        view.UsePasswordRequested += UsePasswordFromPinGate;
        view.EraseDeviceRequested += RequestLockedEraseAndRevoke;
        pinLockView = view;
        Content = view;
        ApplyPrivacySurfaces(clearExisting: true);
        if (cancelOperation) operationCancellation?.Cancel();
        UpdateBackgroundDeliveryState();
        _ = LoadPinGateAsync(view, activeVault, message);
    }

    private async Task LoadPinGateAsync(PinLockView view, EncryptedVault activeVault, string? message)
    {
        (int Failures, string? Handle) gate;
        await pinCheck.WaitAsync();
        try { gate = await Task.Run(activeVault.ReadPinGate); }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidDataException or InvalidOperationException)
        {
            if (IsCurrentPinGate(view, activeVault)) view.DisablePin("Couldn't check your PIN. Use your password.");
            return;
        }
        finally { pinCheck.Release(); }
        if (!IsCurrentPinGate(view, activeVault)) return;
        if (gate.Failures >= LocalCodePolicy.MaxFailuresBeforeCancel)
        {
            await SignOutFromPinGateAsync(erase: true);
            return;
        }
        if (!string.IsNullOrWhiteSpace(gate.Handle))
            view.SetMessage(string.IsNullOrWhiteSpace(message) ? $"@{gate.Handle}" : $"@{gate.Handle} · {message}");
        view.SetBusy(false);
        FocusEntryPage(view.FocusPrimary);
    }

    private bool IsCurrentPinGate(PinLockView view, EncryptedVault activeVault) =>
        !stopped && !stopping && locking is null && pinLocked &&
        ReferenceEquals(pinLockView, view) && ReferenceEquals(vault, activeVault) && ReferenceEquals(Content, view);

    // Android blanks the window in OnStop and builds the PIN gate again after the window is visible.
    public void RestorePinGate()
    {
        if (!pinLocked || pinLockView is not null) return;
        ShowPinGate(null, cancelOperation: false);
    }

    private async Task TryUnlockPinAsync(PinLockView view, string code)
    {
        if (vault is not { } activeVault || !IsCurrentPinGate(view, activeVault)) return;
#if YINWYR_PERFORMANCE_TRACE
        long started = Yinwyr.Core.PerformanceTrace.Timestamp();
#endif
        (int Failures, bool Valid) attempt;
        await pinCheck.WaitAsync();
        try
        {
            if (!IsCurrentPinGate(view, activeVault)) return;
            attempt = await Task.Run(() =>
            {
                // Persist the attempt first so a restart cannot skip it.
                int failures = activeVault.AddPinFailure();
                bool valid = failures <= LocalCodePolicy.MaxFailuresBeforeCancel && activeVault.VerifyPin(code);
                if (valid) activeVault.ResetPinFailures();
                return (failures, valid);
            });
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidDataException or InvalidOperationException)
        {
            if (IsCurrentPinGate(view, activeVault)) view.DisablePin("Couldn't check your PIN. Use your password.");
            return;
        }
        finally { pinCheck.Release(); }
        if (!IsCurrentPinGate(view, activeVault)) return;

        if (attempt.Valid)
        {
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
            RequestGroupSends();
            ConsumePendingChat();
            if (pendingDocumentSelection is not null || documentPickerNotice is not null)
                Dispatcher.UIThread.Post(ResumePendingDocument);
            return;
        }

        int remaining = LocalCodePolicy.MaxFailuresBeforeCancel - attempt.Failures;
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
        if (stopped || stopping) return;
        platformContentHidden = true;
        if (vault is null) return;
        if (exportingAttachments || verifyingDevicePresence) operationCancellation?.Cancel();
        _ = ClearOwnedSensitiveClipboardAsync();
        if (lockMode == AppLockMode.RequireUnlockKey)
        {
            _ = LockAsync();
            return;
        }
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
        if (stopped || stopping || !platformContentHidden) return;
        platformContentHidden = false;
        ApplyPrivacySurfaces();
        if (vault is null) return;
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
        if (lockMode == AppLockMode.RequireUnlockKey)
        {
            _ = LockAsync();
            return;
        }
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
