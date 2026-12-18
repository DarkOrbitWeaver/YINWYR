using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Views;

// All account transitions run on the UI dispatcher. Lock detaches sensitive views
// before cancelling any ceremony, then waits for its owner and durable writers.
public sealed partial class AccountHost : UserControl
{
    private readonly string directory;
    private readonly LoginView login;
    private readonly Func<IAccountPasskeys?> passkeys;
    private readonly Func<string, IVaultKeyProtector?> hardware;
    private readonly Uri? origin;
    private readonly bool platformReady;
    private readonly IVoiceNoteAudio? voiceAudio;
    private readonly Func<IReadOnlyList<Uri>>? readAndroidClipboardUris;
    private readonly INotificationPresenter? notifications;
    private readonly IBackgroundDelivery? backgroundDelivery;
    private readonly Func<IVaultKeyProtector?>? deviceKeyProtector;
    private readonly Func<bool>? isForeground;
    private IVaultKeyProtector? deviceProtectorInstance;
    private AppLockMode lockMode = AppLockMode.Normal;
    private PinLockView? pinLockView;
    private bool pinLocked;
    private int pinFailures;
    private bool suppressAutoOpen;
    private bool autoOpenPending;
    private string? pendingChatAfterUnlock;
    private string? fullLockMessage;
    private VoiceRecordingGesture? activeVoiceGesture;
    private bool attachmentPreviewActive;
    private readonly LockGenerationFence fence = new();
    private readonly DispatcherTimer idleTimer;
    private long lastInput = Environment.TickCount64;
    private CancellationTokenSource? operationCancellation;
    private Task? operation;
    private Task? locking;
    private Task? sessionExpiry;
    private CancellationTokenSource? inboxSyncCancellation;
    private Task? inboxSyncTask;
    private Action? clearPrompt;
    private EncryptedVault? vault;
    private AccountLifecycle? lifecycle;
    private AppShellView? shell;
    private bool stopped;
    private bool stopping;
    private bool platformReducedMotion;
#if DEBUG
    public sealed class DebugHooks
    {
        public Func<HttpMessageHandler>? CreateWireHandler { get; init; }
        public Func<HttpFreshnessWitness?>? CreateWitness { get; init; }
        public Func<string, IVaultKeyProtector?>? OverrideProtector { get; init; }
        public bool AllowImportedTestVault { get; init; }
        public bool AutoConfirmRecovery { get; init; }
        public Action<AccountHost>? OnEntryShown { get; init; }
        public Action<AppShellView, AccountLifecycle?, EncryptedVault>? OnWorkspaceOpened { get; init; }
    }

    private readonly DebugHooks? debugHooks;
#endif

