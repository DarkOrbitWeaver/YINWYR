using System.Net.WebSockets;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private Action? clearLinkPage;
    private CancellationTokenSource? activeLinkFlowCts;
    private LinkDropCredentials? activeApproverOfferCreds;
    private Action? expireApproverPanel;
    private Control? deviceApprovalPage;
    private const string RequestPrefix = "YW-LINK-REQUEST-2:";
    private const string ReturnPrefix = "YW-LINK-RETURN-2:";
    private const string OwnerWelcomePrefix = "YW-OWNER-WELCOME-2:";
    private const string DeviceReplyPrefix = "YW-LINK-REPLY-3:";
    // Keep the poll cadence under the service's 60 requests per 60s link-drop allowance.
    private const int LinkDropPollIntervalMs = 1100;
    private const string WaitingForNewDevice = "Waiting for new device";

    private bool CanLinkByPolicy()
    {
        if (!platformReady || pinLocked || platformContentHidden || !AccountAvailability.CanLinkDevices || origin is null) return false;
#if DEBUG
        return AccountServiceConfiguration.HasWitnessConfiguration || debugHooks?.CreateWitness is not null;
#else
        return AccountServiceConfiguration.HasWitnessConfiguration;
#endif
    }

    private bool CanLink() => CanLinkByPolicy() && Store().IsProtectionQualified;

    // A 429/503 is throttling, not an offline network. Honour Retry-After when present.
    private static TimeSpan LinkDropBusyDelay(ServiceBusyException busy) =>
        TimeSpan.FromSeconds(Math.Clamp(busy.RetryAfterSeconds ?? 2, 2, 60));

    private bool CanRecover() => AccountAvailability.CanRecoverAccount && CanEnroll();

    private CancellationTokenSource BeginLinkFlowScope()
    {
        CancelActiveLinkFlow(cancelRemoteOffer: false);
        var cts = new CancellationTokenSource();
        activeLinkFlowCts = cts;
        return cts;
    }

    private void CancelActiveLinkFlow(bool cancelRemoteOffer)
    {
        var cts = activeLinkFlowCts;
        activeLinkFlowCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
        // The QR panel that owns the copy button is gone with the page.
        expireApproverPanel = null;
        var offer = activeApproverOfferCreds;
        activeApproverOfferCreds = null;
        if (offer is not null)
        {
            if (cancelRemoteOffer && lifecycle is not null && !stopped && !stopping)
            {
                _ = Task.Run(async () =>
                {
                    try { await lifecycle.CancelDeviceLinkDropAsync(offer, CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"Link drop cancellation failed: {ex.GetType().Name}."); }
                    finally { offer.Zero(); }
                });
            }
            else
            {
                offer.Zero();
            }
        }
    }
    private async Task<byte[]> RequestForLinkAsync(AccountLifecycle activeLifecycle, byte[] accountId, string deviceLabel, CancellationToken ct)
    {
        if (vault is null || !vault.HasPendingDeviceLink())
            return await activeLifecycle.BeginDeviceLinkAsync(accountId, deviceLabel, ct).ConfigureAwait(false);
        byte[]? saved = await activeLifecycle.ReadPendingLinkRequestAsync(ct).ConfigureAwait(false);
        if (saved is null)
            throw new InvalidDataException("Pending link request missing.");
        try
        {
            var parsed = PairingCeremony.DecodeLinkRequest(saved, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (!parsed.AccountId.AsSpan().SequenceEqual(accountId))
                throw new InvalidDataException("Finish or erase the pending device link on this device first.");
            return saved;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(saved);
            throw;
        }
    }

    private void ShowRecovery()
    {
        if (!CanRecover() || stopped || stopping || operation is not null || locking is not null ||
            vault?.HasAccount() == true) return;
        if (vault?.HasPendingDeviceLink() == true)
        {
            ShowNewDeviceLinkWithError("Finish or erase the pending device link before recovering.");
            return;
        }
        ClearLinkPage();
        var record = new PasswordInput("Recovery key", 4096, "Recovery key", "recovery key", showLabel: true);
        var password = new PasswordInput("New password", AccountPassword.MaxLength, "New password", "new password", showLabel: true);
        var confirm = new PasswordInput("Confirm password", AccountPassword.MaxLength, "Confirm password", "password confirmation", showLabel: true);
        var check = ConfirmCheck("I understand and want to recover my account.");
        var error = ErrorNote();
        var recover = Primary("Recover account");
        recover.IsEnabled = false;
        check.IsCheckedChanged += (_, _) =>
        {
            bool agreed = check.IsChecked == true;
            recover.IsEnabled = agreed;
            if (agreed) error.Text = "";
        };
        var back = Link("Back");
        clearLinkPage = () =>
        {
            record.Clear();
            password.Clear();
            confirm.Clear();
            check.IsChecked = false;
            LeaveSensitiveSurface();
        };
        recover.Click += (_, _) =>
        {
            if (check.IsChecked != true) { error.Text = "Confirm before recovering your account."; return; }
            string entered = record.Text.Trim();
            if (origin is null || !RecoveryKeyCodec.TryDecode(entered, origin.GetLeftPart(UriPartial.Authority), out var decoded) || decoded is null)
            {
                error.Text = "That recovery key isn't valid. Check the key and the account it belongs to.";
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
                try
                {
                    await lifecycle.RecoverAccountAsync(entered, newPassword, OperatingSystem.IsAndroid() ? "Android" : "Windows",
                        AdminProtector(), ct);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (vault.HasAccount() && vault.LoadEnrollment() is { IsConfirmed: false })
                    {
                        entrySignInActionLabel = "Finish recovery";
                        throw new EntryException("Recovery couldn't be confirmed. Enter your password to finish recovery on this device.");
                    }
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    if (vault.HasAccount() && vault.LoadEnrollment() is { IsConfirmed: false })
                    {
                        entrySignInActionLabel = "Finish recovery";
                        throw new EntryException("Recovery couldn't be confirmed. Enter your password to finish recovery on this device.");
                    }
                    throw;
                }
                ct.ThrowIfCancellationRequested();
                Store().SetSignedOut(false);
                await OpenWorkspaceAsync(ct, authenticated: true);
            });
        };
        back.Click += (_, _) => BackFromEntryForm();
        record.OnKeyDown(Avalonia.Input.Key.Enter, () => password.FocusInput());
        password.OnKeyDown(Avalonia.Input.Key.Enter, () => confirm.FocusInput());
        confirm.OnKeyDown(Avalonia.Input.Key.Enter, () => recover.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)));
        if (!EnterSensitiveSurface(requireProtection: true))
        {
            clearLinkPage = null;
            ShowEntry(ScreenProtectionUnavailable, allowAutoOpen: false);
            return;
        }
        Content = Page("Recover account", "Recovery signs out your other devices. It won’t restore previous messages or privacy settings from them. This device starts with the most private settings, which you can change afterwards.",
            record, password, confirm, check, error, recover, back);
        FocusEntryPage(record.FocusInput);
        Touch();
    }

    private void ClearLinkPage()
    {
        enrollmentBack = null;
        CancelActiveLinkFlow(cancelRemoteOffer: false);
        var clear = clearLinkPage;
        clearLinkPage = null;
        clear?.Invoke();
    }


    private void ShowNewDeviceLink() => ShowNewDeviceLink(null);

    private void ShowNewDeviceLink(string? initialError)
    {
        if (!CanLink() || stopped || stopping || operation is not null || locking is not null) return;
        ClearLinkPage();
        var input = new TextBox
        {
            PlaceholderText = "10-character code",
            MaxLength = 720,
            IsUndoEnabled = false,
            FontFamily = MonoFont,
            FontSize = 16,
            MinHeight = OperatingSystem.IsAndroid() ? 48 : 44
        };
        TextInputOptions.SetShowSuggestions(input, false);
        TextInputOptions.SetAutoCapitalization(input, false);
        TextInputOptions.SetIsSensitive(input, true);
        input.Classes.Add("login");
        AutomationProperties.SetName(input, "10-character code or QR text");

        var error = ErrorNote();
        if (!string.IsNullOrWhiteSpace(initialError)) error.Text = initialError;
        var continueBtn = Primary("Continue");
        continueBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var stack = new StackPanel { Spacing = 14 };
        if (CanScanQrCamera)
        {
            var scanBtn = Primary("Scan QR code");
            scanBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            scanBtn.Click += (_, _) => StartNewDeviceCameraScan();

            stack.Children.Add(scanBtn);

            continueBtn.Classes.Clear();
            continueBtn.Classes.Add("secondary");
        }

        var codeCard = new Border
        {
            Background = Palette.Inset,
            BorderBrush = Palette.Stroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 14),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    input,
                    error,
                    continueBtn
                }
            }
        };
        bool codeHiddenForScan = CanScanQrCamera && string.IsNullOrWhiteSpace(initialError);
        codeCard.IsVisible = !codeHiddenForScan;
        if (codeHiddenForScan)
        {
            var enterCode = SecondaryActionButton("Enter code instead");
            enterCode.HorizontalAlignment = HorizontalAlignment.Stretch;
            enterCode.Click += (_, _) =>
            {
                codeCard.IsVisible = true;
                enterCode.IsVisible = false;
                FocusEntryPage(() => input.Focus());
            };
            stack.Children.Add(enterCode);
        }
        stack.Children.Add(codeCard);

        var moreOptions = Link("Other ways to link");
        moreOptions.FontSize = 12.5;
        moreOptions.Click += (_, _) => ShowNewDeviceLinkOptions();

        var back = Link("Back");
        back.Click += (_, _) => BackFromEntryForm();

        clearLinkPage = () => input.Text = "";

        void SubmitCode()
        {
            if (!continueBtn.IsEnabled) return;
            string raw = input.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(raw))
            {
                error.Text = CanScanQrCamera ? "Scan the QR code or enter the 10-character code." : "Enter the 10-character code or QR text.";
                return;
            }
            input.Text = "";
            continueBtn.IsEnabled = false;
            continueBtn.Content = "Connecting...";
            StartNewDeviceOfferJoin(raw);
        }

        continueBtn.Click += (_, _) => SubmitCode();
        input.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter) { SubmitCode(); e.Handled = true; }
        };

        var links = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { moreOptions }
        };
        if (CanRecover() && vault?.HasAccount() != true && vault?.HasPendingDeviceLink() != true)
        {
            var recoverLink = Link("Lost access to your devices?");
            recoverLink.FontSize = 12.5;
            recoverLink.Click += (_, _) => { ClearLinkPage(); ShowRecovery(); };
            links.Children.Add(recoverLink);
        }
        links.Children.Add(back);
        stack.Children.Add(links);

        Content = Page("Connect this device",
            "On your signed-in device, open Settings → Devices → Link a device.",
            stack);
        if (OperatingSystem.IsAndroid())
            Dispatcher.UIThread.Post(() => stack.InvalidateVisual(), DispatcherPriority.Background);
        if (!CanScanQrCamera) FocusEntryPage(() => input.Focus());
        Touch();
    }

    private void ShowNewDeviceLinkOptions()
    {
        if (!CanLink() || stopped || stopping || operation is not null || locking is not null) return;
        ClearLinkPage();
        var showQr = SecondaryActionButton("Show a QR code instead");
        showQr.HorizontalAlignment = HorizontalAlignment.Stretch;
        showQr.Click += (_, _) => ShowNewDeviceJoinQr();

        var manual = SecondaryActionButton("Transfer a request manually");
        manual.HorizontalAlignment = HorizontalAlignment.Stretch;
        manual.Click += (_, _) => ShowNewDeviceLinkManual();

        var back = Link("Back");
        back.Click += (_, _) => { ClearLinkPage(); ShowNewDeviceLink(); };

        Content = Page("More ways to connect",
            "Choose how to send the request to your signed-in device.",
            showQr, manual, back);
        Touch();
    }

    private void StartNewDeviceCameraScan()
    {
        if (!CanLink() || scanQrCamera is null || stopped || stopping || locking is not null) return;
        var scope = BeginLinkFlowScope();
        _ = RunNewDeviceCameraScanAsync(scope);
    }

    private async Task RunNewDeviceCameraScanAsync(CancellationTokenSource scope)
    {
        var ct = scope.Token;
        string? scanned = null;
        try
        {
            scanned = await scanQrCamera!(ct);
        }
        catch (OperationCanceledException) { return; }
        catch (UnauthorizedAccessException ex)
        {
            if (!stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope))
                ShowNewDeviceLinkWithError(ex.Message);
            return;
        }
        catch (Exception)
        {
            if (!stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope))
                ShowNewDeviceLinkWithError("Camera couldn't scan a QR code. Enter the code instead.");
            return;
        }
        if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope) || !CanLink()) return;
        if (string.IsNullOrWhiteSpace(scanned)) return;
        StartNewDeviceOfferJoin(scanned);
    }

    private void ShowNewDeviceLinkWithError(string message)
    {
        ShowNewDeviceLink(message);
    }

    private void StartNewDeviceOfferJoin(string rawInput)
    {
        if (!CanLink() || origin is null || stopped || stopping || locking is not null) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        LinkDropCredentials resolvedCreds;
        byte[]? knownAccountId = null;

        if (rawInput.StartsWith(LinkDropProtocol.QrPrefix, StringComparison.Ordinal))
        {
            if (!LinkDropProtocol.TryDecodeQr(rawInput, now, out var payload, out var mode) || payload is null)
            {
                ShowNewDeviceLinkWithError("That QR code isn't valid or has expired. Show a fresh code and try again.");
                return;
            }
            if (payload.ServiceOrigin != origin.GetLeftPart(UriPartial.Authority))
            {
                ShowNewDeviceLinkWithError("That QR code belongs to a different service.");
                return;
            }
            if (mode != LinkDropMode.Offer)
            {
                ShowNewDeviceLinkWithError("That code is meant to be scanned on your signed-in device.");
                return;
            }
            resolvedCreds = new LinkDropCredentials(payload.ServiceOrigin, LinkDropMode.Offer,
                payload.BoxId, payload.BoxAuthToken, payload.PairingSecret, payload.AccountId, payload.ExpiresAtUnixSeconds, null);
            knownAccountId = payload.AccountId;
        }
        else
        {
            string serviceOrigin = origin.GetLeftPart(UriPartial.Authority);
            Content = Page("Linking device", "Connecting...", Progress());
            Touch();
            var deriveScope = BeginLinkFlowScope();
            _ = Task.Run(() =>
            {
                bool ok = LinkDropProtocol.TryDeriveFromShortCode(rawInput, serviceOrigin, LinkDropMode.Offer, now + LinkDropProtocol.TtlSeconds, out var derived);
                return (ok, derived);
            }).ContinueWith(t => Dispatcher.UIThread.Post(() =>
            {
                if (deriveScope.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, deriveScope) || !CanLink()) return;
                if (!t.IsCompletedSuccessfully || !t.Result.ok || t.Result.derived is null)
                {
                    ShowNewDeviceLinkWithError("Enter the 10-character code shown on your signed-in device.");
                    return;
                }
                _ = RunNewDeviceOfferSubmitAsync(t.Result.derived, null, deriveScope);
            }), TaskScheduler.Default);
            return;
        }

        var capturedCreds = resolvedCreds;
        var capturedAccountId = knownAccountId;
        Content = Page("Linking device", "Connecting...", Progress());
        Touch();

        var scope = BeginLinkFlowScope();
        _ = RunNewDeviceOfferSubmitAsync(capturedCreds, capturedAccountId, scope);
    }

    private async Task RunNewDeviceOfferSubmitAsync(LinkDropCredentials creds, byte[]? knownAccountId, CancellationTokenSource scope)
    {
        var ct = scope.Token;
        string step = "wire";
        try
        {
            using var wire = CreateWire(new Uri(creds.ServiceOrigin, UriKind.Absolute));
            step = "poll";
            byte[]? savedCommitment = null;
            if (vault is { } existingVault && existingVault.HasPendingDeviceLink() && lifecycle is not null)
            {
                byte[]? savedRequest = await lifecycle.ReadPendingLinkRequestAsync(ct).ConfigureAwait(false);
                if (savedRequest is not null)
                    savedCommitment = PairingCeremony.ComputeRequestCommitment(savedRequest);
            }
            var initialPoll = await AccountLifecycle.PollLinkDropAsNewDeviceAsync(
                wire, creds, knownAccountId, savedCommitment, consumeReply: false, ct).ConfigureAwait(false);
            if (initialPoll.State == NewDeviceDropPollState.ReplyReady && initialPoll.Reply is { } readyReply &&
                savedCommitment is not null && initialPoll.AccountId is { Length: 32 } readyAccount)
            {
                step = "complete";
                bool completed = await CompleteNewDeviceFromDropAsync(wire, creds, readyAccount, savedCommitment, readyReply, ct).ConfigureAwait(false);
                if (completed || vault?.HasAccount() == true) return;
            }
            byte[]? accountId = knownAccountId ?? initialPoll.AccountId;
            if (accountId is not { Length: 32 })
            {
                creds.Zero();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope))
                        ShowNewDeviceLinkWithError("Code not found or expired. Generate a new code and try again.");
                });
                return;
            }

            step = "vault";
            vault ??= await Store().CreateAsync(ct, enableDeviceUnlock: Store().CanCreateDeviceUnlock);
            step = "lifecycle";
            lifecycle ??= CreateLifecycle(vault) ?? throw new CryptographicException("Account service unavailable.");
            step = "begin";
            string deviceLabel = OperatingSystem.IsAndroid() ? "Android" : "Windows";
            byte[] encodedRequest = await RequestForLinkAsync(lifecycle, accountId, deviceLabel, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            step = "submit";
            string safetyCode;
            byte[] requestCommitment;
            try
            {
                (safetyCode, requestCommitment) = await AccountLifecycle.SubmitLinkRequestToDropAsync(
                    wire, creds, accountId, encodedRequest, deviceLabel, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
            {
                // The drop box rejected the request as missing/expired, so no approval can exist for this link.
                vault.DiscardUnsubmittedPendingDeviceLink(encodedRequest);
                throw;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                // The relay already holds a request for this box, so an earlier response was lost. Resume the saved request.
                requestCommitment = PairingCeremony.ComputeRequestCommitment(encodedRequest);
                safetyCode = LinkDropProtocol.ComputeSafetyCode(creds.PairingSecret, creds.BoxId, requestCommitment);
            }
            ct.ThrowIfCancellationRequested();

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope) || !CanLink())
                {
                    creds.Zero();
                    return;
                }
                ShowNewDeviceWaitingApproval(creds, accountId, requestCommitment, safetyCode, scope);
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // A request timeout is not a cancellation. The saved request stays on this device.
            creds.Zero();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope))
                    ShowNewDeviceLinkWithError(vault?.HasPendingDeviceLink() == true
                        ? "Setup couldn't be confirmed. Reopen Link device on this device to resume the saved request."
                        : "Couldn't reach your signed-in device. Check your connection and try again.");
            });
        }
        catch (OperationCanceledException)
        {
            creds.Zero();
        }
        catch (Exception ex)
        {
            creds.Zero();
            string diag = $"[{step}] {ex.GetType().Name}: {ex.Message}";
            System.Diagnostics.Trace.TraceWarning("Link offer failed " + diag);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope))
                    ShowNewDeviceLinkWithError(FriendlyLinkError(ex, "Couldn't reach your signed-in device. Check the code and try again."));
            });
        }
    }

    private void ShowNewDeviceWaitingApproval(
        LinkDropCredentials creds, byte[] accountId, byte[] requestCommitment, string safetyCode, CancellationTokenSource previousScope)
    {
        ClearLinkPage();
        if (ReferenceEquals(activeLinkFlowCts, previousScope))
        {
            activeLinkFlowCts = null;
            try { previousScope.Cancel(); } catch (ObjectDisposedException) { }
            previousScope.Dispose();
        }
        var pollCts = new CancellationTokenSource();
        activeLinkFlowCts = pollCts;

        var safetyCard = SafetyCodeCard(safetyCode, requestCommitment);
        var status = Note("Waiting for approval...");
        status.FontSize = 13;
        status.HorizontalAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var statusPill = new Border
        {
            Background = Palette.Inset,
            BorderBrush = Palette.Divider,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(14, 7),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = status
        };
        var cancel = Link("Cancel");

        cancel.Click += (_, _) =>
        {
            ClearLinkPage();
            _ = CancelDropBestEffortAsync(creds);
            ShowNewDeviceLink();
        };

        Content = Page("Confirm on your other device",
            "Check that this safety code matches your signed-in device.",
            safetyCard, statusPill, cancel);
        Touch();

        _ = PollNewDeviceForApprovalAsync(creds, accountId, requestCommitment, status, pollCts);
    }

    private async Task PollNewDeviceForApprovalAsync(
        LinkDropCredentials creds, byte[] accountId, byte[] requestCommitment, TextBlock status, CancellationTokenSource scope)
    {
        var ct = scope.Token;
        using var wire = CreateWire(new Uri(creds.ServiceOrigin, UriKind.Absolute));
        try
        {
            while (!ct.IsCancellationRequested && !stopped && !stopping)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (now >= creds.ExpiresAtUnixSeconds)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                        ClearLinkPage();
                        ShowNewDeviceLinkWithError("This link code expired. Generate a new code and try again.");
                    });
                    return;
                }

                try
                {
                    var outcome = await AccountLifecycle.PollLinkDropAsNewDeviceAsync(
                        wire, creds, accountId, requestCommitment, consumeReply: false, ct).ConfigureAwait(false);

                    if (outcome.State == NewDeviceDropPollState.ReplyReady && outcome.Reply is { } reply)
                    {
                        ct.ThrowIfCancellationRequested();
                        bool completed = await CompleteNewDeviceFromDropAsync(wire, creds, accountId, requestCommitment, reply, ct).ConfigureAwait(false);
                        if (completed) return;
                    }
                }
                catch (ServiceBusyException busy)
                {
                    await Task.Delay(LinkDropBusyDelay(busy), ct).ConfigureAwait(false);
                    continue;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound ||
                                                     ex.StatusCode == System.Net.HttpStatusCode.Gone)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                        ClearLinkPage();
                        ShowNewDeviceLinkWithError("This link request was cancelled or expired.");
                    });
                    return;
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!ct.IsCancellationRequested && !stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope))
                            status.Text = "Offline. Will finish when connected.";
                    });
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or WebSocketException)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!ct.IsCancellationRequested && !stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope))
                            status.Text = "Offline. Will finish when connected.";
                    });
                }

                await Task.Delay(LinkDropPollIntervalMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                ClearLinkPage();
                ShowNewDeviceLinkWithError("Couldn't finish linking this device. Reopen Link device on this device to resume the saved request.");
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                ClearLinkPage();
                ShowNewDeviceLinkWithError(FriendlyLinkError(ex, "Couldn't finish linking this device. If a link request was already created on this device, reopen Link device to resume it."));
            });
        }
        finally
        {
            creds.Zero();
            CryptographicOperations.ZeroMemory(accountId);
            CryptographicOperations.ZeroMemory(requestCommitment);
        }
    }

    private async Task<bool> CompleteNewDeviceFromDropAsync(
        YinwyrWireClient wire, LinkDropCredentials creds, byte[] accountId, byte[] expectedCommitment,
        LinkDropReplyEnvelopePayload reply, CancellationToken ct)
    {
        byte[] approval = reply.ApprovalReturn.ToArray();
        byte[] welcome = reply.OwnerGroupWelcome.ToArray();
        try
        {
            TextBlock? stepNote = null;
            async Task SetStepAsync(string text)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested || stopped || stopping) return;
                    if (stepNote is null)
                    {
                        stepNote = Note(text);
                        AutomationProperties.SetLiveSetting(stepNote, AutomationLiveSetting.Polite);
                        Content = Page("Finishing setup", "", stepNote, Progress());
                    }
                    else stepNote.Text = text;
                    Touch();
                });
            }

            await SetStepAsync("Confirming approval...");
            if (!CanLink()) throw new CryptographicException("Device linking is unavailable.");
            vault ??= await Store().CreateAsync(ct, enableDeviceUnlock: Store().CanCreateDeviceUnlock);
            lifecycle ??= CreateLifecycle(vault) ?? throw new CryptographicException("Account service unavailable.");
            if (!vault.HasAccount())
            {
                using var confirmBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                confirmBudget.CancelAfter(TimeSpan.FromSeconds(45));
                try { await lifecycle.CompleteDeviceLinkAsync(approval, confirmBudget.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new InvalidDataException("Confirming approval timed out. Reopen Link device on this device to resume the saved approval.");
                }
            }
            ct.ThrowIfCancellationRequested();
            await SetStepAsync("Joining your devices...");
            using var admissionBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            admissionBudget.CancelAfter(TimeSpan.FromSeconds(45));
            try { await lifecycle.CompleteOwnerGroupAdmissionAsync(welcome, admissionBudget.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new InvalidDataException("Linking timed out. Reopen Link this device to resume.");
            }
            ct.ThrowIfCancellationRequested();

            try
            {
                await SetStepAsync("Closing the link request...");
                using var burnBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                burnBudget.CancelAfter(TimeSpan.FromSeconds(2));
                await AccountLifecycle.PollLinkDropAsNewDeviceAsync(
                    wire, creds, accountId, expectedCommitment, consumeReply: true, burnBudget.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                // Admission is already saved. The relay drops an unconsumed reply at expiry.
            }

            return await OpenWorkspaceAfterLinkAsync();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(approval);
            CryptographicOperations.ZeroMemory(welcome);
        }
    }

    // Opening chats gets its own budget, separate from the two 45 second admission
    // budgets above. Approval and owner admission are already saved when this runs,
    // so a retry here only opens the workspace again. It never admits the device twice.
    private async Task<bool> OpenWorkspaceAfterLinkAsync()
    {
        while (!stopped && !stopping)
        {
            bool timedOut = false;
            Exception? failure = null;
            bool opened = false;
            using (var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                try
                {
                    await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        if (stopped || stopping) return;
                        Content = Page("Finishing setup", "",
                            Note("Device approved\nConnected\nOpening chats…"), Progress());
                        ClearLinkPage();
                        Store().SetSignedOut(false);
                        await OpenWorkspaceAsync(budget.Token, authenticated: true);
                        opened = true;
                    }).ConfigureAwait(false);
                    if (!opened) return false;
                    return true;
                }
                catch (OperationCanceledException) when (budget.IsCancellationRequested)
                {
                    timedOut = true;
                }
                catch (Exception ex) when (ex is CryptographicException or IOException or InvalidOperationException or
                    InvalidDataException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
                {
                    failure = ex;
                }
            }
            if (stopped || stopping) return false;
            System.Diagnostics.Trace.TraceWarning(timedOut
                ? "Link workspace open timed out after admission."
                : $"Link workspace open failed after admission ({failure!.GetType().Name}).");
            if (!await ShowWorkspaceOpenStalledAsync(timedOut).ConfigureAwait(false)) return false;
        }
        return false;
    }

    private async Task<bool> ShowWorkspaceOpenStalledAsync(bool timedOut)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var retry = Primary("Try again");
            var cancel = Link("Cancel setup");
            retry.Click += (_, _) =>
            {
                retry.IsEnabled = false;
                retry.Content = "Opening chats…";
                cancel.IsEnabled = false;
                done.TrySetResult(true);
            };
            cancel.Click += (_, _) =>
            {
                retry.IsEnabled = false;
                cancel.IsEnabled = false;
                ClearLinkPage();
                ShowEntry("This device is linked. Sign in to open your chats.", allowAutoOpen: false);
                done.TrySetResult(false);
            };
            Content = Page("Finishing setup", "",
                Note("Device approved\nConnected"),
                Note(timedOut ? "Opening chats took too long." : "Opening chats couldn't finish."),
                retry, cancel);
            Touch();
        });
        return await done.Task.ConfigureAwait(false);
    }

    private void ShowNewDeviceJoinQr()
    {
        if (!CanLink() || origin is null || stopped || stopping || locking is not null) return;
        ClearLinkPage();
        Content = Page("Show QR code", "Creating code…", Progress());
        Touch();

        var scope = BeginLinkFlowScope();
        _ = CreateAndShowNewDeviceJoinQrAsync(scope);
    }

    private async Task CreateAndShowNewDeviceJoinQrAsync(CancellationTokenSource scope)
    {
        var ct = scope.Token;
        string serviceOrigin = origin!.GetLeftPart(UriPartial.Authority);
        string deviceLabel = OperatingSystem.IsAndroid() ? "Android" : "Windows";
        LinkDropCredentials? creds = null;
        try
        {
            using var wire = CreateWire(origin);
            var session = await AccountLifecycle.CreateNewDeviceJoinDropAsync(
                wire, serviceOrigin, deviceLabel, useShortCode: true, ct).ConfigureAwait(false);
            creds = session.Credentials;
            ct.ThrowIfCancellationRequested();

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope) || !CanLink())
                {
                    creds.Zero();
                    return;
                }
                var qrView = new QrCodeView { Payload = session.QrText };
                AutomationProperties.SetName(qrView, "Link QR code");
                string formattedCode = GetDisplayShortCode(creds.ShortCode);

                var status = Note("Waiting to connect");
                var error = ErrorNote();
                var cancel = Link("Cancel");

                cancel.Click += (_, _) =>
                {
                    ClearLinkPage();
                    _ = CancelDropBestEffortAsync(creds);
                    ShowNewDeviceLink();
                };

                var body = BuildQrAndCodePanel(qrView, formattedCode, creds.ExpiresAtUnixSeconds, status, null);
                Content = Page("Scan to connect",
                    "On your signed-in device, open Settings → Devices → Link a device.",
                    body, error, cancel);
                Touch();

                _ = PollNewDeviceJoinQrAsync(creds, deviceLabel, status, scope);
            });
        }
        catch (OperationCanceledException)
        {
            creds?.Zero();
        }
        catch (Exception ex)
        {
            creds?.Zero();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope))
                    ShowNewDeviceLinkWithError(FriendlyLinkError(ex, "Couldn't create a link code. Check your connection."));
            });
        }
    }

    private async Task PollNewDeviceJoinQrAsync(
        LinkDropCredentials creds, string deviceLabel, TextBlock status, CancellationTokenSource scope)
    {
        var ct = scope.Token;
        using var wire = CreateWire(new Uri(creds.ServiceOrigin, UriKind.Absolute));
        byte[]? knownAccountId = null;
        byte[]? requestCommitment = null;
        bool submitted = false;

        try
        {
            while (!ct.IsCancellationRequested && !stopped && !stopping)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (now >= creds.ExpiresAtUnixSeconds)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                        ClearLinkPage();
                        ShowNewDeviceLinkWithError("This QR code expired. Try again to generate a new code.");
                    });
                    return;
                }

                try
                {
                    var outcome = await AccountLifecycle.PollLinkDropAsNewDeviceAsync(
                        wire, creds, knownAccountId, requestCommitment, consumeReply: false, ct).ConfigureAwait(false);

                    if (!submitted && outcome.State == NewDeviceDropPollState.ClaimedReadyForRequest &&
                        outcome.AccountId is { Length: 32 } claimedAcctId)
                    {
                        knownAccountId = claimedAcctId.ToArray();
                        vault ??= await Store().CreateAsync(ct, enableDeviceUnlock: Store().CanCreateDeviceUnlock);
                        lifecycle ??= CreateLifecycle(vault) ?? throw new CryptographicException("Account service unavailable.");
                        byte[] encodedRequest = await RequestForLinkAsync(lifecycle, knownAccountId, deviceLabel, ct).ConfigureAwait(false);
                        string safetyCode;
                        byte[] commitment;
                        try
                        {
                            (safetyCode, commitment) = await AccountLifecycle.SubmitLinkRequestToDropAsync(
                                wire, creds, knownAccountId, encodedRequest, deviceLabel, ct).ConfigureAwait(false);
                        }
                        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
                        {
                            // The relay already holds a request for this box. Resume the saved request.
                            commitment = PairingCeremony.ComputeRequestCommitment(encodedRequest);
                            safetyCode = LinkDropProtocol.ComputeSafetyCode(creds.PairingSecret, creds.BoxId, commitment);
                        }
                        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
                        {
                            vault.DiscardUnsubmittedPendingDeviceLink(encodedRequest);
                            throw;
                        }
                        requestCommitment = commitment;
                        submitted = true;
                        byte[] capturedAccount = knownAccountId;
                        byte[] capturedCommitment = commitment;
                        ct.ThrowIfCancellationRequested();

                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope) || !CanLink())
                                return;
                            ShowNewDeviceWaitingApproval(creds, capturedAccount, capturedCommitment, safetyCode, scope);
                        });
                        return;
                    }
                    else if (submitted && outcome.State == NewDeviceDropPollState.ReplyReady && outcome.Reply is { } reply)
                    {
                        if (knownAccountId is not null && requestCommitment is not null)
                            await CompleteNewDeviceFromDropAsync(wire, creds, knownAccountId, requestCommitment, reply, ct).ConfigureAwait(false);
                        return;
                    }
                    else if (!submitted && outcome.State == NewDeviceDropPollState.WaitingForApproval &&
                             outcome.AccountId is { Length: 32 } acctId && outcome.Reply is null)
                    {
                        if (knownAccountId is null) knownAccountId = acctId.ToArray();
                        if (vault is not null && vault.HasPendingDeviceLink() && lifecycle is not null)
                        {
                            // An earlier submit landed even though its response was lost. Wait for
                            // approval of the saved request instead of creating another one.
                            byte[] saved = await RequestForLinkAsync(lifecycle, knownAccountId, deviceLabel, ct).ConfigureAwait(false);
                            requestCommitment = PairingCeremony.ComputeRequestCommitment(saved);
                            string savedSafety = LinkDropProtocol.ComputeSafetyCode(creds.PairingSecret, creds.BoxId, requestCommitment);
                            submitted = true;
                            byte[] capturedAccount = knownAccountId;
                            byte[] capturedCommitment = requestCommitment;
                            await Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope) || !CanLink())
                                    return;
                                ShowNewDeviceWaitingApproval(creds, capturedAccount, capturedCommitment, savedSafety, scope);
                            });
                            return;
                        }
                    }
                }
                catch (ServiceBusyException busy)
                {
                    await Task.Delay(LinkDropBusyDelay(busy), ct).ConfigureAwait(false);
                    continue;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound ||
                                                     ex.StatusCode == System.Net.HttpStatusCode.Gone)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                        ClearLinkPage();
                        ShowNewDeviceLinkWithError("This link code was cancelled or expired.");
                    });
                    return;
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!ct.IsCancellationRequested && !stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope))
                            status.Text = "Offline. Waiting to reconnect...";
                    });
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or WebSocketException)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!ct.IsCancellationRequested && !stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope))
                            status.Text = "Offline. Waiting to reconnect...";
                    });
                }

                await Task.Delay(LinkDropPollIntervalMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                ClearLinkPage();
                ShowNewDeviceLinkWithError("Couldn't finish linking this device. Reopen Link device on this device to resume the saved request.");
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                ClearLinkPage();
                ShowNewDeviceLinkWithError(FriendlyLinkError(ex, "Couldn't finish linking this device. If a link request was already created on this device, reopen Link device to resume it."));
            });
        }
    }


    private void ShowApproveDeviceLink()
    {
        if (!CanLink() || shell is null || lifecycle is null || vault is null ||
            stopped || stopping || operation is not null || locking is not null) return;
        ClearLinkPage();
        if (!EnterSensitiveSurface(requireProtection: true))
        {
            shell.ShowOperationError(ScreenProtectionUnavailable);
            return;
        }
        var scope = BeginLinkFlowScope();
        var activeLifecycle = lifecycle;

        Content = Page("Link a device", "Creating code…", Progress());
        Touch();

        _ = CreateAndShowApproverOfferAsync(activeLifecycle, scope);
    }

    private async Task CreateAndShowApproverOfferAsync(AccountLifecycle activeLifecycle, CancellationTokenSource scope)
    {
        var ct = scope.Token;
        LinkDropCredentials? offerCreds = null;
        try
        {
            offerCreds = await activeLifecycle.CreateDeviceLinkOfferAsync(useShortCode: true, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!LinkDropProtocol.TryEncodeQr(offerCreds, out string qrText))
                throw new CryptographicException("Could not encode QR code.");

            var creds = offerCreds;
            activeApproverOfferCreds = creds;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope) || !CanLink())
                {
                    creds.Zero();
                    return;
                }

                var qrView = new QrCodeView { Payload = qrText };
                AutomationProperties.SetName(qrView, "Device link QR code");
                string formattedCode = GetDisplayShortCode(creds.ShortCode);

                var status = Note(WaitingForNewDevice);
                AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
                var error = ErrorNote();

                var card = BuildQrAndCodePanel(qrView, formattedCode, creds.ExpiresAtUnixSeconds, status, () => ShowApproveDeviceLink());

                var morePanel = new StackPanel { Spacing = 8, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Stretch };
                var scanNew = SecondaryActionButton(CanScanQrCamera ? "Scan new device's QR" : "Enter new device's code");
                scanNew.HorizontalAlignment = HorizontalAlignment.Stretch;
                scanNew.Click += (_, _) => StartApproverScanJoinFlow(activeLifecycle);
                var manual = Link("Transfer a request manually");
                manual.Click += (_, _) => ShowApproveDeviceLinkManual();
                morePanel.Children.Add(scanNew);
                morePanel.Children.Add(manual);

                var moreToggle = Link("Other ways to link");
                moreToggle.FontSize = 12.5;
                moreToggle.Click += (_, _) =>
                {
                    morePanel.IsVisible = !morePanel.IsVisible;
                    moreToggle.Content = morePanel.IsVisible ? "Hide options" : "Other ways to link";
                };

                var back = Link("Back");
                back.Click += (_, _) =>
                {
                    CancelActiveLinkFlow(cancelRemoteOffer: true);
                    LeaveSensitiveSurface();
                    ShowShellContent();
                };

                var actions = new StackPanel
                {
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Children = { moreToggle, morePanel, back }
                };

                clearLinkPage = () => { LeaveSensitiveSurface(); };
                Content = Page("Connect a new device",
                    "On the other device, choose Link this device and scan this QR code.",
                    card, error, actions);
                Touch();

                _ = PollApproverOfferAsync(activeLifecycle, creds, status, error, scope);
            });
        }
        catch (OperationCanceledException)
        {
            offerCreds?.Zero();
        }
        catch (Exception ex)
        {
            offerCreds?.Zero();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope))
                {
                    var err = ErrorNote();
                    err.Text = FriendlyLinkError(ex, "Couldn't create a link code. Check your connection.");
                    var retry = Primary("Try again");
                    retry.Click += (_, _) => ShowApproveDeviceLink();
                    var manual = Link("Use manual code instead");
                    manual.Click += (_, _) => ShowApproveDeviceLinkManual();
                    var back = Link("Back");
                    back.Click += (_, _) => { ClearLinkPage(); LeaveSensitiveSurface(); ShowShellContent(); };
                    Content = Page("Link a device", "", err, retry, manual, back);
                    Touch();
                }
            });
        }
    }

    private async Task PollApproverOfferAsync(
        AccountLifecycle activeLifecycle, LinkDropCredentials creds, TextBlock status, TextBlock error, CancellationTokenSource scope)
    {
        var ct = scope.Token;
        try
        {
            while (!ct.IsCancellationRequested && !stopped && !stopping)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (now >= creds.ExpiresAtUnixSeconds)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                        status.Text = "Code expired.";
                        error.Text = "";
                        expireApproverPanel?.Invoke();
                    });
                    return;
                }

                try
                {
                    var incoming = await activeLifecycle.PollIncomingDeviceLinkAsync(creds, ct).ConfigureAwait(false);
                    if (incoming is not null)
                    {
                        ct.ThrowIfCancellationRequested();
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope) || !CanLink())
                                return;
                            activeApproverOfferCreds = null;
                            ShowLinkDropConfirmation(activeLifecycle, creds, incoming);
                        });
                        return;
                    }
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!ct.IsCancellationRequested && !stopped && !stopping &&
                            ReferenceEquals(activeLinkFlowCts, scope) && status.Text != WaitingForNewDevice)
                            status.Text = WaitingForNewDevice;
                    });
                }
                catch (ServiceBusyException busy)
                {
                    await Task.Delay(LinkDropBusyDelay(busy), ct).ConfigureAwait(false);
                    continue;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound ||
                                                     ex.StatusCode == System.Net.HttpStatusCode.Gone)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                        status.Text = "Code expired or cancelled.";
                        error.Text = "";
                        expireApproverPanel?.Invoke();
                    });
                    return;
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!ct.IsCancellationRequested && !stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope))
                            status.Text = "Offline. Waiting to reconnect...";
                    });
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or WebSocketException)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!ct.IsCancellationRequested && !stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope))
                            status.Text = "Offline. Waiting to reconnect...";
                    });
                }

                await Task.Delay(LinkDropPollIntervalMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                error.Text = "Couldn't check for the new device. Check your connection and try again.";
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                error.Text = FriendlyLinkError(ex, "Couldn't check for the new device.");
            });
        }
    }

    private void StartApproverScanJoinFlow(AccountLifecycle activeLifecycle, string? cameraError = null)
    {
        if (!CanLink() || stopped || stopping || locking is not null) return;
        ClearLinkPage();

        if (cameraError is null && CanScanQrCamera)
        {
            var scope = BeginLinkFlowScope();
            Content = Page("Scan QR code", "Point camera at the QR code on your new device.", Progress());
            Touch();
            _ = RunApproverCameraScanAsync(activeLifecycle, scope);
            return;
        }

        var input = new TextBox
        {
            PlaceholderText = "QR code or 10-character code",
            MaxLength = 720,
            IsUndoEnabled = false,
            MinHeight = OperatingSystem.IsAndroid() ? 48 : 42
        };
        TextInputOptions.SetShowSuggestions(input, false);
        TextInputOptions.SetAutoCapitalization(input, false);
        TextInputOptions.SetIsSensitive(input, true);
        input.Classes.Add("login");
        AutomationProperties.SetName(input, "New device code");

        var error = ErrorNote();
        error.Text = cameraError;
        var connect = Primary("Continue");
        var back = Link("Back");
        clearLinkPage = () => input.Text = "";

        connect.Click += (_, _) =>
        {
            string raw = input.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(raw)) { error.Text = "Enter the QR code or 10-character code from the new device."; return; }
            input.Text = "";
            connect.IsEnabled = false;
            connect.Content = "Connecting...";
            StartApproverClaimJoinDrop(activeLifecycle, raw);
        };
        back.Click += (_, _) => ShowApproveDeviceLink();

        Content = Page("Link a device",
            "Enter the QR code or 10-character code shown on your new device.",
            input, error, connect, back);
        FocusEntryPage(() => input.Focus());
        Touch();
    }

    private async Task RunApproverCameraScanAsync(AccountLifecycle activeLifecycle, CancellationTokenSource scope)
    {
        var ct = scope.Token;
        string? scanned = null;
        try { scanned = await scanQrCamera!(ct); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException or NotSupportedException)
        {
            if (!stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope))
                StartApproverScanJoinFlow(activeLifecycle, ex is UnauthorizedAccessException
                    ? "Camera permission is off. Enter the code instead."
                    : "Couldn't open the camera. Enter the code instead.");
            return;
        }
        if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope) || !CanLink()) return;
        if (string.IsNullOrWhiteSpace(scanned))
        {
            ShowApproveDeviceLink();
            return;
        }
        StartApproverClaimJoinDrop(activeLifecycle, scanned);
    }

    private void StartApproverClaimJoinDrop(AccountLifecycle activeLifecycle, string rawInput)
    {
        if (!CanLink() || origin is null || stopped || stopping || locking is not null) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        LinkDropCredentials joinCreds;

        if (rawInput.StartsWith(LinkDropProtocol.QrPrefix, StringComparison.Ordinal))
        {
            if (!LinkDropProtocol.TryDecodeQr(rawInput, now, out var payload, out var mode) || payload is null)
            {
                ShowApproverScanError(activeLifecycle, "That QR code isn't valid or has expired.");
                return;
            }
            if (payload.ServiceOrigin != origin.GetLeftPart(UriPartial.Authority))
            {
                ShowApproverScanError(activeLifecycle, "That QR code belongs to a different service.");
                return;
            }
            if (mode != LinkDropMode.Join)
            {
                ShowApproverScanError(activeLifecycle, "Scan your new device's QR code, or have the new device scan this device's QR code.");
                return;
            }
            joinCreds = new LinkDropCredentials(payload.ServiceOrigin, LinkDropMode.Join,
                payload.BoxId, payload.BoxAuthToken, payload.PairingSecret, payload.AccountId, payload.ExpiresAtUnixSeconds, null);
        }
        else
        {
            string serviceOrigin = origin.GetLeftPart(UriPartial.Authority);
            Content = Page("Linking device", "Connecting...", Progress());
            Touch();
            var deriveScope = BeginLinkFlowScope();
            _ = Task.Run(() =>
            {
                bool ok = LinkDropProtocol.TryDeriveFromShortCode(rawInput, serviceOrigin, LinkDropMode.Join, now + LinkDropProtocol.TtlSeconds, out var derived);
                return (ok, derived);
            }).ContinueWith(t => Dispatcher.UIThread.Post(() =>
            {
                if (deriveScope.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, deriveScope) || !CanLink()) return;
                if (!t.IsCompletedSuccessfully || !t.Result.ok || t.Result.derived is null)
                {
                    ShowApproverScanError(activeLifecycle, "Enter the 10-character code shown on your new device.");
                    return;
                }
                _ = ClaimAndPollApproverJoinDropAsync(activeLifecycle, t.Result.derived, deriveScope);
            }), TaskScheduler.Default);
            return;
        }

        var creds = joinCreds;
        Content = Page("Linking device", "Connecting...", Progress());
        Touch();

        var scope = BeginLinkFlowScope();
        _ = ClaimAndPollApproverJoinDropAsync(activeLifecycle, creds, scope);
    }

    private void ShowApproverScanError(AccountLifecycle activeLifecycle, string message)
    {
        var err = ErrorNote();
        err.Text = message;
        var retry = Primary("Try again");
        retry.Click += (_, _) => StartApproverScanJoinFlow(activeLifecycle);
        var back = Link("Back");
        back.Click += (_, _) => ShowApproveDeviceLink();
        Content = Page("Link a device", "", err, retry, back);
        Touch();
    }

    private async Task ClaimAndPollApproverJoinDropAsync(
        AccountLifecycle activeLifecycle, LinkDropCredentials joinCreds, CancellationTokenSource scope)
    {
        var ct = scope.Token;
        TextBlock? waiting = null;
        string waitingText = "Waiting for the new device to finish connecting...";
        try
        {
            var claimed = await activeLifecycle.ClaimDeviceLinkJoinAsync(joinCreds, ct).ConfigureAwait(false);
            // The claim response carries the server's actual expiry; a short code does not encode it.
            joinCreds = joinCreds with { ExpiresAtUnixSeconds = claimed.ExpiresAtUnixSeconds };
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                waitingText = $"Waiting for {claimed.Init.DeviceLabel} to finish connecting...";
                waiting = Note(waitingText);
                AutomationProperties.SetLiveSetting(waiting, AutomationLiveSetting.Polite);
                Content = Page("Confirm on your new device", "", waiting, Progress());
                Touch();
            });

            while (!ct.IsCancellationRequested && !stopped && !stopping)
            {
                if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= joinCreds.ExpiresAtUnixSeconds)
                {
                    joinCreds.Zero();
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                        ShowApproverScanError(activeLifecycle, "The link code expired before linking finished.");
                    });
                    return;
                }

                try
                {
                    var incoming = await activeLifecycle.PollIncomingDeviceLinkAsync(joinCreds, ct).ConfigureAwait(false);
                    if (incoming is not null)
                    {
                        ct.ThrowIfCancellationRequested();
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope) || !CanLink())
                            {
                                joinCreds.Zero();
                                return;
                            }
                            ShowLinkDropConfirmation(activeLifecycle, joinCreds, incoming);
                        });
                        return;
                    }
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!ct.IsCancellationRequested && !stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope) && waiting is not null)
                            waiting.Text = waitingText;
                    });
                }
                catch (ServiceBusyException busy)
                {
                    await Task.Delay(LinkDropBusyDelay(busy), ct).ConfigureAwait(false);
                    continue;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound ||
                                                     ex.StatusCode == System.Net.HttpStatusCode.Gone)
                {
                    joinCreds.Zero();
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                        ShowApproverScanError(activeLifecycle, "The link code expired or was cancelled.");
                    });
                    return;
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    // A per-request timeout is not a cancellation. Keep waiting and say so.
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!ct.IsCancellationRequested && !stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope) && waiting is not null)
                            waiting.Text = "Offline. Will finish when connected.";
                    });
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or WebSocketException)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!ct.IsCancellationRequested && !stopped && !stopping && ReferenceEquals(activeLinkFlowCts, scope) && waiting is not null)
                            waiting.Text = "Offline. Will finish when connected.";
                    });
                }

                await Task.Delay(LinkDropPollIntervalMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            joinCreds.Zero();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                ShowApproverScanError(activeLifecycle, "Couldn't confirm the new device. Check your connection and try again.");
            });
        }
        catch (OperationCanceledException)
        {
            joinCreds.Zero();
        }
        catch (Exception ex)
        {
            joinCreds.Zero();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || stopped || stopping || !ReferenceEquals(activeLinkFlowCts, scope)) return;
                ShowApproverScanError(activeLifecycle, FriendlyLinkError(ex, "Couldn't connect to the new device."));
            });
        }
    }

    private void ShowLinkDropConfirmation(
        AccountLifecycle activeLifecycle, LinkDropCredentials creds, AccountLifecycle.PendingIncomingDeviceLink pending)
    {
        ClearLinkPage();
        if (!EnterSensitiveSurface(requireProtection: true))
        {
            creds.Zero();
            CryptographicOperations.ZeroMemory(pending.Request);
            CryptographicOperations.ZeroMemory(pending.RequestCommitment);
            ShowApproverScanError(activeLifecycle, ScreenProtectionUnavailable);
            return;
        }
        activeApproverOfferCreds = creds;
        string deviceLabel = string.IsNullOrWhiteSpace(pending.DeviceLabel) ? "New device" : pending.DeviceLabel;

        var safetyCard = SafetyCodeCard(pending.SafetyCode, pending.RequestCommitment);
        var matchCheck = ConfirmCheck("Codes match on both devices.");
        var error = ErrorNote();
        var approve = Primary("Approve device");
        approve.IsEnabled = false;
        matchCheck.IsCheckedChanged += (_, _) =>
        {
            bool agreed = matchCheck.IsChecked == true;
            approve.IsEnabled = agreed;
            if (agreed) error.Text = "";
        };
        var deny = Link("Deny");

        clearLinkPage = () =>
        {
            matchCheck.IsChecked = false;
            CryptographicOperations.ZeroMemory(pending.Request);
            CryptographicOperations.ZeroMemory(pending.RequestCommitment);
            LeaveSensitiveSurface();
        };

        approve.Click += (_, _) =>
        {
            if (!CanLink() || !CanUseWorkspace()) return;
            if (matchCheck.IsChecked != true)
            {
                error.Text = "Check that both devices show the same code first.";
                return;
            }
            activeApproverOfferCreds = null;
            clearLinkPage = null;
            matchCheck.IsChecked = false;
            approve.IsEnabled = false;
            approve.Content = "Approving...";
            deny.IsEnabled = false;
            BeginDeviceApproval(async ct =>
            {
                if (!CanLink() || !ReferenceEquals(lifecycle, activeLifecycle))
                    throw new CryptographicException("Device linking unavailable.");
                await activeLifecycle.ApproveAndDeliverDeviceLinkAsync(creds, pending.Request, AdminProtector(), ct);
                ct.ThrowIfCancellationRequested();
                shell?.RefreshAccountSummary();
                UpdateServiceAccess();
                ShowLinkApprovalSent(deviceLabel);
            }, () =>
            {
                creds.Zero();
                CryptographicOperations.ZeroMemory(pending.Request);
                CryptographicOperations.ZeroMemory(pending.RequestCommitment);
                LeaveSensitiveSurface();
            });
        };

        deny.Click += (_, _) =>
        {
            CancelActiveLinkFlow(cancelRemoteOffer: true);
            ClearLinkPage();
            shell?.RefreshAccountSummary();
            ShowShellContent();
        };

        var deviceBadge = new Border
        {
            Background = Palette.Inset,
            BorderBrush = Palette.Stroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(12, 5),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    Icons.Stroke(Icons.Devices, 14, Palette.Secondary),
                    new TextBlock { Text = deviceLabel, FontSize = 12.5, FontWeight = FontWeight.Medium, Foreground = Palette.Primary }
                }
            }
        };

        Content = Page("Confirm device",
            "Make sure both devices show this safety code.",
            deviceBadge, safetyCard, matchCheck, error, approve, deny);
        Touch();
    }

    private void ShowLinkApprovalSent(string deviceLabel)
    {
        ClearLinkPage();
        var done = Primary("Done");
        done.Click += (_, _) =>
        {
            shell?.RefreshAccountSummary();
            UpdateServiceAccess();
            ShowShellContent();
        };
        Content = Page("Approval sent", $"Finish linking on {deviceLabel}.", done);
        Touch();
    }

    private void BeginDeviceApproval(Func<CancellationToken, Task> approve, Action cleanup)
    {
        var page = Page("Approving device", "", Progress());
        deviceApprovalPage = page;
        BeginWorkspace(approve, () =>
        {
            deviceApprovalPage = null;
            cleanup();
        }, DescribeDeviceApprovalFailure);
        if (ReferenceEquals(deviceApprovalPage, page)) Content = page;
    }

    private static string DescribeDeviceApprovalFailure(Exception error) => error switch
    {
        DeviceVerificationUnavailableException => error.Message,
        OperationCanceledException => "Approval cancelled.",
        SessionExpiredException or ServiceClockException or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
            => DescribeWorkspaceFailure(error),
        _ => "Couldn't confirm approval. Check Devices before trying again."
    };

    private static string GetDisplayShortCode(string? shortCode)
    {
        if (string.IsNullOrWhiteSpace(shortCode)) return "";
        return LinkDropProtocol.TryNormalizeShortCode(shortCode, out string normalized10)
            ? LinkDropProtocol.FormatShortCode(normalized10)
            : shortCode.Trim();
    }

    private Control BuildQrAndCodePanel(QrCodeView qrView, string formattedShortCode, long expiresAtUnixSeconds, TextBlock status, Action? regenerate)
    {
        bool expiredShown = false;
        bool forceExpired = false;
        Button? copyButton = null;
        TextBlock? displayedCode = null;
        expireApproverPanel = null;
        var panel = new StackPanel
        {
            Spacing = 14,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var qrHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 2),
            Child = qrView
        };
        panel.Children.Add(qrHost);
        if (!string.IsNullOrWhiteSpace(formattedShortCode))
        {
            var codeText = new TextBlock
            {
                Text = formattedShortCode,
                FontFamily = MonoFont,
                FontSize = 21,
                FontWeight = FontWeight.Bold,
                LetterSpacing = 1.5,
                Foreground = Palette.Primary
            };
            AutomationProperties.SetName(codeText, $"Link code {formattedShortCode}");

            var copyIcon = new ContentControl
            {
                Content = Icons.Stroke(Icons.Copy, 18, Palette.Primary),
                VerticalAlignment = VerticalAlignment.Center
            };
            var copyBtn = new Button
            {
                Content = copyIcon,
                Width = OperatingSystem.IsAndroid() ? 48 : 42,
                Height = OperatingSystem.IsAndroid() ? 48 : 42,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(10),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            copyButton = copyBtn;
            copyBtn.Classes.Add("secondary");
            ToolTip.SetTip(copyBtn, "Copy code");
            AutomationProperties.SetName(copyBtn, "Copy code");

            string clipValue = formattedShortCode.Replace("-", "");
            copyBtn.Click += async (_, _) =>
            {
                if (expiredShown) return;
                if (string.IsNullOrEmpty(clipValue) || !await ClipboardText.TryCopyAsync(copyBtn, clipValue))
                {
                    status.Text = ClipboardText.Unavailable;
                    return;
                }
                if (expiredShown) return;
                copyIcon.Content = Icons.Stroke(Icons.Check, 18, Palette.Primary);
                ToolTip.SetTip(copyBtn, "Copied");
                AutomationProperties.SetName(copyBtn, "Copied");
                var resetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                resetTimer.Tick += (_, _) =>
                {
                    resetTimer.Stop();
                    if (expiredShown) return;
                    copyIcon.Content = Icons.Stroke(Icons.Copy, 18, Palette.Primary);
                    ToolTip.SetTip(copyBtn, "Copy code");
                    AutomationProperties.SetName(copyBtn, "Copy code");
                };
                resetTimer.Start();
            };

            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 12
            };
            displayedCode = codeText;
            codeText.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(codeText);
            Grid.SetColumn(copyBtn, 1);
            row.Children.Add(copyBtn);

            panel.Children.Add(new Border
            {
                Background = Palette.Inset,
                BorderBrush = Palette.Stroke,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(18, 13),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Child = row
            });
        }

        // Single calm status + countdown pill
        status.FontSize = 12.5;
        status.Foreground = Palette.Secondary;
        status.VerticalAlignment = VerticalAlignment.Center;

        var sep = new TextBlock
        {
            Text = "·",
            FontSize = 12.5,
            Foreground = Palette.Muted,
            VerticalAlignment = VerticalAlignment.Center
        };

        var countdownText = new TextBlock
        {
            FontSize = 12.5,
            FontFamily = MonoFont,
            Foreground = Palette.Muted,
            VerticalAlignment = VerticalAlignment.Center
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        void UpdateCountdown()
        {
            long remaining = Math.Max(0, expiresAtUnixSeconds - DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            bool expired = forceExpired || remaining == 0;
            if (!expired) countdownText.Text = $"{remaining / 60}:{remaining % 60:00}";
            if (expired && !expiredShown)
            {
                // Same slot, same row: Copy becomes New code instead of adding a button below.
                expiredShown = true;
                timer.Stop();
                if (!forceExpired) status.Text = "Code expired";
                countdownText.IsVisible = false;
                sep.IsVisible = false;
                qrView.Opacity = 0.35;
                if (displayedCode is not null) displayedCode.IsVisible = false;
                if (regenerate is null && copyButton?.Parent is Grid row && row.Parent is Border card)
                    card.IsVisible = false;
                if (copyButton is { } staleCopy)
                {
                    staleCopy.IsEnabled = regenerate is not null;
                    if (regenerate is not null)
                    {
                        staleCopy.Content = "New code";
                        ToolTip.SetTip(staleCopy, "Generate a new code");
                        staleCopy.Width = double.NaN;
                        staleCopy.HorizontalAlignment = HorizontalAlignment.Stretch;
                        Grid.SetColumn(staleCopy, 0);
                        Grid.SetColumnSpan(staleCopy, 2);
                        AutomationProperties.SetName(staleCopy, "Generate a new code");
                        staleCopy.Click += (_, _) =>
                        {
                            staleCopy.IsEnabled = false;
                            staleCopy.Content = "Creating...";
                            regenerate();
                        };
                    }
                }
            }
        }
        if (regenerate is not null)
            expireApproverPanel = () => { forceExpired = true; UpdateCountdown(); };
        UpdateCountdown();
        timer.Tick += (_, _) =>
        {
            if (!qrView.IsAttachedToVisualTree()) { timer.Stop(); return; }
            UpdateCountdown();
        };
        qrView.AttachedToVisualTree += (_, _) =>
        {
            UpdateCountdown();
            if (!expiredShown) timer.Start();
        };
        qrView.DetachedFromVisualTree += (_, _) => timer.Stop();

        panel.Children.Add(new Border
        {
            Background = Palette.Inset,
            BorderBrush = Palette.Divider,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(14, 7),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    Icons.Stroke(Icons.Clock, 14, Palette.Muted),
                    status,
                    sep,
                    countdownText
                }
            }
        });

        return panel;
    }

    private Control SafetyCodeCard(string safetyCode, byte[] requestCommitment)
    {
        var caption = new TextBlock
        {
            Text = "SAFETY CODE",
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            LetterSpacing = 1.2,
            Foreground = Palette.Muted,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var readable = new TextBlock
        {
            Text = safetyCode,
            FontFamily = MonoFont,
            FontSize = 26,
            FontWeight = FontWeight.Bold,
            LetterSpacing = 2.2,
            Foreground = Palette.Primary,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        AutomationProperties.SetName(readable, $"Safety code {safetyCode}");

        var fullHex = Convert.ToHexString(requestCommitment).ToLowerInvariant();
        var hexText = new TextBox
        {
            Text = fullHex,
            IsReadOnly = true,
            FontFamily = MonoFont,
            FontSize = 12,
            MaxHeight = 64,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };
        hexText.Classes.Add("login");
        TextInputOptions.SetIsSensitive(hexText, true);

        var toggle = Link("Verify full code");
        toggle.FontSize = 12.5;
        toggle.Click += (_, _) =>
        {
            hexText.IsVisible = !hexText.IsVisible;
            toggle.Content = hexText.IsVisible ? "Hide full code" : "Verify full code";
        };

        return new Border
        {
            Background = Palette.Inset,
            BorderBrush = Palette.Stroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(20, 18),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = new StackPanel
            {
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { caption, readable, toggle, hexText }
            }
        };
    }

    private Button SecondaryActionButton(string text)
    {
        var btn = new Button
        {
            Content = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            MinHeight = OperatingSystem.IsAndroid() ? 44 : 38,
            Padding = new Thickness(16, 8)
        };
        btn.Classes.Add("secondary");
        return btn;
    }

    private static async Task CancelDropBestEffortAsync(LinkDropCredentials creds)
    {
        try
        {
            using var wire = new YinwyrWireClient(new Uri(creds.ServiceOrigin, UriKind.Absolute));
            await wire.CancelLinkDropAsync(creds.BoxId, creds.BoxAuthToken, includeSession: false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"Link drop cancellation failed: {ex.GetType().Name}."); }
        finally { creds.Zero(); }
    }

    private static string FriendlyLinkError(Exception ex, string fallback) => ex switch
    {
        ServiceBusyException => "YINWYR is busy right now. Wait a moment and try again.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone } =>
            "This code was not found or has expired.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Conflict } =>
            "This code was already used to send a link request. Generate a new code and try again.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } =>
            "Too many active link codes. Wait a moment and try again.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden } =>
            "That code isn't valid or doesn't match this account.",
        HttpRequestException or IOException or WebSocketException =>
            "Couldn't reach YINWYR. Check your connection and try again.",
        InvalidDataException => ex.Message,
        _ => fallback
    };


    private void ShowNewDeviceLinkManual()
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
                byte[] request;
                try { request = await RequestForLinkAsync(lifecycle, id, label, ct); }
                catch (InvalidDataException ex) { ShowNewDeviceLinkWithError(ex.Message); return; }
                ct.ThrowIfCancellationRequested();
                ShowPendingDeviceLink(request);
            });
        };
        back.Click += (_, _) => { ClearLinkPage(); ShowNewDeviceLink(); };
        handle.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter) { next.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); e.Handled = true; }
        };
        Content = Page("Link this device (manual)",
            "Approve this device from YINWYR on a device you already use.", handle, error, next, back);
        FocusEntryPage(() => handle.Focus());
        Touch();
    }

    private async Task<byte[]> LookupAccountIdAsync(string normalizedHandle, CancellationToken ct)
    {
        if (origin is null) throw new CryptographicException("Account service unavailable.");
        using var wire = CreateWire();
        var log = await wire.LookupControlLogAsync(null, normalizedHandle, ct).ConfigureAwait(false);
        if (log.Count == 0) throw new EntryException("No account with that username.");
        return ControlChainState.ReplayLog(log).AccountId.ToArray();
    }

    private void ShowPendingDeviceLink(byte[] request)
    {
        ClearLinkPage();
        var outgoing = TransferField("Link request", RequestPrefix + Convert.ToBase64String(request), true, 100_000);
        var incoming = TransferField("Link code from your trusted device", "", false, 260_000);
        var confirmed = ConfirmCheck("I received this link code directly from my trusted device.");
        var error = ErrorNote();
        var finish = Primary("Finish linking");
        finish.IsEnabled = false;
        confirmed.IsCheckedChanged += (_, _) =>
        {
            bool agreed = confirmed.IsChecked == true;
            finish.IsEnabled = agreed;
            if (agreed) error.Text = "";
        };
        var resume = Link("Resume saved approval");
        resume.IsVisible = vault?.HasSavedDeviceLinkApproval() == true;
        finish.Click += (_, _) =>
        {
            if (confirmed.IsChecked != true) { error.Text = "Confirm where the link code came from."; return; }
            if (!UnpackTransfer(incoming.Text, DeviceReplyPrefix, ReturnPrefix, 4096, out var approval,
                    OwnerWelcomePrefix, 128 * 1024, out var welcome))
            {
                error.Text = "Enter the complete link code.";
                incoming.Focus();
                return;
            }
            Begin(ct => FinishDeviceLinkAsync(approval, welcome, ct));
        };
        resume.Click += (_, _) => Begin(ct => FinishDeviceLinkAsync(null, null, ct));
        var lockNow = Link("Lock");
        lockNow.Click += (_, _) => _ = LockAsync();
        clearLinkPage = () => { outgoing.Text = incoming.Text = ""; confirmed.IsChecked = false; };
        Content = Page("Link this device",
            "Send this request to a device you already use. Paste the link code it gives you here.",
            outgoing, Note("Link code from your trusted device"), incoming, confirmed, error, finish, resume, lockNow);
        Touch();
    }

    private async Task FinishDeviceLinkAsync(byte[]? approval, byte[]? welcome, CancellationToken ct)
    {
        if (!CanLink() || lifecycle is null) throw new CryptographicException("Device linking is unavailable.");
        try
        {
            await lifecycle.CompleteDeviceLinkAsync(approval, ct);
            ct.ThrowIfCancellationRequested();
            if (welcome is not null)
            {
                await lifecycle.CompleteOwnerGroupAdmissionAsync(welcome, ct);
                ct.ThrowIfCancellationRequested();
            }
            Store().SetSignedOut(false);
            await OpenWorkspaceAsync(ct, authenticated: true);
        }
        finally
        {
            if (approval is not null) CryptographicOperations.ZeroMemory(approval);
            if (welcome is not null) CryptographicOperations.ZeroMemory(welcome);
        }
    }

    private void ShowApproveDeviceLinkManual()
    {
        if (!CanLink() || shell is null || lifecycle is null || vault is null ||
            stopped || stopping || operation is not null || locking is not null) return;
        ClearLinkPage();
        var chain = ControlChainState.ReplayLog(vault.LoadControlLog());
        var input = TransferField("Link request from the new device", "", false, 100_000);
        var error = ErrorNote();
        var review = Primary("Review request");
        var back = Link("Back");
        clearLinkPage = () => input.Text = "";
        review.Click += (_, _) =>
        {
            byte[]? request = ParseTransfer(input.Text, RequestPrefix, 70_000);
            if (request is null) { error.Text = "Paste the complete link request."; return; }
            string description;
            try
            {
                var parsed = PairingCeremony.DecodeLinkRequest(request, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                if (!parsed.AccountId.AsSpan().SequenceEqual(chain.AccountId))
                {
                    CryptographicOperations.ZeroMemory(request);
                    error.Text = "This request targets another account.";
                    return;
                }
                description = $"Device: {parsed.DeviceLabel}. Confirm that this is the exact request from the new device.";
            }
            catch (InvalidDataException)
            {
                CryptographicOperations.ZeroMemory(request);
                error.Text = "This request is invalid or expired. Start again on the new device.";
                return;
            }
            ShowLinkConfirmation(request, description);
        };
        back.Click += (_, _) => { ClearLinkPage(); LeaveSensitiveSurface(); ShowShellContent(); };
        Content = Page("Link a device (manual)", "Paste the link request shown on the new device.", input, error, review, back);
        Touch();
    }

    private void ShowLinkConfirmation(byte[] request, string description)
    {
        if (!EnterSensitiveSurface(requireProtection: true))
        {
            CryptographicOperations.ZeroMemory(request);
            ReturnToWorkspace();
            shell?.ShowOperationError(ScreenProtectionUnavailable);
            return;
        }
        ClearLinkPage();
        var digest = TransferField("Safety code", Convert.ToHexString(PairingCeremony.ComputeRequestCommitment(request)).ToLowerInvariant(), true, 96);
        var check = ConfirmCheck("I checked this exact request directly with the device I want to link.");
        var error = ErrorNote();
        var approve = Primary("Approve");
        approve.IsEnabled = false;
        check.IsCheckedChanged += (_, _) =>
        {
            bool agreed = check.IsChecked == true;
            approve.IsEnabled = agreed;
            if (agreed) error.Text = "";
        };
        var back = Link("Back");
        clearLinkPage = () =>
        {
            digest.Text = "";
            check.IsChecked = false;
            CryptographicOperations.ZeroMemory(request);
            LeaveSensitiveSurface();
        };
        approve.Click += (_, _) =>
        {
            if (!CanLink() || !CanUseWorkspace()) return;
            if (check.IsChecked != true) { error.Text = "Check the request on your new device first."; return; }
            clearLinkPage = null;
            digest.Text = "";
            check.IsChecked = false;
            approve.IsEnabled = false;
            approve.Content = "Approving...";
            BeginDeviceApproval(async ct =>
            {
                if (!CanLink() || lifecycle is null) throw new CryptographicException("Device linking unavailable.");
                var administrator = AdminProtector();
                var result = await lifecycle.ApproveDeviceRequestAsync(request, administrator, ct);
                ct.ThrowIfCancellationRequested();
                byte[] welcome = await lifecycle.CreateOwnerGroupWelcomeAsync(request, administrator, ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    ShowApprovalReturn(PackTransfer(DeviceReplyPrefix, ReturnPrefix, result.ApprovalReturn, OwnerWelcomePrefix, welcome));
                }
                finally { CryptographicOperations.ZeroMemory(welcome); }
            }, () =>
            {
                CryptographicOperations.ZeroMemory(request);
                LeaveSensitiveSurface();
            });
        };
        back.Click += (_, _) => ShowApproveDeviceLinkManual();
        Content = Page("Confirm device", description, digest, check, error, approve, back);
        Touch();
    }

    private void ShowRevokeDevice(string deviceId)
    {
        if (!CanLink() || shell is null || lifecycle is null || vault is null ||
            stopped || stopping || operation is not null || locking is not null) return;
        byte[] id;
        try { id = Convert.FromHexString(deviceId); }
        catch (FormatException) { return; }
        var chain = ControlChainState.ReplayLog(vault.LoadControlLog());
        var target = chain.ActiveDevices.SingleOrDefault(d => d.DeviceId.AsSpan().SequenceEqual(id));
        if (target is null) return;
        ClearLinkPage();
        var eraseOnline = ConfirmCheck("Erase its data if online");
        eraseOnline.IsChecked = lockMode == AppLockMode.RequireUnlockKey;
        var remove = Primary("Remove device");
        remove.Classes.Remove("primary");
        remove.Classes.Add("danger");
        var cancel = Link("Cancel");
        remove.Click += (_, _) =>
        {
            bool eraseLocal = eraseOnline.IsChecked == true;
            RunPageAction(remove, async ct =>
            {
                if (!CanLink() || lifecycle is null) throw new CryptographicException("Device removal unavailable.");
                await RevokeDevicesCoreAsync([id], protector =>
                    lifecycle.RevokeDeviceAsync(id, protector, ct, eraseLocal));
                ct.ThrowIfCancellationRequested();
                shell?.RefreshAccountSummary();
                ShowShellContent();
            }, DescribeRemovalFailure);
        };
        cancel.Click += (_, _) => { ClearLinkPage(); ShowShellContent(); };
        Content = Page("Remove " + target.Label + "?",
            "This device will lose account access. Copies it already received remain.",
            eraseOnline, remove, cancel);
        Touch();
    }

    private void ShowRevokeAllDevices()
    {
        if (!CanLink() || shell is null || lifecycle is null || vault is null ||
            stopped || stopping || operation is not null || locking is not null) return;
        byte[][] targets;
        try
        {
            var snapshot = vault.BuildWorkspaceSnapshot(isOnline: false, hasMissingProof: false, summariesOnly: true);
            targets = snapshot.Devices
                .Where(d => !d.IsCurrentDevice && !d.PendingRemoval)
                .Select(d => Convert.FromHexString(d.Id)).ToArray();
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or InvalidDataException
            or Microsoft.Data.Sqlite.SqliteException) { return; }
        if (targets.Length == 0) return;
        ClearLinkPage();
        var eraseOnline = ConfirmCheck(targets.Length == 1 ? "Erase its data if online" : "Erase their data if online");
        eraseOnline.IsChecked = lockMode == AppLockMode.RequireUnlockKey;
        var remove = Primary(targets.Length == 1 ? "Remove other device" : "Remove other devices");
        remove.Classes.Remove("primary");
        remove.Classes.Add("danger");
        var cancel = Link("Cancel");
        remove.Click += (_, _) =>
        {
            bool eraseLocal = eraseOnline.IsChecked == true;
            RunPageAction(remove, async ct =>
            {
                if (!CanLink() || lifecycle is null) throw new CryptographicException("Device removal unavailable.");
                await RevokeDevicesCoreAsync(targets, protector =>
                    lifecycle.RevokeAllOtherDevicesAsync(targets, protector, ct, eraseLocal));
                ct.ThrowIfCancellationRequested();
                shell?.RefreshAccountSummary();
                ShowShellContent();
            }, DescribeRemovalFailure);
        };
        cancel.Click += (_, _) => { ClearLinkPage(); ShowShellContent(); };
        Content = Page(targets.Length == 1 ? "Remove 1 other device?" : $"Remove {targets.Length} other devices?",
            targets.Length == 1
                ? "The other device will lose account access. Copies it already received remain. This device stays linked."
                : $"All {targets.Length} other devices will lose account access. Copies they already received remain. This device stays linked.",
            eraseOnline, remove, cancel);
        Touch();
    }

    // The lifecycle call asks for administrator authorization itself: once for a
    // single removal, once for the whole revoke-all. So this just shows progress.
    private async Task RevokeDevicesCoreAsync(byte[][] targets,
        Func<IVaultKeyProtector, Task<WitnessedDirectory>> remove)
    {
        var protector = AdminProtector();
        await Dispatcher.UIThread.InvokeAsync(() => ShowRevocationProgress(targets));
        _ = await remove(protector).ConfigureAwait(false);
    }

    private static string DescribeRemovalFailure(Exception failure) => failure switch
    {
        PartialDeviceRevocationException partial => partial.Message,
        DeviceVerificationUnavailableException => failure.Message,
        OperationCanceledException => "Removal cancelled.",
        CryptographicException or HttpRequestException or TimeoutException =>
            "Couldn't confirm removal. Check your devices before retrying.",
        _ => DescribeWorkspaceFailure(failure)
    };

    private void ShowRevocationProgress(byte[][] targets)
    {
        Content = Page("Devices", "Linked devices",
            Note(targets.Length == 1 ? "Removing the other device…" : $"Removing {targets.Length} devices…"),
            Progress());
        Touch();
    }

    private void ShowApprovalReturn(string replyCode)
    {
        ClearLinkPage();
        if (!EnterSensitiveSurface(requireProtection: true)) throw new ScreenProtectionException();
        var output = TransferField("Link code", replyCode, true, 260_000);
        var done = Primary("Done");
        clearLinkPage = () => { output.Text = ""; LeaveSensitiveSurface(); };
        done.Click += (_, _) =>
        {
            ClearLinkPage();
            shell?.RefreshAccountSummary();
            UpdateServiceAccess();
            ShowShellContent();
        };
        Content = Page("Link code ready", "Send this code to the new device. It links the device and opens your account there.",
            output, done);
        Touch();
    }

    private void ShowJoinOwnerGroup()
    {
        if (!CanLink() || !CanUseWorkspace()) return;
        ClearLinkPage();
        var input = TransferField("Device connection code", "", false, 180_000);
        var check = ConfirmCheck("I received this code directly from my trusted device.");
        var error = ErrorNote();
        var join = Primary("Connect");
        join.IsEnabled = false;
        check.IsCheckedChanged += (_, _) =>
        {
            bool agreed = check.IsChecked == true;
            join.IsEnabled = agreed;
            if (agreed) error.Text = "";
        };
        var back = Link("Back");
        clearLinkPage = () => { input.Text = ""; check.IsChecked = false; };
        join.Click += (_, _) =>
        {
            if (check.IsChecked != true) { error.Text = "Confirm where the code came from first."; return; }
            byte[]? record = ParseTransfer(input.Text, OwnerWelcomePrefix, 128 * 1024);
            if (record is null) { error.Text = "Enter the full connection code."; return; }
            RunPageAction(join, async ct =>
            {
                await lifecycle!.CompleteOwnerGroupAdmissionAsync(record, ct);
                bool ready = await SynchronizeOwnDevicesAsync(ct);
                ct.ThrowIfCancellationRequested();
                shell!.RefreshAccountSummary();
                ReturnToWorkspace();
                if (!ready) shell.ShowOperationError("Other devices still need to connect.");
            });
        };
        back.Click += (_, _) => ReturnToWorkspace();
        Content = Page("Finish linking", "Enter the connection code from your trusted device.", input, check, error, join, back);
        Touch();
    }

    private static TextBox TransferField(string name, string text, bool readOnly, int limit)
    {
        var field = new TextBox
        {
            Text = text,
            PlaceholderText = name,
            IsReadOnly = readOnly,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxLength = limit,
            MaxHeight = 150,
            MinHeight = 64,
            IsUndoEnabled = false,
            FontFamily = MonoFont
        };
        field.Classes.Add("login");
        TextInputOptions.SetIsSensitive(field, true);
        TextInputOptions.SetShowSuggestions(field, false);
        TextInputOptions.SetAutoCapitalization(field, false);
        AutomationProperties.SetName(field, name);
        return field;
    }

    private static byte[]? ParseTransfer(string? text, string prefix, int maxBytes)
    {
        text = text?.Trim();
        if (text is null || !text.StartsWith(prefix, StringComparison.Ordinal) ||
            text.Length > prefix.Length + 4 * ((maxBytes + 2) / 3)) return null;
        try
        {
            string value = text[prefix.Length..];
            byte[] bytes = Convert.FromBase64String(value);
            return bytes.Length is > 0 && bytes.Length <= maxBytes && Convert.ToBase64String(bytes) == value ? bytes : null;
        }
        catch (FormatException) { return null; }
    }
}
