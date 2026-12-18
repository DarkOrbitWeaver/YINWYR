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
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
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
        if (!stopping && locking is null && !pinLocked && shell is not null) Content = shell;
    }

    private void RequestLockMode(AppLockMode target)
    {
        if (!CanUseWorkspace() || target == lockMode) return;
        BeginWorkspace(ct => ChangeLockModeAsync(target, ct));
    }

    private async Task ChangeLockModeAsync(AppLockMode target, CancellationToken ct)
    {
        if (vault is null || shell is null) return;
        var store = Store();
        var previous = lockMode;

        if (target == AppLockMode.RequireUnlockKey)
        {
            // Removing quick unlock first keeps the secure state true even if the process stops early.
            store.DisableDeviceUnlock();
            vault.SetLockMode(AppLockMode.RequireUnlockKey);
        }
        else if (target == AppLockMode.Normal)
        {
            if (previous == AppLockMode.RequireUnlockKey)
            {
                await store.EnableDeviceUnlockAsync(vault, ct);
                ct.ThrowIfCancellationRequested();
            }
            vault.SetLockMode(AppLockMode.Normal);
        }
        else if (target == AppLockMode.Pin)
        {
            if (!store.CanCreateDeviceUnlock)
                throw new InvalidOperationException("PIN app lock needs device convenience unlock, which is unavailable here.");
            string code = await ShowPinSetupAsync("Set app PIN",
                "Use at least 6 digits. Longer codes can include letters and spaces. Your PIN stays on this device.",
                "Set PIN", ct);
            bool hadEnvelope = store.HasDeviceUnlock;
            vault.SetPinLock(code);
            try
            {
                if (!hadEnvelope) await store.EnableDeviceUnlockAsync(vault, ct);
            }
            catch
            {
                // Keep the previous mode when quick unlock could not be stored.
                vault.SetLockMode(previous);
                throw;
            }
        }

        lockMode = target;
        pinFailures = 0;
        UpdateBackgroundDeliveryState();
        var privacy = vault.ReadPrivacyPreferences();
        shell.SetPrivacyState(privacy.LockMode, privacy.HasPin, store.CanCreateDeviceUnlock);
        ShowShellContent();
        Touch();
    }

    private void RequestChangePin()
    {
        if (!CanUseWorkspace() || lockMode != AppLockMode.Pin) return;
        BeginWorkspace(async ct =>
        {
            if (vault is null || shell is null) return;
            await Store().VerifyUnlockAsync(vault, ct);
            ct.ThrowIfCancellationRequested();
            string code = await ShowPinSetupAsync("Change app PIN",
                "Confirm with your saved unlock key, then choose a new PIN. Use at least 6 digits; longer codes can include letters and spaces.",
                "Change PIN", ct);
            vault.SetPinLock(code);
            lockMode = AppLockMode.Pin;
            pinFailures = 0;
            shell.SetPrivacyState(lockMode, true, Store().CanCreateDeviceUnlock);
            ShowShellContent();
            Touch();
        });
    }

    private void EnterPinLock(string? message = null, bool cancelOperation = true)
    {
        if (pinLocked || shell is null || vault is null || lockMode != AppLockMode.Pin) return;
        pinLocked = true;
        pinFailures = 0;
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
        view.UseSavedKeyRequested += UseSavedKeyFromPinGate;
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
            return;
        }

        pinFailures++;
        int remaining = LocalCodePolicy.MaxFailuresBeforeCancel - pinFailures;
        if (remaining > 0)
        {
            view.ShowError($"That PIN doesn't match. {remaining} {(remaining == 1 ? "attempt" : "attempts")} left.");
            return;
        }

        view.ShowError("Too many attempts.");
        suppressAutoOpen = true;
        string message = "Too many PIN attempts. Enter your saved unlock key to open YINWYR.";
        try { Store().DisableDeviceUnlock(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            vault?.SetLockMode(AppLockMode.RequireUnlockKey);
            lockMode = AppLockMode.RequireUnlockKey;
            message = "Too many PIN attempts. Enter your saved unlock key to open YINWYR. Quick unlock could not be cleared.";
        }
        _ = LockAsync(message);
    }

    private void UseSavedKeyFromPinGate()
    {
        if (!pinLocked || locking is not null) return;
        suppressAutoOpen = true;
        string message = "Enter your saved unlock key to open YINWYR.";
        try { Store().DisableDeviceUnlock(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            vault?.SetLockMode(AppLockMode.RequireUnlockKey);
            lockMode = AppLockMode.RequireUnlockKey;
            message = "Enter your saved unlock key to open YINWYR. Quick unlock could not be cleared.";
        }
        _ = LockAsync(message);
    }

    private void RequestLock()
    {
        if (pinLocked) return;
        if (lockMode == AppLockMode.Pin && vault is not null && shell is not null)
        {
            EnterPinLock();
            return;
        }
        string? message = null;
        try { Store().DisableDeviceUnlock(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // Refuse auto-open on the next launch even if the stale envelope remains.
            vault?.SetLockMode(AppLockMode.RequireUnlockKey);
            lockMode = AppLockMode.RequireUnlockKey;
            message = "Locked. Quick unlock could not be cleared; enter your saved unlock key.";
        }
        _ = LockAsync(message);
    }

    // Windows session lock/suspend and Android backgrounding use the same policy.
    public void HandleSystemLock()
    {
        if (stopped || stopping || vault is null) return;
        if (lockMode == AppLockMode.Pin && shell is not null) EnterPinLock();
        else if (lockMode == AppLockMode.RequireUnlockKey) _ = LockAsync();
    }

    public void HandleAppBackground()
    {
        if (stopped || stopping || vault is null) return;
        if (lockMode == AppLockMode.Pin && shell is not null)
        {
            pinLocked = true;
            pinFailures = 0;
            operationCancellation?.Cancel();
            notifications?.ClearAll();
            pinLockView = null;
            Content = new Border { Background = Palette.Canvas };
            UpdateBackgroundDeliveryState();
            return;
        }
        HandleSystemLock();
    }

    private async Task<string> ShowPinSetupAsync(string title, string description, string actionLabel, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (stopped || stopping || locking is not null || clearPrompt is not null)
            throw new OperationCanceledException();

        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new TextBox
        {
            PasswordChar = '\u25CF',
            IsUndoEnabled = false,
            MaxLength = LocalCodePolicy.MaxLength,
            PlaceholderText = "PIN or passphrase"
        };
        input.Classes.Add("login");
        TextInputOptions.SetIsSensitive(input, true);
        TextInputOptions.SetShowSuggestions(input, false);
        TextInputOptions.SetAutoCapitalization(input, false);
        AutomationProperties.SetName(input, "App PIN");

        var reveal = new Button { Content = "Show", MinWidth = 64, MinHeight = 46, Padding = new Thickness(10, 6) };
        reveal.Classes.Add("secondary");
        AutomationProperties.SetName(reveal, "Show PIN");
        ToolTip.SetTip(reveal, "Show PIN");
        reveal.Click += (_, _) =>
        {
            input.RevealPassword = !input.RevealPassword;
            reveal.Content = input.RevealPassword ? "Hide" : "Show";
            AutomationProperties.SetName(reveal, input.RevealPassword ? "Hide PIN" : "Show PIN");
            ToolTip.SetTip(reveal, input.RevealPassword ? "Hide PIN" : "Show PIN");
            input.Focus();
        };

        var inputRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        inputRow.Children.Add(input);
        Grid.SetColumn(reveal, 1);
        inputRow.Children.Add(reveal);

        var error = ErrorNote();
        var submit = Primary(actionLabel);
        var cancel = Link("Cancel");
        var panel = Page(title, description, inputRow, error, submit, cancel);

        bool confirming = false;
        string? first = null;

        void ResetStage()
        {
            confirming = false;
            first = null;
            input.PlaceholderText = "PIN or passphrase";
            submit.Content = actionLabel;
        }

        void Clear()
        {
            input.Text = "";
            input.RevealPassword = false;
            reveal.Content = "Show";
            AutomationProperties.SetName(reveal, "Show PIN");
            ToolTip.SetTip(reveal, "Show PIN");
            error.Text = "";
            ResetStage();
        }

        void Cancel()
        {
            Clear();
            result.TrySetCanceled(ct.IsCancellationRequested ? ct : new CancellationToken(true));
        }

        clearPrompt = Cancel;
        submit.Click += (_, _) =>
        {
            if (ct.IsCancellationRequested) { Cancel(); return; }
            string raw = input.Text ?? "";
            if (!confirming)
            {
                var check = LocalCodePolicy.Validate(raw);
                if (!check.IsValid)
                {
                    error.Text = check.ErrorMessage ?? "Choose a stronger PIN.";
                    input.Focus();
                    return;
                }
                first = raw.Normalize(NormalizationForm.FormC);
                confirming = true;
                input.Text = "";
                input.PlaceholderText = "Re-enter your PIN";
                submit.Content = "Confirm";
                error.Text = "";
                input.Focus();
                return;
            }

            string normalized = raw.Normalize(NormalizationForm.FormC);
            if (!string.Equals(normalized, first, StringComparison.Ordinal))
            {
                input.Text = "";
                error.Text = "Those PINs don't match. Try again.";
                ResetStage();
                input.Focus();
                return;
            }

            string code = normalized;
            Clear();
            result.TrySetResult(code);
        };
        cancel.Click += (_, _) => Cancel();
        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                submit.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                Cancel();
                e.Handled = true;
            }
        };

        using var registration = ct.Register(() => Dispatcher.UIThread.Post(Cancel));
        Content = panel;
        Touch();
        input.Focus();
        try { return await result.Task; }
        finally
        {
            Clear();
            clearPrompt = null;
        }
    }
}