    public AccountHost(LoginView login, string directory, Uri? origin,
        Func<IAccountPasskeys?> passkeys, Func<string, IVaultKeyProtector?> hardware, bool platformReady,
        IVoiceNoteAudio? voiceAudio = null, Func<IReadOnlyList<Uri>>? readAndroidClipboardUris = null,
        INotificationPresenter? notifications = null, IBackgroundDelivery? backgroundDelivery = null,
        Func<IVaultKeyProtector?>? deviceKeyProtector = null, Func<bool>? isForeground = null
#if DEBUG
        , DebugHooks? debugHooks = null
#endif
        )
    {
        this.login = login;
        this.directory = directory;
        this.origin = origin;
        this.passkeys = passkeys;
        this.hardware = hardware;
        this.platformReady = platformReady;
        this.voiceAudio = voiceAudio;
        this.readAndroidClipboardUris = readAndroidClipboardUris;
        this.notifications = notifications;
        this.backgroundDelivery = backgroundDelivery;
        this.deviceKeyProtector = deviceKeyProtector;
        this.isForeground = isForeground;
#if DEBUG
        this.debugHooks = debugHooks;
#endif

        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        login.CreateRequested += () => ShowEnrollment();
        login.UnlockRequested += () => Begin(OpenAsync);
        login.LinkRequested += ShowNewDeviceLink;
        login.RecoveryRequested += ShowRecovery;
        AddHandler(InputElement.KeyDownEvent, (_, _) => Touch(), RoutingStrategies.Tunnel, true);
        AddHandler(InputElement.PointerPressedEvent, (_, _) => Touch(), RoutingStrategies.Tunnel, true);
        AddHandler(InputElement.PointerWheelChangedEvent, (_, _) => Touch(), RoutingStrategies.Tunnel, true);
        idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        idleTimer.Tick += (_, _) =>
        {
            if (shell is not null)
            {
                UpdateServiceAccess();
                if (operation is null && locking is null && sessionExpiry is not { IsCompleted: false } && lifecycle is { } owner &&
                    owner.SessionExpiresAtUnixSeconds is > 0 && owner.SessionExpiresAtUnixSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                    sessionExpiry = ExpireSessionAsync(owner);
            }
            if (!pinLocked && vault is not null && shell is not null &&
                Environment.TickCount64 - lastInput >= TimeSpan.FromMinutes(2).TotalMilliseconds)
            {
                if (lockMode == AppLockMode.Pin) EnterPinLock();
                else if (lockMode == AppLockMode.RequireUnlockKey) _ = LockAsync();
            }
        };
        ShowEntry();
    }

    private async Task ExpireSessionAsync(AccountLifecycle owner)
    {
        try { await owner.ExpireSessionAsync(); }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
        if (ReferenceEquals(lifecycle, owner)) UpdateServiceAccess();
    }

    private void Touch() => lastInput = Environment.TickCount64;

    private IVaultKeyProtector Protector(string purpose) =>
#if DEBUG
        debugHooks?.OverrideProtector?.Invoke(purpose) ??
#endif
        new ExternalSecretVaultKeyProtector(
        ct => RequestSecretAsync(purpose, ct), hardware(purpose),
        (secret, ct) => ConfirmSecretAsync(purpose, secret, ct));

    private IVaultKeyProtector? DeviceProtector()
    {
        deviceProtectorInstance ??= deviceKeyProtector?.Invoke();
        return deviceProtectorInstance;
    }

    private ProtectedVault Store()
    {
        var protector = Protector("vault");
        var deviceProtector = DeviceProtector();
#if DEBUG
        if (debugHooks is { AllowImportedTestVault: true })
            return ProtectedVault.ForImportedLocalTest(directory, protector, deviceProtector);
#endif
        return new ProtectedVault(directory, protector, deviceProtector);
    }

    private bool CanUnlock() => platformReady && AccountAvailability.CanSignIn && Store().CanOpenExisting;
    private bool CanAutoUnlock() => platformReady && AccountAvailability.CanSignIn && Store().CanUseDeviceUnlock;
    private bool CanEnroll() => platformReady && AccountAvailability.CanCreateAccount && origin is not null &&
        passkeys() is not null &&
#if DEBUG
        (AccountServiceConfiguration.HasWitnessConfiguration || debugHooks?.CreateWitness is not null) &&
#else
        AccountServiceConfiguration.HasWitnessConfiguration &&
#endif
        Store().IsProtectionQualified && Protector("administrator").ProbeQualification().CanProtectKeys;

    private void ShowEntry(string? message = null, bool allowAutoOpen = true)
    {
        if (stopped || stopping) return;
        idleTimer.Stop();
        pinLocked = false;
        pinLockView = null;
        var presence = Store().Presence;
        if (presence != VaultPresence.Absent)
        {
            bool canUnlock = presence == VaultPresence.Present && CanUnlock();
            if (allowAutoOpen && !suppressAutoOpen && presence == VaultPresence.Present && CanAutoUnlock())
            {
                Content = Page("Opening YINWYR", "", Progress());
                if (!autoOpenPending)
                {
                    autoOpenPending = true;
                    Dispatcher.UIThread.Post(() =>
                    {
                        autoOpenPending = false;
                        if (stopped || stopping || operation is not null || locking is not null) return;
                        if (!allowAutoOpen || suppressAutoOpen || !CanAutoUnlock())
                        {
                            ShowEntry(null, allowAutoOpen: false);
                            return;
                        }
                        Begin(TryAutoOpenAsync);
                    });
                }
#if DEBUG
                debugHooks?.OnEntryShown?.Invoke(this);
#endif
                return;
            }
            var locked = new LockView(canUnlock, message ?? (presence switch
            {
                VaultPresence.Interrupted => "Your saved data is incomplete. Keep the existing files intact.",
                VaultPresence.Unavailable => "Can’t access your saved data. Check storage access.",
                _ => canUnlock ? null : "Unlock is unavailable."
            }));
            locked.UnlockRequested += () => { suppressAutoOpen = true; Begin(OpenAsync); };
            Content = locked;
#if DEBUG
            debugHooks?.OnEntryShown?.Invoke(this);
#endif
            return;
        }

        lockMode = AppLockMode.Normal;
        bool canEnroll = CanEnroll(), canLink = CanLink(), canRecover = CanRecover();
        login.SetAvailability(false, false, canEnroll, message ??
            (canEnroll || canLink || canRecover ? "" : "Account access is unavailable."), canLink, canRecover);
        Content = login;
#if DEBUG
        debugHooks?.OnEntryShown?.Invoke(this);
#endif
    }

    public void ShowWelcomeOnce(string root, bool reducedMotion)
    {
        platformReducedMotion = reducedMotion;
        shell?.SetPlatformMotionPreference(reducedMotion);
        if (!ReferenceEquals(Content, login)) return;
        bool firstLaunch = false;
        try
        {
            Directory.CreateDirectory(root);
            using var marker = File.Open(Path.Combine(root, "welcome.shown"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            firstLaunch = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        login.PlayReveal(reducedMotion || !firstLaunch);
    }

    private void ShowEnrollment(bool resume = false)
    {
        if (stopped || stopping || (!resume && operation is not null) || locking is not null || !CanEnroll()) return;
        var handle = new TextBox { PlaceholderText = "Username", MaxLength = 32 };
        TextInputOptions.SetShowSuggestions(handle, false);
        TextInputOptions.SetAutoCapitalization(handle, false);
        AutomationProperties.SetName(handle, "Username");
        handle.Classes.Add("login");
        var name = new TextBox { PlaceholderText = "Display name (optional)", MaxLength = 64 };
        name.Classes.Add("login");
        AutomationProperties.SetName(name, "Display name (optional)");
        var error = ErrorNote();
        var next = Primary("Continue");
        var back = Link("Back");
        next.Click += (_, _) =>
        {
            string normalized;
            try { normalized = HandleRules.NormalizeAndValidate(handle.Text ?? ""); }
            catch (ArgumentException) { error.Text = "Use 3–32 letters, numbers or underscores."; handle.Focus(); return; }
            string displayName = name.Text ?? "";
            handle.Text = name.Text = "";
            Begin(ct => EnrollAsync(normalized, displayName, ct));
        };
        back.Click += (_, _) => _ = LockAsync();
        Content = Page("Create an account", "", handle, name, error, next, back);
        Touch();
        handle.Focus();
    }

    private void Begin(Func<CancellationToken, Task> action)
    {
        if (stopped || stopping || operation is not null || locking is not null) return;
        Touch();
        ClearLinkPage();
        var cancellation = new CancellationTokenSource();
        operationCancellation = cancellation;
        long generation = fence.CurrentGeneration;
        operation = RunAsync(action, cancellation, generation);
        idleTimer.Start();
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, CancellationTokenSource cancellation, long generation)
    {
        await Task.Yield();
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            Content = Page("Please wait", "", Progress(), LinkCancel());
            await action(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            if (fence.IsStillValid(generation)) await ReturnToEntryAsync("Cancelled.");
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or InvalidOperationException or
            UnauthorizedAccessException or HttpRequestException or ArgumentException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (fence.IsStillValid(generation))
                await ReturnToEntryAsync("Couldn’t access your account. Your existing data has not been replaced.");
        }
        finally
        {
            if (ReferenceEquals(operationCancellation, cancellation))
            {
                operationCancellation = null;
                operation = null;
            }
            cancellation.Dispose();
            if (shell is not null && (pendingDocumentSelection is not null || documentPickerNotice is not null))
                Dispatcher.UIThread.Post(ResumePendingDocument);
        }
    }

    private async Task TryAutoOpenAsync(CancellationToken ct)
    {
        try
        {
            var store = Store();
            vault = await store.OpenDeviceAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (vault.ReadPrivacyPreferences().LockMode == AppLockMode.RequireUnlockKey)
            {
                store.DisableDeviceUnlock();
                throw new CryptographicException("A secure lock requires the saved unlock key.");
            }
            await OpenAfterVaultAsync(ct, fromDeviceKey: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            suppressAutoOpen = true;
            await DisposeWorkspaceAsync();
            ShowEntry(null, allowAutoOpen: false);
        }
        catch (Exception ex) when (IsEntryFailure(ex))
        {
            suppressAutoOpen = true;
            await DisposeWorkspaceAsync();
            ShowEntry("Quick unlock is unavailable. Enter your saved unlock key.", allowAutoOpen: false);
        }
    }

    private async Task OpenAsync(CancellationToken ct)
    {
        suppressAutoOpen = true;
        if (!CanUnlock()) throw new CryptographicException("Vault unlock is unavailable.");
        vault = await Store().OpenAsync(ct);
        ct.ThrowIfCancellationRequested();
        await OpenAfterVaultAsync(ct, fromDeviceKey: false);
    }

    private async Task OpenAfterVaultAsync(CancellationToken ct, bool fromDeviceKey)
    {
        if (vault is null) throw new InvalidOperationException("No unlocked vault.");
        if (!vault.HasAccount())
        {
            if (vault.HasPendingDeviceLink())
            {
                if (!CanLink()) throw new CryptographicException("Device linking is not available.");
                lifecycle = CreateLifecycle(vault) ?? throw new CryptographicException("Account service unavailable.");
                var request = await lifecycle.ReadPendingLinkRequestAsync(ct) ?? throw new InvalidDataException("Pending link request missing.");
                ShowPendingDeviceLink(request);
                return;
            }
            // A cancelled registration leaves the existing vault intact. Resume
            // enrollment after authenticating that vault, never create a replacement.
            if (!CanEnroll()) throw new CryptographicException("Enrollment is unavailable.");
            ShowEnrollment(resume: true);
            return;
        }
        if (vault.LoadEnrollment() is { IsConfirmed: false })
        {
            lifecycle = CreateLifecycle(vault) ?? throw new CryptographicException("Account service unavailable.");
            if (!await lifecycle.ConnectAsync(explicitSignIn: true, ct: ct))
                throw new CryptographicException("Account setup could not be confirmed.");
        }
        await OpenWorkspaceAsync(ct, showPinGate: fromDeviceKey);
    }

    private static bool IsEntryFailure(Exception ex) =>
        ex is CryptographicException or IOException or InvalidOperationException or
            UnauthorizedAccessException or HttpRequestException or ArgumentException or InvalidDataException or
            Microsoft.Data.Sqlite.SqliteException;

    private async Task EnrollAsync(string handle, string name, CancellationToken ct)
    {
        if (!CanEnroll() || origin is null) throw new CryptographicException("Enrollment is unavailable.");
        if (vault is null)
        {
            var store = Store();
            vault = await store.CreateAsync(ct, enableDeviceUnlock: store.CanCreateDeviceUnlock);
        }
        ct.ThrowIfCancellationRequested();
        if (vault.HasAccount()) throw new InvalidOperationException("Account already exists.");
        lifecycle = CreateLifecycle(vault) ?? throw new CryptographicException("Passkeys are unavailable.");
        string label = OperatingSystem.IsAndroid() ? "Android" : "Windows";
        await lifecycle.RegisterAsync(handle, name, label, Protector("administrator"), ConfirmRecoveryAsync, ct);
        ct.ThrowIfCancellationRequested();
        await OpenWorkspaceAsync(ct, showPinGate: false);
    }

    private AccountLifecycle? CreateLifecycle(EncryptedVault opened)
    {
        var authenticator = passkeys();
        if (origin is null || authenticator is null) return null;
        var verifier =
#if DEBUG
            debugHooks?.CreateWitness?.Invoke() ?? AccountServiceConfiguration.CreateWitness();
#else
            AccountServiceConfiguration.CreateWitness();
#endif
        if (verifier is null) return null;
        YinwyrWireClient? wire=null;
        try
        {
#if DEBUG
            wire = new YinwyrWireClient(origin, debugHooks?.CreateWireHandler?.Invoke());
#else
            wire=new YinwyrWireClient(origin);
#endif
            return new AccountLifecycle(opened,wire,authenticator,origin.GetLeftPart(UriPartial.Authority),verifier);
        }
        catch { wire?.Dispose(); verifier.Dispose(); throw; }
    }

    private async Task OpenWorkspaceAsync(CancellationToken ct, bool showPinGate = false)
    {
        if (vault is null) throw new InvalidOperationException("No unlocked vault.");
        var privacy = vault.ReadPrivacyPreferences();
        lockMode = privacy.LockMode;
        lifecycle ??= CreateLifecycle(vault);
        // Local access is independent of network availability. A failed service
        // authentication never becomes a claim of current identity or membership.
        if (lifecycle is not null)
        {
            try { await lifecycle.ConnectAsync(explicitSignIn: false, ct: ct); }
            catch (HttpRequestException) { }
        }
        ct.ThrowIfCancellationRequested();
        shell = AppShellView.OpenLocalWorkspace(vault);
        shell.SetPlatformMotionPreference(platformReducedMotion);
        shell.LockRequested += RequestLock;
        shell.SignOutRequested += RequestSignOut;
        shell.SignInRequested += RequestSignIn;
        shell.LinkDeviceRequested += ShowApproveDeviceLink;
        shell.JoinOwnerGroupRequested += ShowJoinOwnerGroup;
        shell.RepairOwnerGroupRequested += RequestRepairOwnerGroup;
        shell.RevokeDeviceRequested += ShowRevokeDevice;
        shell.ConnectContactRequested += ShowConnectContact;
        shell.SetupContactRequested += ShowContactSetup;
        shell.SendTextRequested += RequestSendText;
        shell.ForwardTextRequested += RequestForwardText;
        shell.ForwardAttachmentRequested += RequestForwardAttachment;
        shell.AttachmentFilesSelected += RequestAttachmentFiles;
        shell.AttachmentClipboardImageSelected += RequestClipboardImage;
        shell.AttachmentPickerRequested += RequestAndroidAttachmentPicker;
        shell.AndroidClipboardRequested += RequestAndroidClipboardFiles;
        shell.AttachmentExportPickerRequested += RequestAndroidExportPicker;
        shell.VoiceNoteRequested += RequestVoiceNote;
        shell.VoiceComposerStopRequested += StopVoiceForNavigation;
        shell.VoiceDraftReviewRequested += RequestVoiceDraftReview;
        shell.StickerLibraryRequested += RequestStickerLibrary;
        shell.StickerDraftReviewRequested += RequestStickerDraftReview;
        shell.TextAttachmentReviewRequested += RequestTextAttachmentReview;
        shell.PastedTextRequested += RequestPastedText;
        shell.PastedTextInsertRequested += InsertPastedText;
        shell.TextDraftPreviewRequested += RequestTextDraftPreview;
        shell.AttachmentSendRequested += RequestAttachmentSend;
        shell.AttachmentRemoveRequested += RequestAttachmentRemove;
        shell.AttachmentCaptionRequested += RequestAttachmentCaption;
        shell.AttachmentTransferCancelRequested += CancelAttachmentTransfer;
        shell.AttachmentPreviewRequested += RequestAttachmentPreview;
        shell.ImageDraftReviewRequested += RequestImageDraftReview;
        shell.AttachmentExportRequested += RequestAttachmentExport;
        shell.SendEditRequested += RequestMessageEdit;
        shell.WithdrawRequested += RequestMessageWithdrawal;
        shell.CancelPendingSendRequested += RequestCancelPendingSend;
        shell.RetryPendingSendRequested += RequestRetryPendingSend;
        shell.SendReactionRequested += RequestSendReaction;
        shell.RefreshMessagesRequested += RequestRefreshMessages;
        shell.BlockContactRequested += ShowBlockContact;
        shell.LockModeRequested += RequestLockMode;
        shell.ChangePinRequested += RequestChangePin;
        shell.NotificationSettingsChanged += UpdateBackgroundDeliveryState;
        shell.RequestNotificationPermission = RequestNotificationPermissionAsync;
        shell.OpenNotificationSettings = () => backgroundDelivery?.OpenNotificationSettings();
#if DEBUG
        Dispatcher.UIThread.Post(() => debugHooks?.OnWorkspaceOpened?.Invoke(shell, lifecycle, vault));
#endif
        shell.SetPrivacyState(privacy.LockMode, privacy.HasPin, Store().CanCreateDeviceUnlock);
        if (backgroundDelivery is not null)
            shell.SetNotificationPermissionState(backgroundDelivery.RequiresNotificationPermission, backgroundDelivery.HasNotificationPermission);
        UpdateServiceAccess();
        if (showPinGate && privacy.LockMode == AppLockMode.Pin && privacy.HasPin)
            EnterPinLock(cancelOperation: false);
        else
        {
            pinLocked = false;
            ShowShellContent();
        }
        Touch();
        idleTimer.Start();
        StartInboxSync();
        UpdateBackgroundDeliveryState();
        ConsumePendingChat();
    }

    private void StartInboxSync()
    {
        if (!AccountAvailability.CanSendMessages || lifecycle is null || shell is null) return;
        if (inboxSyncTask is { IsCompleted: false }) return;
        var cancellation = new CancellationTokenSource();
        inboxSyncCancellation = cancellation;
        inboxSyncTask = RunInboxSyncAsync(lifecycle, cancellation);
    }

    private async Task RunInboxSyncAsync(AccountLifecycle owner, CancellationTokenSource cancellation)
    {
        var ct = cancellation.Token;
        int retrySeconds = 2;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                long started = Environment.TickCount64;
                try
                {
                    if (!AccountAvailability.CanSendMessages ||
                        owner.SessionExpiresAtUnixSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                        continue;
                    }
                    await owner.ListenForInboxWakeAsync(async token =>
                    {
                        InboxSyncResult result = await owner.SyncDirectInboxesAsync(token).ConfigureAwait(false);
                        if (result.Changed) Dispatcher.UIThread.Post(() => RefreshAfterInboxSync(owner, result));
                    }, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is HttpRequestException or IOException or WebSocketException or
                    InvalidOperationException or InvalidDataException or CryptographicException or OperationCanceledException)
                {
                    if (!ct.IsCancellationRequested)
                        Trace.TraceWarning($"Inbox sync disconnected ({ex.GetType().Name}).");
                }
                if (Environment.TickCount64 - started >= 30_000) retrySeconds = 2;
                await Task.Delay(TimeSpan.FromSeconds(retrySeconds), ct).ConfigureAwait(false);
                retrySeconds = Math.Min(30, retrySeconds * 2);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(inboxSyncCancellation, cancellation))
            {
                inboxSyncCancellation = null;
                inboxSyncTask = null;
                cancellation.Dispose();
            }
        }
    }

    private void RefreshAfterInboxSync(AccountLifecycle owner, InboxSyncResult result)
    {
        if (!CanUseWorkspace() || !ReferenceEquals(lifecycle, owner) || operation is not null || locking is not null) return;
        var window = TopLevel.GetTopLevel(this) as Window;
        bool focused = isForeground?.Invoke() ?? window?.IsActive == true;
        string? selected = shell?.SelectedConversationId;
        if (shell is { NotificationsEnabled: true } workspace && notifications is not null && result.Received.Count > 0)
        {
            bool sound = workspace.NotificationSoundEnabled;
            if (pinLocked)
            {
                // A locked screen never shows who wrote or how many messages arrived.
                if (result.Received.Any(chat => chat.Count > 0 && !chat.IsMuted))
                    notifications.ShowMessage("", null, 0, sound, () => OpenFromNotification(owner, null));
            }
            else
            {
                foreach (var chat in result.Received)
                {
                    if (chat.Count <= 0 || chat.IsMuted) continue;
                    if (focused && workspace.CurrentRoute == AppRoute.Messages && selected == chat.ChatId) continue;
                    string chatId = chat.ChatId;
                    notifications.ShowMessage(chatId, workspace.ConversationDisplayName(chatId), chat.Count, sound,
                        () => OpenFromNotification(owner, chatId));
                    sound = false;
                }
            }
        }
        BeginWorkspace(async _ =>
        {
            if (shell is not null) await shell.RefreshLocalWorkspaceAsync();
        }, markActivity: false);
    }

    internal void OpenFromNotification(AccountLifecycle owner, string? chatId)
    {
        if (stopped || stopping || locking is not null || !ReferenceEquals(lifecycle, owner)) return;
        if (shell is null)
        {
            pendingChatAfterUnlock = chatId;
            return;
        }
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Show();
            window.Activate();
        }
        if (pinLocked)
        {
            if (chatId is not null) pendingChatAfterUnlock = chatId;
            return;
        }
        if (chatId is null) return;
        try { shell.SelectConversation(chatId); }
        catch (ArgumentException) { }
    }

    // Android notifications can arrive before the activity has finished opening a workspace.
    public void OpenPendingChat(string? chatId)
    {
        if (chatId is null) return;
        if (shell is not null && !pinLocked)
        {
            try { shell.SelectConversation(chatId); }
            catch (ArgumentException) { }
        }
        else pendingChatAfterUnlock = chatId;
    }

    public bool TryNavigateBack()
    {
        if (stopped || stopping || locking is not null) return true;
        if (Content is PinLockView) return false;
        if (clearPrompt is not null) { clearPrompt(); return true; }
        if (operation is not null)
        {
            if (activeVoiceRecording is not null || activeVoiceReview is not null)
            {
                StopVoiceForNavigation();
                return true;
            }
            if (voiceSessionActive || attachmentPreviewActive) operationCancellation?.Cancel();
            else _ = LockAsync();
            return true;
        }
        if (shell is not null)
        {
            if (pinLocked) return false;
            if (!ReferenceEquals(Content, shell)) { ReturnToWorkspace(); return true; }
            return shell.TryBack();
        }
        if (Content is LoginView or LockView or PinLockView) return false;
        _ = LockAsync();
        return true;
    }

    private void UpdateServiceAccess() => shell?.SetServiceAccess(lifecycle is not null,
        lifecycle?.SessionExpiresAtUnixSeconds > DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    private void RequestSignIn()
    {
        if (lifecycle is null || shell is null) return;
        Begin(async ct =>
        {
            await lifecycle.ConnectAsync(explicitSignIn: true, ct: ct);
            ct.ThrowIfCancellationRequested();
            UpdateServiceAccess();
            ShowShellContent();
            StartInboxSync();
        });
    }

    private void RequestSignOut()
    {
        if (stopped || operation is not null || locking is not null || vault is null) return;
        suppressAutoOpen = true;
        Begin(async ct =>
        {
            bool revoked = false;
            if (lifecycle is not null)
            {
                try { revoked = await lifecycle.SignOutAsync(ct); }
                catch (HttpRequestException) { }
            }
            else vault.SetStaySignedIn(false);
            ct.ThrowIfCancellationRequested();
            bool saved = await DisposeWorkspaceAsync();
            ct.ThrowIfCancellationRequested();
            string? clearFailure = null;
            try { Store().DisableDeviceUnlock(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                clearFailure = "Quick unlock could not be cleared.";
            }
            string message = !saved ? "Signed out locally. A pending local change could not be saved." :
                clearFailure ?? (revoked ? "Signed out." : "Signed out locally. Server revocation could not be confirmed.");
            ShowEntry(message, allowAutoOpen: false);
        });
    }

    private async Task ReturnToEntryAsync(string message)
    {
        ClearLinkPage();
        Content = Page("Locking", "", Progress());
        try
        {
            bool saved = await DisposeWorkspaceAsync();
            ShowEntry(saved ? message : "Locked. A pending local change could not be saved.");
        }
        catch (Exception) { Environment.Exit(1); }
    }

    public Task LockAsync(string? message = null)
    {
        if (message is not null) fullLockMessage = message;
        ClearPendingDocumentSelection();
        notifications?.ClearAll();
        suppressAutoOpen = true;
        if (locking is not null) return locking;
        if (stopped) return Task.CompletedTask;
        idleTimer.Stop();
        fence.AdvanceGeneration();
        pinLocked = false;
        pinLockView = null;
        pendingChatAfterUnlock = null;
        Content = Page("Locking", "", Progress());
        clearPrompt?.Invoke();
        ClearLinkPage();
        operationCancellation?.Cancel();
        locking = FinishLockAsync(operation);
        return locking;
    }

    private async Task FinishLockAsync(Task? pending)
    {
        await Task.Yield();
        try
        {
            if (pending is not null) await pending;
            if (sessionExpiry is not null) await sessionExpiry;
            sessionExpiry = null;
            bool saved = await DisposeWorkspaceAsync();
            string? message;
            if (voiceDraftSaveFailed) message = "Locked. The voice draft could not be saved.";
            else if (!saved) message = "Locked. A pending local change could not be saved.";
            else message = fullLockMessage;
            fullLockMessage = null;
            voiceDraftSaveFailed = false;
            ShowEntry(message, allowAutoOpen: false);
        }
        catch (Exception)
        {
            // No account view may survive an uncertain cleanup. Do not create a crash dump containing keys.
            Environment.Exit(1);
        }
        finally { locking = null; }
    }

    public async Task StopAsync()
    {
        if (stopped || stopping) return;
        stopping = true;
        await LockAsync();
        stopped = true;
        idleTimer.Stop();
        Content = null;
    }

    private async Task<bool> DisposeWorkspaceAsync()
    {
        notifications?.ClearAll();
        pinLocked = false;
        pinLockView = null;
        pendingChatAfterUnlock = null;
        lockMode = AppLockMode.Normal;
        if (sessionExpiry is not null) await sessionExpiry;
        sessionExpiry = null;
        var closingSyncCancellation = inboxSyncCancellation;
        var closingSyncTask = inboxSyncTask;
        closingSyncCancellation?.Cancel();
        var closingShell = shell;
        var closingLifecycle = lifecycle;
        var closingVault = vault;
        shell = null;
        lifecycle = null;
        vault = null;
        backgroundDelivery?.UpdateBackgroundDelivery(false, false, false);
        bool saved = true;
        try
        {
            if (closingShell is not null)
            {
                closingShell.LockRequested -= RequestLock;
                closingShell.SignOutRequested -= RequestSignOut;
                closingShell.SignInRequested -= RequestSignIn;
                closingShell.LinkDeviceRequested -= ShowApproveDeviceLink;
                closingShell.JoinOwnerGroupRequested -= ShowJoinOwnerGroup;
                closingShell.RepairOwnerGroupRequested -= RequestRepairOwnerGroup;
                closingShell.RevokeDeviceRequested -= ShowRevokeDevice;
                closingShell.ConnectContactRequested -= ShowConnectContact;
                closingShell.SetupContactRequested -= ShowContactSetup;
                closingShell.SendTextRequested -= RequestSendText;
                closingShell.ForwardTextRequested -= RequestForwardText;
                closingShell.ForwardAttachmentRequested -= RequestForwardAttachment;
                closingShell.AttachmentFilesSelected -= RequestAttachmentFiles;
                closingShell.AttachmentClipboardImageSelected -= RequestClipboardImage;
                closingShell.AttachmentPickerRequested -= RequestAndroidAttachmentPicker;
                closingShell.AndroidClipboardRequested -= RequestAndroidClipboardFiles;
                closingShell.AttachmentExportPickerRequested -= RequestAndroidExportPicker;
                closingShell.VoiceNoteRequested -= RequestVoiceNote;
                closingShell.VoiceComposerStopRequested -= StopVoiceForNavigation;
                closingShell.VoiceDraftReviewRequested -= RequestVoiceDraftReview;
                closingShell.StickerLibraryRequested -= RequestStickerLibrary;
                closingShell.StickerDraftReviewRequested -= RequestStickerDraftReview;
                closingShell.TextAttachmentReviewRequested -= RequestTextAttachmentReview;
                closingShell.PastedTextRequested -= RequestPastedText;
                closingShell.PastedTextInsertRequested -= InsertPastedText;
                closingShell.TextDraftPreviewRequested -= RequestTextDraftPreview;
                closingShell.AttachmentSendRequested -= RequestAttachmentSend;
                closingShell.AttachmentRemoveRequested -= RequestAttachmentRemove;
                closingShell.AttachmentCaptionRequested -= RequestAttachmentCaption;
                closingShell.AttachmentTransferCancelRequested -= CancelAttachmentTransfer;
                closingShell.AttachmentPreviewRequested -= RequestAttachmentPreview;
                closingShell.ImageDraftReviewRequested -= RequestImageDraftReview;
                closingShell.AttachmentExportRequested -= RequestAttachmentExport;
                closingShell.SendEditRequested -= RequestMessageEdit;
                closingShell.WithdrawRequested -= RequestMessageWithdrawal;
                closingShell.CancelPendingSendRequested -= RequestCancelPendingSend;
                closingShell.RetryPendingSendRequested -= RequestRetryPendingSend;
                closingShell.SendReactionRequested -= RequestSendReaction;
                closingShell.RefreshMessagesRequested -= RequestRefreshMessages;
                closingShell.BlockContactRequested -= ShowBlockContact;
                closingShell.LockModeRequested -= RequestLockMode;
                closingShell.ChangePinRequested -= RequestChangePin;
                closingShell.NotificationSettingsChanged -= UpdateBackgroundDeliveryState;
                closingShell.RequestNotificationPermission = null;
                closingShell.OpenNotificationSettings = null;
                saved = await closingShell.CloseLocalWorkspaceAsync();
            }
        }
        finally
        {
            if (closingSyncTask is not null)
            {
                try { await closingSyncTask; }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Trace.TraceWarning($"Inbox sync stopped with {ex.GetType().Name}."); }
            }
            if (closingLifecycle is not null) await closingLifecycle.DisposeAsync();
            else closingVault?.Dispose();
        }
        return saved;
    }

    private Task<byte[]> RequestSecretAsync(string purpose, CancellationToken ct) =>
        PromptAsync(purpose == "vault" ? "Unlock" : "Confirm account access",
            purpose == "vault" ? "Enter your saved unlock key." : "Enter your saved administrator key.", null, ParseSecret, ct);

    private Task<byte[]> ConfirmSecretAsync(string purpose, ReadOnlyMemory<byte> secret, CancellationToken ct) =>
        PromptAsync(purpose == "vault" ? "Save your unlock key" : "Save your administrator key",
            purpose == "vault"
                ? "Write this down or store it on another trusted device. Do not photograph it or save it here. Losing this key can make your local chats unrecoverable."
                : "Write this down or store it on another trusted device, separately from your unlock key. Do not photograph it or save it here.",
            UnlockSecretText.Format(secret.Span), text =>
            {
                byte[]? parsed = ParseSecret(text);
                if (parsed is null) return null;
                if (CryptographicOperations.FixedTimeEquals(parsed, secret.Span)) return parsed;
                CryptographicOperations.ZeroMemory(parsed);
                return null;
            }, ct);

    private async Task<bool> ConfirmRecoveryAsync(string record, CancellationToken ct)
    {
#if DEBUG
        if (debugHooks?.AutoConfirmRecovery == true) return true;
#endif
        await PromptAsync("Save your recovery key",
            "Keep this separate from your other keys. It restores your account, not lost local chats.",
            record, text => SameRecord(text, record) ? "confirmed" : null, ct);
        return true;
    }

    private static byte[]? ParseSecret(string text) =>
        UnlockSecretText.TryParse(text.AsSpan(), out byte[] secret) ? secret : null;

    private static bool SameRecord(string entered, string expected)
    {
        int i = 0, j = 0;
        while (true)
        {
            while (i < entered.Length && entered[i] is '-' or ' ' or '\r' or '\n') i++;
            while (j < expected.Length && expected[j] is '-' or ' ' or '\r' or '\n') j++;
            if (i == entered.Length || j == expected.Length) return i == entered.Length && j == expected.Length;
            if (char.ToUpperInvariant(entered[i++]) != char.ToUpperInvariant(expected[j++])) return false;
        }
    }

    private Task<T> PromptAsync<T>(string title, string description, string? record,
        Func<string, T?> parse, CancellationToken ct) where T : class =>
        Dispatcher.UIThread.InvokeAsync(() => ShowPromptAsync(title, description, record, parse, ct));

    private async Task<T> ShowPromptAsync<T>(string title, string description, string? record,
        Func<string, T?> parse, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        if (stopped || stopping || locking is not null || clearPrompt is not null)
            throw new OperationCanceledException();

        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new TextBox
        {
            PasswordChar = '●', IsUndoEnabled = false, MaxLength = 1024,
            PlaceholderText = "Enter your key", IsVisible = record is null
        };
        input.Classes.Add("login");
        TextInputOptions.SetIsSensitive(input, true);
        TextInputOptions.SetShowSuggestions(input, false);
        TextInputOptions.SetAutoCapitalization(input, false);
        input.CopyingToClipboard += (_, e) => e.Handled = true;
        input.CuttingToClipboard += (_, e) => e.Handled = true;
        input.PastingFromClipboard += (_, e) => e.Handled = true;
        AutomationProperties.SetName(input, "Enter your key");
        var shown = Note(record ?? "");
        shown.Foreground = Palette.Primary;
        shown.FontFamily = new FontFamily("monospace");
        shown.FontSize = 15;
        shown.IsVisible = record is not null;
        var error = ErrorNote();
        var proceed = Primary(record is null ? "Continue" : "I’ve saved it");
        var cancel = Link("Cancel");
        bool confirming = record is null;
        var panel = Page(title, description, shown, input, error, proceed, cancel);

        void Clear()
        {
            shown.Text = "";
            input.Text = "";
            panel.IsVisible = false;
        }

        void Cancel()
        {
            Clear();
            result.TrySetCanceled(ct.IsCancellationRequested ? ct : new CancellationToken(true));
        }

        clearPrompt = Cancel;
        proceed.Click += (_, _) =>
        {
            if (ct.IsCancellationRequested) { Cancel(); return; }
            if (!confirming)
            {
                confirming = true;
                shown.Text = "";
                shown.IsVisible = false;
                input.IsVisible = true;
                proceed.Content = "Confirm";
                input.PlaceholderText = "Re-enter your key";
                error.Text = "";
                input.Focus();
                return;
            }
            T? value = parse(input.Text ?? "");
            input.Text = "";
            if (value is null)
            {
                error.Text = record is null ? "Check your key and try again." : "That key doesn’t match. Try again.";
                input.Focus();
                return;
            }
            if (!result.TrySetResult(value) && value is byte[] bytes)
                CryptographicOperations.ZeroMemory(bytes);
        };
        cancel.Click += (_, _) => Cancel();
        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && confirming) { proceed.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); e.Handled = true; }
            else if (e.Key == Key.Escape) { Cancel(); e.Handled = true; }
        };

        using var registration = ct.Register(() => Dispatcher.UIThread.Post(Cancel));
        Content = panel;
        if (confirming) input.Focus();
        try { return await result.Task; }
        finally
        {
            Clear();
            clearPrompt = null;
            if (ReferenceEquals(Content, panel)) Content = Page("Please wait", "", Progress(), LinkCancel());
        }
    }

    internal static Control Page(string title, string detail, params Control[] controls)
    {
        var heading = Note(title);
        heading.FontSize = 26;
        heading.LineHeight = 32;
        heading.FontWeight = FontWeight.SemiBold;
        heading.Foreground = Palette.Primary;
        var stack = new StackPanel
        {
            MaxWidth = 400, Spacing = 14, Margin = new Thickness(24, 32),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new WolfMark { Width = 44, Height = 44, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 6) },
                heading
            }
        };
        if (!string.IsNullOrWhiteSpace(detail)) stack.Children.Add(Note(detail));
        foreach (var control in controls) stack.Children.Add(control);
        return new ScrollViewer
        {
            Content = stack,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
    }

    private static ProgressBar Progress() => new()
    {
        IsIndeterminate = true, Height = 3, Margin = new Thickness(0, 6)
    };

    private Button LinkCancel()
    {
        var cancel = Link("Cancel");
        cancel.Click += (_, _) => _ = LockAsync();
        return cancel;
    }

    private static TextBlock Note(string text) => new()
    {
        Text = text, FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap,
        Foreground = Palette.Secondary
    };

    private static TextBlock ErrorNote()
    {
        var error = Note("");
        error.Foreground = Palette.WarningText;
        error.IsVisible = false;
        error.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty)
                error.IsVisible = !string.IsNullOrWhiteSpace(error.Text);
        };
        return error;
    }

    private static CheckBox ConfirmCheck(string text)
    {
        var label = Note(text);
        label.Foreground = Palette.Primary;
        var check = new CheckBox
        {
            Content = label, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 44
        };
        AutomationProperties.SetName(check, text);
        return check;
    }

    private static Button Primary(string text)
    {
        var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Stretch };
        button.Classes.Add("primary");
        return button;
    }

    private static Button Link(string text)
    {
        var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Center, MinHeight = 44 };
        button.Classes.Add("link");
        return button;
    }
}
