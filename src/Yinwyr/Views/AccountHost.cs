using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Calls;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Sync;
using Yinwyr.Core.Transport;

namespace Yinwyr.Views;

// Platform clipboard hook for high-risk secrets. Implementations mark copied text
// as sensitive where the OS supports it and remove only the entry they placed.
public interface ISensitiveClipboard
{
    Task SetSensitiveTextAsync(string text);
    Task ClearIfCurrentAsync();
}

// All account transitions run on the UI dispatcher. Lock detaches sensitive views
// before cancelling any ceremony, then waits for its owner and durable writers.
public sealed partial class AccountHost : UserControl
{
    private readonly string directory;
    private readonly LoginView login;
    private readonly Func<string, IVaultKeyProtector?> hardware;
    private readonly Uri? origin;
    private readonly bool platformReady;
    private readonly IVoiceNoteAudio? voiceAudio;
    private readonly Func<IReadOnlyList<Uri>>? readAndroidClipboardUris;
    private readonly INotificationPresenter? notifications;
    private readonly ISensitiveClipboard? sensitiveClipboard;
    private readonly Func<CancellationToken, Task>? erasePlatformArtifacts;
    private readonly Func<(bool KeepInTrayOnClose, bool StartWithWindows)>? readDesktopBehavior;
    private readonly Action<bool, bool>? saveDesktopBehavior;
    private readonly IBackgroundDelivery? backgroundDelivery;
    private readonly Func<IVaultKeyProtector?>? deviceKeyProtector;
    private readonly Func<IVaultKeyProtector?>? antiClusterKeyProtector;
    private readonly Func<bool>? isForeground;
    private readonly Func<bool, bool>? applyScreenProtection;
    private readonly Func<string, AttachmentKind, byte[], CancellationToken, Func<bool>?, AttachmentExportGate?, Task<string?>>? androidGallerySave;
    private readonly string? attachmentOpenDirectory;
    private readonly Func<string, string, string, bool>? openAttachmentFile;
    private readonly Action<string>? revokeAttachmentOpen;
    private readonly Func<string, CancellationToken, Task<DeviceVerificationResult>>? verifyDevice;
    private readonly IMediaLibrary? mediaLibrary;
    private readonly IVideoPlaybackHost? videoPlaybackHost;
    private readonly Func<CancellationToken, Task<string?>>? scanQrCamera;
    private IVaultKeyProtector? deviceProtectorInstance;
    private IVaultKeyProtector? antiClusterProtectorInstance;
    private AppLockMode lockMode = AppLockMode.Normal;
    private PinLockView? pinLockView;
    private bool pinLocked;
    private bool suppressAutoOpen;
    private Task<bool>? autoUnlockCheck;
    private bool welcomeChecked;
    private int entryProbeVersion;
    private string? entrySignInActionLabel;
    private Task<(bool Store, bool Administrator)>? entryQualification;
    private string? pendingChatAfterUnlock;
    private string? fullLockMessage;
    private VoiceRecordingGesture? activeVoiceGesture;
    private bool attachmentPreviewActive;
    private bool refreshAfterPreview;
    private bool exportingAttachments;
    private readonly LockGenerationFence fence = new();
    private readonly DispatcherTimer idleTimer;
    private long lastInput = Environment.TickCount64;
    private CancellationTokenSource? operationCancellation;
    private Task? operation;
    private Task? locking;
    private Task? sessionExpiry;
    // Owns every background sync schedule and retry for the open account. It starts with the workspace and stops with it.
    private AccountSyncCoordinator? sync;
    private LockedWakeHandle? lockedWake;
    // The last draft revision sent per chat, so a second tap on Send before the composer clears does not queue twice.
    private readonly Dictionary<string, long> sentDrafts = new(StringComparer.Ordinal);
    private Task lastTextWrite = Task.CompletedTask;
    private Action? clearPrompt;
    private EncryptedVault? vault;
    private AccountLifecycle? lifecycle;
    private AppShellView? shell;
    private bool stopped;
    private bool stopping;
    private bool platformReducedMotion;
    private sealed class EntryException(string message) : Exception(message);
#if DEBUG
    public sealed class DebugHooks
    {
        public Func<HttpMessageHandler>? CreateWireHandler { get; init; }
        public Func<HttpFreshnessWitness?>? CreateWitness { get; init; }
        public Func<string, IVaultKeyProtector?>? OverrideProtector { get; init; }
        public Func<IVaultKeyProtector?>? OverrideDeviceProtector { get; init; }
        public Func<string, string>? OverrideDirectory { get; init; }
        public bool AllowImportedTestVault { get; init; }
        public bool AutoConfirmRecovery { get; init; }
        public Action<AccountHost>? OnEntryShown { get; init; }
        public Action<AppShellView, AccountLifecycle?, EncryptedVault>? OnWorkspaceOpened { get; init; }
    }

    public void DebugSetHooks(DebugHooks hooks) => this.debugHooks = hooks;

    private DebugHooks? debugHooks;
#endif

    public AccountHost(LoginView login, string directory, Uri? origin,
        Func<string, IVaultKeyProtector?> hardware, bool platformReady,
        IVoiceNoteAudio? voiceAudio = null, Func<IReadOnlyList<Uri>>? readAndroidClipboardUris = null,
        INotificationPresenter? notifications = null, IBackgroundDelivery? backgroundDelivery = null,
        Func<IVaultKeyProtector?>? deviceKeyProtector = null, Func<bool>? isForeground = null,
        IMediaPlaybackHost? mediaPlaybackHost = null,
        Func<AccountLifecycle, DirectCallSession, ICallMedia>? callMediaFactory = null,
        Func<bool, bool>? applyScreenProtection = null,
        Func<string, AttachmentKind, byte[], CancellationToken, Func<bool>?, AttachmentExportGate?, Task<string?>>? androidGallerySave = null,
        Func<string, CancellationToken, Task<DeviceVerificationResult>>? verifyDevice = null,
        IMediaLibrary? mediaLibrary = null,
        IVideoPlaybackHost? videoPlaybackHost = null,
        bool videoCallsSupported = false,
        ISensitiveClipboard? sensitiveClipboard = null,
        Func<CancellationToken, Task>? erasePlatformArtifacts = null,
        Func<CancellationToken, Task<string?>>? scanQrCamera = null,
        Func<(bool KeepInTrayOnClose, bool StartWithWindows)>? readDesktopBehavior = null,
        Action<bool, bool>? saveDesktopBehavior = null,
        string? attachmentOpenDirectory = null,
        Func<string, string, string, bool>? openAttachmentFile = null,
        Action<string>? revokeAttachmentOpen = null,
        Func<IVaultKeyProtector?>? antiClusterKeyProtector = null
#if DEBUG
        , DebugHooks? debugHooks = null
#endif
        )
    {
        this.login = login;
        this.directory = directory;
        this.origin = origin;
        this.hardware = hardware;
        this.platformReady = platformReady;
        this.voiceAudio = voiceAudio;
        this.readAndroidClipboardUris = readAndroidClipboardUris;
        this.notifications = notifications;
        this.sensitiveClipboard = sensitiveClipboard;
        this.erasePlatformArtifacts = erasePlatformArtifacts;
        this.readDesktopBehavior = readDesktopBehavior;
        this.saveDesktopBehavior = saveDesktopBehavior;
        this.backgroundDelivery = backgroundDelivery;
        this.deviceKeyProtector = deviceKeyProtector;
        this.antiClusterKeyProtector = antiClusterKeyProtector;
        this.isForeground = isForeground;
        this.applyScreenProtection = applyScreenProtection;
        this.androidGallerySave = androidGallerySave;
        this.attachmentOpenDirectory = attachmentOpenDirectory;
        this.openAttachmentFile = openAttachmentFile;
        this.revokeAttachmentOpen = revokeAttachmentOpen;
        ScheduleAttachmentOpenCleanup();
        this.verifyDevice = verifyDevice;
        this.mediaLibrary = mediaLibrary;
        this.videoPlaybackHost = videoPlaybackHost;
        this.videoCallsSupported = videoCallsSupported;
        this.mediaPlaybackHost = mediaPlaybackHost;
        this.callMediaFactory = callMediaFactory;
        this.scanQrCamera = scanQrCamera;
#if DEBUG
        this.debugHooks = debugHooks;
#endif

        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        login.SignInRequested += (username, password) => Begin(ct => SignInAsync(username, password, ct));
        login.ResetPasswordRequested += ShowPasswordReset;
        login.CreateRequested += () => ShowEnrollment();
        login.LinkRequested += ShowNewDeviceLink;
        login.RecoveryRequested += ShowRecovery;
        login.RetryStorageRequested += () => ShowEntry();
        login.EraseDeviceRequested += ShowLockedEraseConfirmation;
        login.LinkAgainRequested += ShowNewDeviceLink;
        AddHandler(InputElement.KeyDownEvent, (_, _) => Touch(), RoutingStrategies.Tunnel, true);
        AddHandler(InputElement.PointerPressedEvent, (_, _) => Touch(), RoutingStrategies.Tunnel, true);
        AddHandler(InputElement.PointerWheelChangedEvent, (_, _) => Touch(), RoutingStrategies.Tunnel, true);
        // Any page that replaces the workspace (lock gate, prompts, entry) is a
        // private surface; return to the workspace restores platform content.
        PropertyChanged += (_, e) =>
        {
            if (e.Property == ContentControl.ContentProperty) ApplyPrivacySurfaces();
        };
        idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        idleTimer.Tick += (_, _) =>
        {
            if (shell is not null)
            {
                UpdateServiceAccess();
                if (operation is null && locking is null && sessionExpiry is not { IsCompleted: false } && lifecycle is { } owner &&
                    owner.SessionApproachingExpiry)
                {
                    if (owner.SessionExpiresAtUnixSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                        sessionExpiry = ExpireSessionAsync(owner);
                    else if (activeCall is not null || callBusy)
                        sessionExpiry = RenewSessionAsync(owner);
                }
            }
            if (!pinLocked && vault is not null && shell is not null &&
                Environment.TickCount64 - lastInput >= TimeSpan.FromMinutes(2).TotalMilliseconds &&
                lockMode != AppLockMode.Normal)
                RequestLock();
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

    private IVaultKeyProtector? AntiClusterProtector()
    {
        if (antiClusterProtectorInstance is not null) return antiClusterProtectorInstance;
        var candidate = antiClusterKeyProtector?.Invoke();
        if (candidate is not null && candidate.ProbeQualification().CanProtectDeviceLocalKeys)
            antiClusterProtectorInstance = candidate;
        return antiClusterProtectorInstance;
    }

    private IVaultKeyProtector Protector(string purpose) =>
#if DEBUG
        debugHooks?.OverrideProtector?.Invoke(purpose) ??
#endif
        new PassphraseVaultKeyProtector(
            ct => RequestPassphraseAsync(purpose, ct),
            ConfirmNewPassphraseAsync,
            hardwareProtector: AntiClusterProtector());

    private IVaultKeyProtector? DeviceProtector()
    {
#if DEBUG
        if (debugHooks?.OverrideDeviceProtector is { } overrideDevice) return overrideDevice();
#endif
        deviceProtectorInstance ??= deviceKeyProtector?.Invoke();
        return deviceProtectorInstance;
    }

    private IVaultKeyProtector AdminProtector()
    {
#if DEBUG
        if (debugHooks?.OverrideProtector?.Invoke("administrator") is { } overridden)
            return verifyDevice is null ? overridden : new VerifiedAdministratorProtector(overridden, VerifyAdministratorAsync);
#endif
        if (lockMode == AppLockMode.RequireUnlockKey)
            return Protector("administrator");
        if (DeviceProtector() is not { } device) return Protector("administrator");
        return new VerifiedAdministratorProtector(device, VerifyAdministratorAsync);
    }

    private async Task VerifyAdministratorAsync(CancellationToken ct)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            long generation = fence.CurrentGeneration;
            if (pinLocked || platformContentHidden || stopped || stopping || locking is not null)
                throw new OperationCanceledException();
            bool confirmed = await ConfirmDevicePresenceAsync("Confirm this device or account change.", ct);
            ct.ThrowIfCancellationRequested();
            if (!confirmed || !fence.IsStillValid(generation) || pinLocked || platformContentHidden ||
                stopped || stopping || locking is not null)
                throw new OperationCanceledException();
        });
    }

    private ProtectedVault Store()
    {
        var protector = Protector("vault");
        var deviceProtector = DeviceProtector();
        string path = directory;
#if DEBUG
        if (debugHooks?.OverrideDirectory?.Invoke(directory) is { } overriddenDir) path = overriddenDir;
        if (debugHooks is { AllowImportedTestVault: true })
            return ProtectedVault.ForImportedLocalTest(path, protector, deviceProtector);
#endif
        return new ProtectedVault(path, protector, deviceProtector);
    }

    private bool CanSignInLocal() => platformReady && AccountAvailability.CanSignIn && origin is not null && Store().CanOpenExisting;
    private bool CanEnrollByPolicy()
    {
        if (!platformReady || !AccountAvailability.CanCreateAccount || origin is null) return false;
#if DEBUG
        return AccountServiceConfiguration.HasWitnessConfiguration || debugHooks?.CreateWitness is not null;
#else
        return AccountServiceConfiguration.HasWitnessConfiguration;
#endif
    }

    private bool CanEnroll() => CanEnrollByPolicy() && Store().IsProtectionQualified &&
        AdminProtector().ProbeQualification().CanProtectPrivateKeys;

    private void ShowEntry(string? message = null, bool allowAutoOpen = true)
    {
        if (stopped || stopping) return;
        int version = ++entryProbeVersion;
        idleTimer.Stop();
        UiTheme.Apply(UiTheme.Obsidian);
        pinLocked = false;
        pinLockView = null;
        var store = Store();
        login.SetAvailability(true, false, false, "Checking device protection...");
        Content = login;
        ApplyPrivacySurfaces();
        _ = InspectEntryAsync(store, version, message, allowAutoOpen);
    }

    private async Task InspectEntryAsync(ProtectedVault store, int version, string? message, bool allowAutoOpen)
    {
#if YINWYR_PERFORMANCE_TRACE
        long started = PerformanceTrace.Timestamp();
#endif
        VaultPresence presence;
        bool signedOut;
        try
        {
            (presence, signedOut) = await Task.Run(() =>
            {
                var presence = store.Presence;
                return (presence, presence == VaultPresence.Present && store.IsSignedOut);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"Could not inspect local storage ({ex.GetType().Name}).");
            presence = VaultPresence.Unavailable;
            signedOut = false;
        }
#if YINWYR_PERFORMANCE_TRACE
        PerformanceTrace.Record("entry-storage-check-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()));
#endif
        if (stopped || stopping || locking is not null || version != entryProbeVersion || !ReferenceEquals(Content, login)) return;
        bool localPresent = presence is VaultPresence.Present or VaultPresence.Interrupted;
        bool canRetryStorage = platformReady && presence == VaultPresence.Unavailable;
        if (presence != VaultPresence.Absent)
        {
            if (!deviceRemoved && !signedOut && allowAutoOpen && !suppressAutoOpen && presence == VaultPresence.Present &&
                platformReady && AccountAvailability.CanSignIn)
            {
                _ = CheckAutoUnlockAsync(store, entryProbeVersion);
#if DEBUG
                debugHooks?.OnEntryShown?.Invoke(this);
#endif
                return;
            }
            login.SetAvailability(true, false, false, "Checking device protection...", hasLocalVault: localPresent,
                canRetryStorage: canRetryStorage, showRelink: deviceRemoved, signInActionLabel: entrySignInActionLabel);
            _ = CheckLocalEntryAsync(store, presence, signedOut, deviceRemoved, message, entryProbeVersion);
            return;
        }
        ShowGuestEntry(message);
    }

    private async Task CheckLocalEntryAsync(ProtectedVault store, VaultPresence presence, bool signedOut,
        bool removed, string? message, int version)
    {
        bool signInAllowed = platformReady && AccountAvailability.CanSignIn && origin is not null;
        bool linkAllowed = removed && CanLinkByPolicy();
        bool canSignIn = false, canLink = false, showName = false;
        string? handle = null;
        string? actionLabel = entrySignInActionLabel;
        try
        {
            var activeVault = vault;
            (canSignIn, canLink, showName, handle, actionLabel) = await Task.Run(() =>
            {
                bool name = !removed && TryReadShowAccountNameOnLockScreen();
                string? pendingLabel = actionLabel;
                if (pendingLabel is null && !removed && activeVault is not null)
                {
                    if (!activeVault.HasAccount() && activeVault.HasPendingDeviceLink())
                        pendingLabel = "Finish linking";
                    else if (activeVault.HasAccount() && activeVault.LoadEnrollment() is { IsConfirmed: false })
                        pendingLabel = FinishLabelForPendingEnrollment(activeVault);
                }
                return ( !removed && presence == VaultPresence.Present && signInAllowed && store.CanOpenExisting,
                    linkAllowed && store.IsProtectionQualified, name, name ? TryReadOptionalLockScreenHandle() : null, pendingLabel);
            });
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or InvalidOperationException or
            Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"Could not check local access ({ex.GetType().Name}).");
        }
        if (stopped || stopping || locking is not null || version != entryProbeVersion || !ReferenceEquals(Content, login)) return;
        entrySignInActionLabel = null;
        string notice = message ?? (removed ? "This device was removed from your account."
            : signedOut ? canSignIn ? "" : "This device couldn't be unlocked right now. Your saved data has not been erased or replaced."
            : presence == VaultPresence.Interrupted ? "Your saved data is incomplete. Keep the existing files intact."
            : presence == VaultPresence.Unavailable ? "Can't access your saved data. Check storage access."
            : canSignIn ? (actionLabel is null ? "Enter your password to unlock this device." : "Enter your password to finish setting up this device.")
            : "Couldn't unlock your saved data.");
        login.SetAvailability(true, canSignIn, false, notice, canLink: canLink, hasLocalVault: presence != VaultPresence.Unavailable,
            canRetryStorage: platformReady && presence == VaultPresence.Unavailable, showAccountName: showName,
            accountHandle: handle, showRelink: removed, signInActionLabel: actionLabel);
#if DEBUG
        debugHooks?.OnEntryShown?.Invoke(this);
#endif
    }

    private async Task CheckAutoUnlockAsync(ProtectedVault store, int version)
    {
        var check = autoUnlockCheck ??= Task.Run(() => store.CanUseDeviceUnlock);
        bool available;
        try { available = await check; }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Could not check device unlock ({ex.GetType().Name}).");
            available = false;
        }
        finally { if (ReferenceEquals(autoUnlockCheck, check)) autoUnlockCheck = null; }
        if (stopped || stopping || operation is not null || locking is not null ||
            version != entryProbeVersion || !ReferenceEquals(Content, login)) return;
        if (!available || suppressAutoOpen)
        {
            ShowEntry(allowAutoOpen: false);
            return;
        }
        Begin(TryAutoOpenAsync, showWaitPage: false);
    }

    public Task ShowWelcomeOnceAsync(string root, bool reducedMotion)
    {
        platformReducedMotion = reducedMotion;
        shell?.SetPlatformMotionPreference(reducedMotion);
        if (welcomeChecked || !ReferenceEquals(Content, login)) return Task.CompletedTask;
        welcomeChecked = true;
        return PlayWelcomeAsync(root);
    }

    private async Task PlayWelcomeAsync(string root)
    {
        bool firstLaunch = await Task.Run(() =>
        {
            string path = Path.Combine(root, "welcome.shown");
            if (File.Exists(path)) return false;
            try
            {
                Directory.CreateDirectory(root);
                using var marker = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"Could not record the welcome screen ({ex.GetType().Name}).");
                return false;
            }
        });
        if (!stopped && !stopping && ReferenceEquals(Content, login))
            login.PlayReveal(platformReducedMotion, firstLaunch);
    }

    private void ShowGuestEntry(string? message = null)
    {
        if (stopped || stopping) return;
        int version = ++entryProbeVersion;
        idleTimer.Stop();
        UiTheme.Apply(UiTheme.Obsidian);
        pinLocked = false;
        pinLockView = null;
        lockMode = AppLockMode.Normal;
        bool enroll = CanEnrollByPolicy(), link = CanLinkByPolicy();
        if (!enroll && !link)
        {
            ApplyGuestAvailability(message, false, false);
            return;
        }
        login.SetAvailability(false, false, false, "Checking device protection...");
        Content = login;
        ApplyPrivacySurfaces();
        _ = CheckGuestAvailabilityAsync(version, message, enroll, link);
    }

    private async Task CheckGuestAvailabilityAsync(int version, string? message, bool enroll, bool link)
    {
        var check = entryQualification;
        (bool Store, bool Administrator) result;
        try
        {
            if (check is null)
            {
                var device = DeviceProtector();
                var vaultProtector = Protector("vault");
                var administrator = enroll ? AdminProtector() : null;
                check = Task.Run(() =>
                {
                    var deviceReport = device?.ProbeQualification();
                    var vaultReport = deviceReport?.CanProtectDeviceLocalKeys == true
                        ? null : vaultProtector.ProbeQualification();
                    var adminReport = administrator is null ? null
                        : ReferenceEquals(administrator, device) ? deviceReport
                        : ReferenceEquals(administrator, vaultProtector) ? vaultReport ?? vaultProtector.ProbeQualification()
                        : administrator.ProbeQualification();
                    return (deviceReport?.CanProtectDeviceLocalKeys == true || vaultReport?.CanProtectKeys == true,
                        adminReport?.CanProtectPrivateKeys == true);
                });
                entryQualification = check;
            }
            result = await check;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Could not check device protection ({ex.GetType().Name}).");
            result = (false, false);
        }
        finally { if (ReferenceEquals(entryQualification, check)) entryQualification = null; }
        if (stopped || stopping || locking is not null || version != entryProbeVersion || !ReferenceEquals(Content, login)) return;
        ApplyGuestAvailability(message, enroll && CanEnrollByPolicy() && result.Store && result.Administrator,
            link && CanLinkByPolicy() && result.Store);
    }

    private void ApplyGuestAvailability(string? message, bool canEnroll, bool canLink)
    {
        bool canRecover = AccountAvailability.CanRecoverAccount && canEnroll;
        login.SetAvailability(false, false, canEnroll, message ??
            (canEnroll || canLink || canRecover ? "" : "Account access is unavailable."), canLink, canRecover);
        Content = login;
        ApplyPrivacySurfaces();
#if DEBUG
        debugHooks?.OnEntryShown?.Invoke(this);
#endif
    }

    private Action? enrollmentBack;

    private void BackFromEntryForm()
    {
        ClearLinkPage();
        if (vault is not null && !vault.HasAccount() && !vault.HasPendingDeviceLink()) ShowGuestEntry();
        else ShowEntry(null, allowAutoOpen: false);
    }

    private void FocusEntryPage(Action focus)
    {
        object? page = Content;
        Dispatcher.UIThread.Post(() =>
        {
            if (!stopped && !stopping && ReferenceEquals(Content, page)) focus();
        }, DispatcherPriority.Loaded);
    }

    private void ShowEnrollment(string initialHandle = "", string initialDisplayName = "", bool initialNameEdited = false,
        bool retryTakenHandle = false, bool? restrictActivity = null)
    {
        if (stopped || stopping || (!retryTakenHandle && operation is not null) || locking is not null || !CanEnroll()) return;
        string savedHandle = initialHandle;
        string savedPassword = "";
        string savedDisplayName = initialDisplayName;
        bool displayNameEdited = initialNameEdited;
        string? pendingError = retryTakenHandle ? "That username is taken. Choose another." : null;

        void ClearSecrets()
        {
            savedPassword = "";
        }

        void ShowUsernameStep()
        {
            ClearLinkPage();
            var handle = new TextBox
            {
                Text = savedHandle,
                PlaceholderText = "Username",
                MaxLength = 32,
                IsUndoEnabled = false
            };
            TextInputOptions.SetShowSuggestions(handle, false);
            TextInputOptions.SetAutoCapitalization(handle, false);
            AutomationProperties.SetName(handle, "Username");
            handle.Classes.Add("login");

            bool normalizing = false;
            handle.TextChanged += (_, _) =>
            {
                if (normalizing) return;
                string current = handle.Text ?? "";
                string lower = current.ToLowerInvariant();
                if (!string.Equals(current, lower, StringComparison.Ordinal))
                {
                    normalizing = true;
                    int caret = handle.CaretIndex;
                    handle.Text = lower;
                    handle.CaretIndex = Math.Min(caret, lower.Length);
                    normalizing = false;
                }
            };

            var hint = Note("3–32 lowercase letters, numbers, or underscores.");
            hint.FontSize = 12.5;
            var error = ErrorNote();
            if (!string.IsNullOrWhiteSpace(pendingError))
            {
                error.Text = pendingError;
                pendingError = null;
            }
            var next = Primary("Continue");
            var back = Link("Back");

            void Next()
            {
                string normalized;
                try { normalized = HandleRules.NormalizeAndValidate(handle.Text ?? ""); }
                catch (ReservedNameException ex)
                {
                    error.Text = ex.Message;
                    handle.Focus();
                    return;
                }
                catch (ArgumentException)
                {
                    error.Text = "Use 3–32 lowercase letters, numbers, or underscores.";
                    handle.Focus();
                    return;
                }
                if (!displayNameEdited && (savedDisplayName.Length == 0 || normalized != savedHandle))
                    savedDisplayName = DisplayNameSuggestions.Generate(normalized);
                savedHandle = normalized;
                handle.Text = "";
                ShowPasswordStep();
            }

            clearLinkPage = () => { handle.Text = ""; };
            next.Click += (_, _) => Next();
            enrollmentBack = () =>
            {
                ClearSecrets();
                savedHandle = "";
                BackFromEntryForm();
            };
            back.Click += (_, _) => enrollmentBack?.Invoke();
            handle.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Next(); e.Handled = true; } };

            Content = Page("Choose a username", "Step 1 of 3 · Unique and always lowercase.",
                handle, hint, error, next, back);
            Touch();
            FocusEntryPage(() => handle.Focus());
        }

        void ShowPasswordStep()
        {
            ClearLinkPage();
            var password = new PasswordInput("Password", AccountPassword.MaxLength, "Password", "password", showLabel: true);
            var strength = Note("");
            strength.FontSize = 13;
            strength.IsVisible = false;
            var confirm = new PasswordInput("Confirm password", AccountPassword.MaxLength, "Confirm password", "password confirmation", showLabel: true);
            var error = ErrorNote();
            var next = Primary("Continue");
            var back = Link("Back");

            void UpdateStrength()
            {
                string current = password.Text;
                if (string.IsNullOrEmpty(current))
                {
                    strength.IsVisible = false;
                    return;
                }
                strength.IsVisible = true;
                (strength.Text, strength.Foreground) = AccountPassword.EstimateStrength(current) switch
                {
                    PasswordStrength.Strong => ("Strong password", Palette.Primary),
                    PasswordStrength.Good => ("Good — longer is even safer", Palette.Secondary),
                    _ => ("Weak — try 4+ random words", Palette.WarningText)
                };
            }
            password.TextChanged += UpdateStrength;

            void Next()
            {
                AccountPasswordCheck check = AccountPassword.Validate(password.Text);
                if (!check.IsValid)
                {
                    error.Text = check.ErrorMessage ?? "Choose a password.";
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
                savedPassword = password.Text;
                password.Clear();
                confirm.Clear();
                ShowDisplayNameStep();
            }

            clearLinkPage = () =>
            {
                password.Clear();
                confirm.Clear();
            };
            next.Click += (_, _) => Next();
            enrollmentBack = () =>
            {
                ClearSecrets();
                ShowUsernameStep();
            };
            back.Click += (_, _) => enrollmentBack?.Invoke();
            password.OnKeyDown(Key.Enter, confirm.FocusInput);
            confirm.OnKeyDown(Key.Enter, Next);

            Content = Page("Set a password", "Step 2 of 3 · One password protects your account.",
                password, strength, confirm, error, next, back);
            Touch();
            FocusEntryPage(password.FocusInput);
        }

        void ShowDisplayNameStep()
        {
            ClearLinkPage();
            var name = new TextBox
            {
                Text = savedDisplayName,
                PlaceholderText = "Display name",
                MaxLength = 40,
                IsUndoEnabled = false
            };
            name.Classes.Add("login");
            AutomationProperties.SetName(name, "Display name");

            var shuffle = new Button
            {
                Content = Icons.Stroke(Icons.Refresh, 18, Palette.Secondary),
                Width = 46,
                Height = 46,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            shuffle.Classes.Add("icon-btn");
            ToolTip.SetTip(shuffle, "Suggest another name");
            AutomationProperties.SetName(shuffle, "Suggest another name");

            var nameRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            nameRow.Children.Add(name);
            Grid.SetColumn(shuffle, 1);
            nameRow.Children.Add(shuffle);

            var saveRecovery = ConfirmCheck("Recovery key (optional)");
            var error = ErrorNote();
            var create = Primary("Create account");
            using var artwork = AssetLoader.Open(new Uri("avares://Yinwyr/Assets/privacy-wolves.png"));
            var wolves = Bitmap.DecodeToWidth(artwork, 512);
            RadioButton PrivacyChoice(string label, int column)
            {
                var title = Note(label);
                title.Foreground = Palette.Primary;
                title.FontWeight = FontWeight.SemiBold;
                title.TextAlignment = TextAlignment.Center;
                int side = wolves.PixelSize.Width / 2;
                var art = new Image
                {
                    Height = 106, Stretch = Stretch.Uniform,
                    Source = new CroppedBitmap(wolves, new PixelRect(column * side, 0, side, side))
                };
                var check = new ContentControl
                {
                    Content = Icons.Stroke(Icons.Check, 16, Palette.Primary),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top
                };
                var card = new Border
                {
                    CornerRadius = new CornerRadius(16), Padding = new Thickness(10, 10, 10, 14),
                    BorderThickness = new Thickness(1),
                    Child = new StackPanel
                    {
                        Spacing = 4,
                        Children = { new Grid { Children = { art, check } }, title }
                    }
                };
                var choice = new RadioButton
                {
                    GroupName = "SignupPrivacy",
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    Template = new Avalonia.Controls.Templates.FuncControlTemplate<RadioButton>((_, _) => card)
                };
                void Paint()
                {
                    bool selected = choice.IsChecked == true;
                    check.IsVisible = selected;
                    card.BorderBrush = selected || choice.IsFocused ? Palette.Primary : Palette.StrongBorder;
                    card.Background = selected ? Palette.Selected : choice.IsPointerOver ? Palette.Hover : Palette.Panel;
                }
                choice.IsCheckedChanged += (_, _) => Paint();
                choice.GotFocus += (_, _) => Paint();
                choice.LostFocus += (_, _) => Paint();
                choice.PointerEntered += (_, _) => Paint();
                choice.PointerExited += (_, _) => Paint();
                Paint();
                AutomationProperties.SetName(choice, label);
                return choice;
            }

            var normal = PrivacyChoice("Normal user", 0);
            var careful = PrivacyChoice("High risk user", 1);
            var choices = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10 };
            Grid.SetColumn(careful, 1);
            choices.Children.Add(normal);
            choices.Children.Add(careful);
            normal.IsChecked = restrictActivity == false;
            careful.IsChecked = restrictActivity == true;
            UpdatePrivacyChoice();
            normal.IsCheckedChanged += (_, _) => ChoosePrivacy(normal, false);
            careful.IsCheckedChanged += (_, _) => ChoosePrivacy(careful, true);

            void ChoosePrivacy(RadioButton choice, bool restricted)
            {
                if (choice.IsChecked != true) return;
                restrictActivity = restricted;
                UpdatePrivacyChoice();
            }

            void UpdatePrivacyChoice()
            {
                create.IsEnabled = restrictActivity is not null;
                error.Text = "";
            }
            var back = Link("Back");

            shuffle.Click += (_, _) =>
            {
                savedDisplayName = DisplayNameSuggestions.Generate(savedHandle, avoid: name.Text?.Trim());
                displayNameEdited = false;
                name.Text = savedDisplayName;
                name.CaretIndex = savedDisplayName.Length;
                UpdatePrivacyChoice();
            };

            void Submit()
            {
                if (stopped || stopping || operation is not null || locking is not null) return;
                if (restrictActivity is not bool restricted || !create.IsEnabled) return;
                if (!HandleRules.TryValidateCleanDisplayName(name.Text ?? "", out string displayName, out string validationError))
                {
                    error.Text = validationError;
                    name.Focus();
                    return;
                }
                create.IsEnabled = false;
                string handleValue = savedHandle;
                string secret = savedPassword;
                bool nameEdited = displayNameEdited || !string.Equals(displayName, savedDisplayName, StringComparison.Ordinal);
                ClearSecrets();
                savedHandle = "";
                savedDisplayName = "";
                name.Text = "";
                ClearLinkPage();
                bool wantsRecovery = saveRecovery.IsChecked == true;
                Begin(ct => EnrollAsync(handleValue, displayName, secret, nameEdited, restricted, wantsRecovery, ct));
            }

            clearLinkPage = () => { wolves.Dispose(); name.Text = ""; ClearSecrets(); };
            create.Click += (_, _) => Submit();
            enrollmentBack = () =>
            {
                if (name.Text?.Trim() is { Length: > 0 } current && current != savedDisplayName)
                {
                    savedDisplayName = current;
                    displayNameEdited = true;
                }
                ShowPasswordStep();
            };
            back.Click += (_, _) => enrollmentBack?.Invoke();
            name.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Submit(); e.Handled = true; } };

            Content = Page("Name and privacy", "Step 3 of 3",
                nameRow, choices, saveRecovery, error, create, back);
            Touch();
            FocusEntryPage(() => { name.Focus(); name.SelectAll(); });
        }

        ShowUsernameStep();
    }
    private void Begin(Func<CancellationToken, Task> action, bool showWaitPage = true)
    {
        if (stopped || stopping || operation is not null || locking is not null) return;
        Touch();
        ClearLinkPage();
        var cancellation = new CancellationTokenSource();
        operationCancellation = cancellation;
        long generation = fence.CurrentGeneration;
        operation = RunAsync(action, cancellation, generation, showWaitPage);
        idleTimer.Start();
    }

    // Page buttons that start network work go through here. The pressed button shows a
    // running state and stops taking presses, so a slow request cannot be started twice
    // and the user can see that it is working.
    private void RunPageAction(Button button, Func<CancellationToken, Task> action,
        Func<Exception, string>? describeFailure = null)
    {
        if (operation is not null || locking is not null || stopped || stopping) return;
        if (!button.IsEnabled) return;
        object? idleContent = button.Content;
        // The page itself goes quiet too, so a second control on it cannot start another
        // request while this one is still working.
        Control? pageRoot = ReferenceEquals(Content, shell) ? null : Content as Control;
        button.Content = BusyButtonContent(idleContent);
        button.IsEnabled = false;
        if (pageRoot is not null) pageRoot.IsEnabled = false;
        BeginWorkspace(action, () =>
        {
            button.Content = idleContent;
            button.IsEnabled = true;
            if (pageRoot is not null) pageRoot.IsEnabled = true;
        }, describeFailure);
    }

    private static Control BusyButtonContent(object? idleContent)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(new ProgressBar
        {
            IsIndeterminate = true, Width = 42, Height = 3, VerticalAlignment = VerticalAlignment.Center
        });
        if (idleContent is string label && label.Length > 0)
            row.Children.Add(new TextBlock { Text = label + "…", VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, CancellationTokenSource cancellation, long generation, bool showWaitPage = true)
    {
        await Task.Yield();
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            if (showWaitPage) Content = Page("Please wait", "", Progress(), LinkCancel());
            await action(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            if (fence.IsStillValid(generation))
            {
                if (vault is not null && !vault.HasAccount() && !vault.HasPendingDeviceLink())
                    ShowGuestEntry("Cancelled.");
                else
                    await ReturnToEntryAsync("Cancelled.");
            }
        }
        catch (EntryException ex)
        {
            if (fence.IsStillValid(generation)) await ReturnToEntryAsync(ex.Message);
        }
        catch (ScreenProtectionException ex)
        {
            if (fence.IsStillValid(generation)) await ReturnToEntryAsync(ex.Message);
        }
        catch (DeviceRemovedException ex)
        {
            if (fence.IsStillValid(generation))
            {
                if (lifecycle is { } active)
                {
                    var (removed, eraseLocal) = await active.ReadOwnRemovalProofAsync(CancellationToken.None);
                    if (removed && (lockMode == AppLockMode.RequireUnlockKey || eraseLocal))
                    {
                        await WipeRevokedHighRiskDeviceAsync();
                        return;
                    }
                }
                deviceRemoved = true;
                shell?.SetDeviceRemoved(true);
                UpdateServiceAccess();
                await ReturnToEntryAsync(ex.Message);
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (fence.IsStillValid(generation)) await ReturnToEntryAsync("Incorrect username or password.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            if (fence.IsStillValid(generation)) await ReturnToEntryAsync("Too many attempts. Wait a bit and try again.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            if (fence.IsStillValid(generation)) await ReturnToEntryAsync("YINWYR is busy right now. Try again later.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode is not null)
        {
            if (fence.IsStillValid(generation)) await ReturnToEntryAsync("YINWYR couldn't finish that. Try again later.");
        }
        catch (HttpRequestException)
        {
            if (fence.IsStillValid(generation)) await ReturnToEntryAsync("Couldn't reach YINWYR. Check your connection and try again.");
        }
        catch (UnauthorizedAccessException)
        {
            if (fence.IsStillValid(generation)) await ReturnToEntryAsync("Incorrect username or password.");
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or InvalidOperationException or
            ArgumentException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (fence.IsStillValid(generation))
            {
                if (Store().Presence != VaultPresence.Absent)
                    await ReturnToEntryAsync("Couldn't open the local vault.");
                else
                    await ReturnToEntryAsync("Couldn't access your account. Your existing data has not been replaced.");
            }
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

    private void SetProgressStep(string step)
    {
        var pending = operationCancellation;
        if (pending is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            // A cancelled operation must not overwrite the page of the one that replaced it.
            if (!stopped && !stopping && locking is null && ReferenceEquals(operationCancellation, pending))
                Content = Page(step, "", Progress(), LinkCancel());
        });
    }

    private async Task WipeRevokedHighRiskDeviceAsync()
    {
        StopLockedWake();
        suppressAutoOpen = true;
        ClearPendingDocumentSelection();
        notifications?.ClearAll();
        _ = ClearOwnedSensitiveClipboardAsync();
        if (activeCall is not null || incomingCall is not null) _ = BeginCallShutdownAsync(notifyServer: false);
        Content = Page("Removing device data", "", Progress());
        try { await DisposeWorkspaceAsync(); }
        catch (Exception ex) when (IsEraseCleanupFailure(ex)) { }
        try
        {
            if (AntiClusterProtector() is { } antiCluster)
                await antiCluster.DestroyAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException) { }
        await DestroyLocalAppArtifactsAsync(Store());
        lockMode = AppLockMode.Normal;
        deviceRemoved = false;
        signInNeeded = false;
        ShowEntry("This device was removed and erased.", allowAutoOpen: false);
    }

    private async Task SignInAsync(string username, string password, CancellationToken ct)
    {
        var store = Store();
        if (!await CanOpenLocalAsync(store, ct)) throw new CryptographicException("Sign-in is unavailable.");
        SetProgressStep("Protecting your password…");
        bool hasDeviceUnlock = await Task.Run(() => store.CanUseDeviceUnlock, ct);
        EncryptedVault opened;
        if (hasDeviceUnlock)
        {
            try { opened = await Task.Run(() => store.OpenDeviceAsync(ct), ct); }
            catch (InvalidDataException) when (store.HasExternalUnlock)
            {
                var onePasswordStore = new ProtectedVault(directory,
                    new PassphraseVaultKeyProtector(_ => Task.FromResult(password), hardwareProtector: AntiClusterProtector()),
                    DeviceProtector());
                opened = await onePasswordStore.OpenAsync(ct);
            }
        }
        else
        {
            var singleStore = new ProtectedVault(directory,
                new PassphraseVaultKeyProtector(_ => Task.FromResult(password), hardwareProtector: AntiClusterProtector()),
                DeviceProtector());
#if DEBUG
            if (debugHooks?.OverrideProtector?.Invoke("vault") is not null)
                opened = await store.OpenAsync(ct);
            else
                opened = await singleStore.OpenAsync(ct);
#else
            opened = await singleStore.OpenAsync(ct);
#endif
        }
        vault = opened;
        ct.ThrowIfCancellationRequested();
        string? savedHandle = vault.ReadAccountHandle();
        bool usernameProvided = !string.IsNullOrWhiteSpace(username);
        if (usernameProvided)
        {
            string normalizedUsername = HandleRules.NormalizeAndValidate(username);
            if (!string.Equals(savedHandle, normalizedUsername, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("Incorrect username or password.");
        }
        else if (string.IsNullOrWhiteSpace(savedHandle))
        {
            throw new UnauthorizedAccessException("Incorrect password.");
        }
        SetProgressStep("Checking your Alpha device…");
        lifecycle = CreateLifecycle(vault) ?? throw new CryptographicException("Account service unavailable.");
        if (!await lifecycle.SignInAsync(password, ct))
            throw new UnauthorizedAccessException(usernameProvided ? "Incorrect username or password." : "Incorrect password.");
        ct.ThrowIfCancellationRequested();
        store.SetSignedOut(false);
        SetProgressStep("Opening your encrypted chats…");
        await OpenWorkspaceAsync(ct, showPinGate: false, authenticated: true);
    }

    private async Task TryAutoOpenAsync(CancellationToken ct)
    {
        try
        {
            var store = Store();
#if DEBUG || YINWYR_PERFORMANCE_TRACE
            App.RecordStartup?.Invoke("device-unlock-start");
#endif
            vault = await Task.Run(() => store.OpenDeviceAsync(ct), ct);
#if DEBUG || YINWYR_PERFORMANCE_TRACE
            App.RecordStartup?.Invoke("device-unlock-complete");
#endif
            ct.ThrowIfCancellationRequested();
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
            ShowEntry(allowAutoOpen: false);
        }
    }

    private async Task OpenAfterVaultAsync(CancellationToken ct, bool fromDeviceKey)
    {
        if (vault is not { } activeVault) throw new InvalidOperationException("No unlocked vault.");
        var (hasAccount, pendingLink, enrollment, finishLabel) = await Task.Run(() =>
        {
            bool hasAccount = activeVault.HasAccount();
            var loaded = hasAccount || fromDeviceKey ? activeVault.LoadEnrollment() : null;
            return (hasAccount, !hasAccount && activeVault.HasPendingDeviceLink(), loaded,
                loaded is { IsConfirmed: false } ? FinishLabelForPendingEnrollment(activeVault) : null);
        }, ct);
        ct.ThrowIfCancellationRequested();
        if (!ReferenceEquals(vault, activeVault)) throw new InvalidOperationException("The vault was closed.");
        if (fromDeviceKey && enrollment is { StaySignedIn: false })
        {
            var store = Store();
            await Task.Run(() => store.SetSignedOut(true), ct);
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(vault, activeVault)) throw new InvalidOperationException("The vault was closed.");
            vault = null;
            activeVault.Dispose();
            ShowEntry(null, allowAutoOpen: false);
            return;
        }
        if (!hasAccount)
        {
            if (pendingLink)
            {
                var store = Store();
                if (!CanLinkByPolicy() || !await Task.Run(() => store.IsProtectionQualified, ct))
                    throw new CryptographicException("Device linking is not available.");
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(vault, activeVault)) throw new InvalidOperationException("The vault was closed.");
                lifecycle = CreateLifecycle(activeVault) ?? throw new CryptographicException("Account service unavailable.");
                var request = await lifecycle.ReadPendingLinkRequestAsync(ct) ?? throw new InvalidDataException("Pending link request missing.");
                ShowPendingDeviceLink(request);
                return;
            }
            var enrollmentStore = Store();
            if (!CanEnrollByPolicy() || !await Task.Run(() => enrollmentStore.IsProtectionQualified &&
                AdminProtector().ProbeQualification().CanProtectPrivateKeys, ct))
                throw new CryptographicException("Enrollment is unavailable.");
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(vault, activeVault)) throw new InvalidOperationException("The vault was closed.");
            ShowGuestEntry();
            return;
        }

        if (enrollment is null || !enrollment.IsConfirmed)
        {
            var store = Store();
            await Task.Run(() => store.SetSignedOut(true), ct);
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(vault, activeVault)) throw new InvalidOperationException("The vault was closed.");
            vault = null;
            activeVault.Dispose();
            entrySignInActionLabel = finishLabel;
            ShowEntry(enrollment is null
                ? "Sign in again to refresh this device."
                : finishLabel == "Finish recovery"
                    ? "Enter your password to finish recovery."
                    : "Enter your password to finish setting up this account.", allowAutoOpen: false);
            return;
        }
        ct.ThrowIfCancellationRequested();
        await OpenWorkspaceAsync(ct, showPinGate: fromDeviceKey);
    }
    private static string FinishLabelForPendingEnrollment(EncryptedVault activeVault)
    {
        try
        {
            var log = activeVault.LoadControlLog();
            if (log.Count > 0 &&
                CoseControl.TryExtractUnverifiedPayload(log[^1], out _, out _, out byte[] raw, out _) &&
                ControlRecordCodec.TryDecodePayload(raw, out var payload) &&
                payload.Operation == ControlRecordType.RecoveryReset)
                return "Finish recovery";
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or InvalidDataException or InvalidOperationException or
            Microsoft.Data.Sqlite.SqliteException)
        {
            Trace.TraceWarning($"Could not read pending enrollment kind ({ex.GetType().Name}).");
        }
        return "Finish creating account";
    }

    private static bool IsEntryFailure(Exception ex) =>
        ex is CryptographicException or IOException or InvalidOperationException or
            UnauthorizedAccessException or HttpRequestException or ArgumentException or InvalidDataException or
            Microsoft.Data.Sqlite.SqliteException;

    private async Task EnrollAsync(string handle, string name, string password, bool nameEdited, bool restrictActivity,
        bool createRecoveryKey, CancellationToken ct)
    {
        if (!CanEnroll() || origin is null) throw new CryptographicException("Enrollment is unavailable.");
        var store = Store();

        IVaultKeyProtector? signupAdminProtector = null;
        bool useOverride = false;
#if DEBUG
        useOverride = debugHooks?.OverrideProtector?.Invoke("vault") is not null ||
            debugHooks?.OverrideProtector?.Invoke("administrator") is not null;
#endif
        SetProgressStep("Protecting your password…");
        if (restrictActivity && !useOverride)
        {
            var antiCluster = AntiClusterProtector()
                ?? throw new EntryException("Hardware key protection isn't available on this device, so High risk can't be enabled here.");
            var onePasswordProtector = new PassphraseVaultKeyProtector(
                _ => Task.FromResult(password),
                _ => Task.FromResult(password),
                hardwareProtector: antiCluster);
            store = new ProtectedVault(directory, onePasswordProtector, DeviceProtector());
            if (vault is not null)
                await store.VerifyUnlockAsync(vault, ct);
            signupAdminProtector = new PassphraseVaultKeyProtector(
                _ => Task.FromResult(password),
                _ => Task.FromResult(password),
                hardwareProtector: antiCluster);
        }
        if (vault is null)
        {
            vault = restrictActivity
                ? await store.CreateWithRequiredUnlockKeyAsync(ct)
                : await store.CreateAsync(ct, enableDeviceUnlock: store.CanCreateDeviceUnlock);
        }
        ct.ThrowIfCancellationRequested();
        if (vault.HasAccount()) throw new InvalidOperationException("Account already exists.");
        if (vault.HasPendingDeviceLink()) throw new InvalidOperationException("Device linking is pending.");
        bool requiresUnlockKey = vault.ReadPrivacyPreferences().LockMode == AppLockMode.RequireUnlockKey;
        if (restrictActivity != requiresUnlockKey || (restrictActivity && store.HasDeviceUnlock))
            throw new EntryException("Choose the same privacy option to finish setting up this device.");
        vault.SetEnrollmentPrivacy(restrictActivity);
        lifecycle ??= CreateLifecycle(vault) ?? throw new CryptographicException("Account service unavailable.");
        string label = OperatingSystem.IsAndroid() ? "Android" : "Windows";
        var adminProtector = signupAdminProtector ?? AdminProtector();
        Func<string, CancellationToken, Task<bool>> confirmRecovery = createRecoveryKey
            ? ConfirmRecoveryAsync
            : (_, _) => Task.FromResult(true);
        SetProgressStep("Setting up your Alpha device…");
        try { await lifecycle.RegisterAsync(handle, name, label, password, adminProtector, confirmRecovery, ct, enableRecoveryKey: createRecoveryKey); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            ct.ThrowIfCancellationRequested();
            if (CanEnroll() && !vault.HasAccount() && !vault.HasPendingDeviceLink())
                ShowEnrollment(handle, name, nameEdited, retryTakenHandle: true, restrictActivity: restrictActivity);
            else
                await ReturnToEntryAsync("Couldn't finish creating the account.");
            return;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (vault.HasAccount() && vault.LoadEnrollment() is { IsConfirmed: false })
            {
                entrySignInActionLabel = "Finish creating account";
                throw new EntryException("Account creation couldn't be confirmed. Enter your password to finish setting up this account on this device.");
            }
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            if (vault.HasAccount() && vault.LoadEnrollment() is { IsConfirmed: false })
            {
                entrySignInActionLabel = "Finish creating account";
                throw new EntryException("Account creation couldn't be confirmed. Enter your password to finish setting up this account on this device.");
            }
            throw;
        }
        ct.ThrowIfCancellationRequested();
        Store().SetSignedOut(false);
        SetProgressStep("Opening your encrypted chats…");
        await OpenWorkspaceAsync(ct, showPinGate: false, authenticated: true);
    }
    private Task<bool> CanOpenLocalAsync(ProtectedVault store, CancellationToken ct)
    {
        if (!platformReady || !AccountAvailability.CanSignIn || origin is null) return Task.FromResult(false);
        return Task.Run(() => store.CanOpenExisting, ct);
    }

    private static async Task<EncryptedVault> OpenExistingVaultAsync(ProtectedVault store, CancellationToken ct)
    {
        if (await Task.Run(() => store.CanUseDeviceUnlock, ct))
        {
            try { return await Task.Run(() => store.OpenDeviceAsync(ct), ct); }
            catch (InvalidDataException) when (store.HasExternalUnlock) { return await store.OpenAsync(ct); }
        }
        return await store.OpenAsync(ct);
    }

    private void ShowPasswordReset()
    {
        if (stopped || stopping || operation is not null || locking is not null || !login.CanEnterPassword || !ReferenceEquals(Content, login))
            return;
        ClearLinkPage();
        var useAlphaDevice = Store().CanUseDeviceUnlock;
        var subtitle = Note("");
        subtitle.Margin = new Thickness(0, -8, 0, 4);
        var recovery = new PasswordInput("Recovery key", 4096, "Recovery key", "recovery key", showLabel: true);
        var password = new PasswordInput("New password", AccountPassword.MaxLength, "New password", "new password", showLabel: true);
        var confirm = new PasswordInput("Confirm password", AccountPassword.MaxLength, "Confirm password", "password confirmation", showLabel: true);
        var revokeOthers = ConfirmCheck("Revoke other devices");
        var error = ErrorNote();
        var submit = Primary("Reset password");
        var back = Link("Back");
        var useRecoveryToggle = Link("Use recovery key instead");
        bool usingAlpha = useAlphaDevice;

        void UpdateMode()
        {
            subtitle.Text = usingAlpha
                ? "Confirm on this Alpha device to set a new password."
                : "Use your recovery key.";
            recovery.IsVisible = !usingAlpha;
            revokeOthers.IsVisible = usingAlpha;
            useRecoveryToggle.IsVisible = useAlphaDevice && usingAlpha;
        }
        UpdateMode();
        useRecoveryToggle.Click += (_, _) =>
        {
            usingAlpha = false;
            UpdateMode();
            recovery.FocusInput();
        };

        void Submit()
        {
            if (stopped || stopping || operation is not null || locking is not null) return;
            string record = "";
            if (!usingAlpha)
            {
                record = recovery.Text.Trim();
                if (origin is null || !RecoveryKeyCodec.TryDecode(record, origin.GetLeftPart(UriPartial.Authority), out var decoded) || decoded is null)
                {
                    error.Text = "That recovery key isn't valid for this service.";
                    recovery.FocusInput();
                    return;
                }
                decoded.Dispose();
            }
            AccountPasswordCheck check = AccountPassword.Validate(password.Text);
            if (!check.IsValid)
            {
                error.Text = check.ErrorMessage ?? "Choose a password.";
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
            bool viaAlpha = usingAlpha;
            bool shouldRevokeOthers = usingAlpha && revokeOthers.IsChecked == true;
            recovery.Clear();
            password.Clear();
            confirm.Clear();
            if (viaAlpha)
                Begin(ct => ResetPasswordWithAlphaAsync(newPassword, shouldRevokeOthers, ct));
            else
                Begin(ct => ResetPasswordAsync(record, newPassword, ct));
        }

        submit.Click += (_, _) => Submit();
        back.Click += (_, _) => BackFromEntryForm();
        recovery.OnKeyDown(Key.Enter, () => password.FocusInput());
        password.OnKeyDown(Key.Enter, () => confirm.FocusInput());
        confirm.OnKeyDown(Key.Enter, () => submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        clearLinkPage = () =>
        {
            recovery.Clear();
            password.Clear();
            confirm.Clear();
            LeaveSensitiveSurface();
        };
        if (!EnterSensitiveSurface(requireProtection: true))
        {
            clearLinkPage = null;
            ShowEntry(ScreenProtectionUnavailable, allowAutoOpen: false);
            return;
        }
        Content = Page("Reset password", "",
            subtitle, recovery, password, confirm, revokeOthers, error, submit, useRecoveryToggle, back);
        FocusEntryPage(usingAlpha ? password.FocusInput : recovery.FocusInput);
        Touch();
    }

    private async Task ResetPasswordWithAlphaAsync(string newPassword, bool revokeOtherDevices, CancellationToken ct)
    {
        var store = Store();
        if (!await CanOpenLocalAsync(store, ct) || !await Task.Run(() => store.CanUseDeviceUnlock, ct))
            throw new EntryException("Use your recovery key or sign in with your password.");
        SetProgressStep("Checking your Alpha device…");
        EncryptedVault opened = await Task.Run(() => store.OpenDeviceAsync(ct), ct);
        vault = opened;
        ct.ThrowIfCancellationRequested();
        lifecycle = CreateLifecycle(vault) ?? throw new CryptographicException("Account service unavailable.");
        string? warning;
        try
        {
            warning = await lifecycle.ResetPasswordWithAlphaAsync(newPassword, AdminProtector(), revokeOtherDevices, ct);
        }
        catch (HttpRequestException ex) when (ex is not DeviceRemovedException && ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new EntryException("Couldn't reset your password on this device. Use your recovery key.");
        }
        ct.ThrowIfCancellationRequested();
        store.SetSignedOut(false);
        // Never let Alpha password reset bypass a configured local app PIN.
        bool keepPinGate = await Task.Run(() =>
        {
            var prefs = vault.ReadPrivacyPreferences();
            return prefs.LockMode == AppLockMode.Pin && prefs.HasPin;
        }, ct);
        SetProgressStep("Opening your encrypted chats…");
        await OpenWorkspaceAsync(ct, showPinGate: keepPinGate, authenticated: !keepPinGate);
        if (!string.IsNullOrEmpty(warning))
            shell?.ShowOperationError(warning);
    }

    private async Task ResetPasswordAsync(string recoveryRecord, string newPassword, CancellationToken ct)
    {
        var store = Store();
        if (!await CanOpenLocalAsync(store, ct)) throw new EntryException("Sign-in is unavailable.");
        EncryptedVault opened = await OpenExistingVaultAsync(store, ct);
        vault = opened;
        ct.ThrowIfCancellationRequested();
        lifecycle = CreateLifecycle(vault) ?? throw new CryptographicException("Account service unavailable.");
        try
        {
            await lifecycle.ResetPasswordAsync(recoveryRecord, newPassword, ct);
        }
        catch (HttpRequestException ex) when (ex is not DeviceRemovedException && ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new EntryException("That recovery key doesn't match this account.");
        }
        catch (RecoveryKeyRefusedException ex)
        {
            throw new EntryException(ex.Message);
        }
        ct.ThrowIfCancellationRequested();
        store.SetSignedOut(false);
        await OpenWorkspaceAsync(ct, showPinGate: false, authenticated: true);
    }

    private AccountLifecycle? CreateLifecycle(EncryptedVault opened)
    {
        if (origin is null) return null;
        var verifier =
#if DEBUG
            debugHooks?.CreateWitness?.Invoke() ?? AccountServiceConfiguration.CreateWitness();
#else
            AccountServiceConfiguration.CreateWitness();
#endif
        YinwyrWireClient? wire = null;
        try
        {
            wire = CreateWire();
            var created = new AccountLifecycle(opened, wire, origin.GetLeftPart(UriPartial.Authority), verifier);
            created.TypingReceived += HandleIncomingTyping;
            created.GroupTypingReceived += (chatId, senderAccountId, expiresAt) =>
                HandleIncomingGroupTyping(created, chatId, senderAccountId, expiresAt);
            created.PresencePingReceived += HandleIncomingPresencePing;
            created.ProfileUpdated += HandleIncomingProfileUpdate;
            created.FreshnessAlert += (status, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (shell is null || stopped || stopping) return;
                string message = status switch
                {
                    FreshnessStatus.FloorRegression => "Server verification failed (history rollback). Stop using YINWYR until resolved.",
                    FreshnessStatus.ClockRegression => "Server verification failed (clock rollback). Stop using YINWYR until resolved.",
                    _ => "Server verification failed (conflicting account history). Stop using YINWYR until resolved."
                };
                shell.ShowSecurityWarning(message);
            });
            created.GroupMetaUpdated += groupChatId => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (CanUseWorkspace()) RefreshWorkspaceAfterBackgroundChange();
            });
            return created;
        }
        catch { wire?.Dispose(); verifier?.Dispose(); throw; }
    }

    internal bool CanScanQrCamera => scanQrCamera is not null;

    private YinwyrWireClient CreateWire(Uri? targetOrigin = null)
    {
        Uri? endpoint = targetOrigin ?? origin;
        if (endpoint is null) throw new InvalidOperationException("Account service is unavailable.");
#if DEBUG
        return new YinwyrWireClient(endpoint, debugHooks?.CreateWireHandler?.Invoke());
#else
        return new YinwyrWireClient(endpoint);
#endif
    }
    private async Task OpenWorkspaceAsync(CancellationToken ct, bool showPinGate = false, bool authenticated = false)
    {
#if YINWYR_PERFORMANCE_TRACE
        long started = PerformanceTrace.Timestamp();
#endif
        if (vault is not { } activeVault) throw new InvalidOperationException("No unlocked vault.");
        var (privacy, malformedPinReset) = await Task.Run(() =>
        {
            try { return (activeVault.ReadPrivacyPreferences(), false); }
            catch (InvalidDataException) when (authenticated)
            {
                if (!activeVault.ResetMalformedPinLock()) throw;
                return (activeVault.ReadPrivacyPreferences(), true);
            }
        }, ct);
        ct.ThrowIfCancellationRequested();
        if (!ReferenceEquals(vault, activeVault)) throw new InvalidOperationException("The vault was closed.");
        ApplyScreenProtectionPreference(privacy.ProtectScreenContent);
        lockMode = privacy.LockMode;
        if (lockMode == AppLockMode.RequireUnlockKey &&
            (platformContentHidden || (OperatingSystem.IsAndroid() && isForeground?.Invoke() == false)))
        {
            _ = LockAsync();
            return;
        }
        if (authenticated) await Task.Run(activeVault.ResetPinFailures, ct);
        if (showPinGate && privacy.LockMode == AppLockMode.Pin && privacy.HasPin &&
            await Task.Run(activeVault.ReadPinFailures, ct) >= LocalCodePolicy.MaxFailuresBeforeCancel)
        {
            suppressAutoOpen = true;
            Content = Page("Erasing this device", "", Progress());
            await SignOutCoreAsync(PinLockoutMessage, destroyLocalVault: true, ct);
            return;
        }
        ct.ThrowIfCancellationRequested();
        if (!ReferenceEquals(vault, activeVault)) throw new InvalidOperationException("The vault was closed.");
        lifecycle ??= CreateLifecycle(activeVault);
        // Local access is independent of network availability. A failed service
        // authentication never becomes a claim of current identity or membership.
        ct.ThrowIfCancellationRequested();
        Store().SetSignedOut(false);
        if (authenticated) deviceRemoved = false;
        StopLockedWake();
#if DEBUG || YINWYR_PERFORMANCE_TRACE
        App.RecordStartup?.Invoke("workspace-load-start");
#endif
        if (!OperatingSystem.IsAndroid())
        {
            try { await Task.Run(() => AttachmentExportFile.CleanupStalePartials(WindowsDownloadFolder()), ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning($"Stale export cleanup skipped ({ex.GetType().Name}).");
            }
        }
        shell = await AppShellView.OpenLocalWorkspaceAsync(activeVault, ct);
        shell.SetPlatformMotionPreference(platformReducedMotion);
        shell.SetMediaPlaybackAvailable(mediaPlaybackHost is not null);
        shell.SetVideoPlaybackHost(videoPlaybackHost);
        WireMediaEvents(shell);
        WireCallEvents(shell);
        shell.LockRequested += RequestLock;
        shell.SignOutRequested += RequestSignOut;
        shell.DeleteAccountRequested += ShowDeleteAccountConfirmation;
        shell.EraseDeviceRequested += ShowEraseDeviceConfirmation;
        shell.ShowAccountNameOnLockScreenRequested += RequestShowAccountNameOnLockScreen;
        shell.SignInRequested += RequestSignIn;
        shell.LinkDeviceRequested += ShowApproveDeviceLink;
        shell.JoinOwnerGroupRequested += ShowJoinOwnerGroup;
        shell.RevokeDeviceRequested += ShowRevokeDevice;
        shell.RevokeAllDevicesRequested += ShowRevokeAllDevices;
        shell.AddFriendActions = AddFriendActions;
        shell.DeleteUpload = DeleteUploadAsync;
        shell.ChatDevicesRequested += ShowChatDevices;
        shell.CompareCodesRequested += ShowSafetyCodes;
        shell.SendTextRequested += RequestSendText;
        shell.ForwardTextRequested += RequestForwardText;
        shell.ForwardAttachmentRequested += RequestForwardAttachment;
        shell.SaveMessageToSavedRequested += RequestSaveMessageToSaved;
        shell.OwnerSyncQueued += KickOwnerSync;
        shell.AttachmentFilesSelected += RequestAttachmentFiles;
        shell.AttachmentClipboardImageSelected += RequestClipboardImage;
        shell.AttachmentPickerRequested += RequestAndroidAttachmentPicker;
        shell.MediaLibrary = mediaLibrary;
        shell.MediaLibraryActionRequested += RequestMediaLibraryAction;
        shell.AttachmentDraftsDiscardRequested += RequestAttachmentDraftsDiscard;
        shell.AndroidClipboardRequested += RequestAndroidClipboardFiles;
        shell.VoiceNoteRequested += RequestVoiceNote;
        shell.VoiceComposerStopRequested += StopVoiceForNavigation;
        shell.VoiceDraftReviewRequested += RequestVoiceDraftReview;
        shell.StickerEntryLoader = ct => Task.Run<IReadOnlyList<StickerEntry>>(() => LoadStickerEntries(vault!, ct), ct);
        shell.StickerActionHandler = HandleStickerPickerActionAsync;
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
        shell.AttachmentGalleryRequested += RequestAttachmentGallery;

        shell.MediaDraftReviewRequested += RequestMediaDraftReview;
        shell.DraftThumbnailsRequested += RequestDraftThumbnails;
        shell.AttachmentDownloadRequested += RequestAttachmentDownload;
        if (attachmentOpenDirectory is not null && openAttachmentFile is not null)
        {
            shell.ExternalAttachmentOpenRequested += RequestExternalAttachmentOpen;
            shell.EnableExternalAttachmentOpening();
        }
        shell.SendEditRequested += RequestMessageEdit;
        shell.WithdrawRequested += RequestMessageWithdrawal;
        shell.CancelPendingSendRequested += RequestCancelPendingSend;
        shell.RetryPendingSendRequested += RequestRetryPendingSend;
        shell.SendReactionRequested += RequestSendReaction;
        shell.BlockContactRequested += ShowBlockContact;
        shell.UnblockContactRequested += ShowUnblockContact;
        shell.LockModeRequested += RequestLockMode;
        shell.ChangePinRequested += RequestChangePin;
        shell.ScreenProtectionRequested += RequestScreenProtection;
        shell.CleanMediaMetadataRequested += RequestCleanMediaMetadata;
        WireGroupAndPresenceShell(shell);
        shell.EditProfileRequested += RequestEditProfile;
        shell.PickWallpaperPhotoAsync = ct => PickLocalPhotoAsync("Choose a chat wallpaper", ct);
        shell.LocalProfileDisplayNameRequested += RequestLocalProfileDisplayName;
        shell.LocalProfileAvatarRequested += RequestLocalProfileAvatar;
        shell.LocalProfileAvatarRemoveRequested += RequestLocalProfileAvatarRemoval;
        shell.FindableRequested += RequestFindable;
        shell.DownloadVerificationRequested += RequestDownloadVerification;
        shell.NotificationSettingsChanged += () =>
        {
            if (shell is { } current && (!current.NotificationsEnabled || !current.NotificationShowPreview))
            {
                notifications?.ClearAll();
                if (current.NotificationsEnabled && (isForeground?.Invoke() == false || IsContentPrivate))
                    RefreshIncomingCallNotificationForBackground();
            }
            UpdateBackgroundDeliveryState();
        };
        if (readDesktopBehavior is not null)
        {
            var desktopBehavior = readDesktopBehavior();
            shell.SetDesktopBehavior(true, desktopBehavior.KeepInTrayOnClose, desktopBehavior.StartWithWindows);
            shell.DesktopBehaviorChanged += (closeToTray, launchAtStartup) => saveDesktopBehavior?.Invoke(closeToTray, launchAtStartup);
        }
        shell.RequestNotificationPermission = RequestNotificationPermissionAsync;
        shell.OpenNotificationSettings = () => backgroundDelivery?.OpenNotificationSettings();
#if DEBUG
        Dispatcher.UIThread.Post(() => debugHooks?.OnWorkspaceOpened?.Invoke(shell, lifecycle, vault));
#endif
        PresentPrivacy(privacy);
        RemoveLegacyLockScreenHandle();
        if (backgroundDelivery is not null)
            shell.SetNotificationPermissionState(backgroundDelivery.RequiresNotificationPermission, backgroundDelivery.HasNotificationPermission);
        UpdateServiceAccess();
        if (showPinGate && privacy.LockMode == AppLockMode.Pin && privacy.HasPin)
            EnterPinLock(cancelOperation: false);
        else
        {
            pinLocked = false;
            ShowShellContent();
#if YINWYR_PERFORMANCE_TRACE
            TraceNextFrame("workspace-open-frame-request-us", started);
#endif
#if DEBUG || YINWYR_PERFORMANCE_TRACE
            App.RecordStartup?.Invoke("workspace-mounted");
            if (App.RecordStartup is not null && TopLevel.GetTopLevel(this) is { } top)
                top.RequestAnimationFrame(_ => App.RecordStartup?.Invoke("workspace-frame"));
#endif
        }
        Touch();
        idleTimer.Start();
        ApplyPrivacySurfaces();
        ConsumePendingChat();
        var workspace = shell;
        if (OperatingSystem.IsAndroid())
            Dispatcher.UIThread.Post(() => StartWorkspaceServices(workspace), DispatcherPriority.Background);
        else
            StartWorkspaceServices(workspace);
        if (malformedPinReset)
            Dispatcher.UIThread.Post(() => shell?.ShowOperationError(
                "PIN lock was reset because the saved PIN data was invalid. Set a PIN again in Privacy."));
    }

    private void StartWorkspaceServices(AppShellView workspace)
    {
        if (stopped || stopping || locking is not null || !ReferenceEquals(workspace, shell)) return;
        StartSync();
        UpdateBackgroundDeliveryState();
    }

    // One coordinator per open account runs the wake channel, sign-in renewal and every retry.
    // Opening local chats does not wait for it: offline leaves local history readable.
    private void StartSync()
    {
        if (!AccountAvailability.CanSendMessages || lifecycle is not { } owner || shell is null || sync is not null) return;
        sync = new AccountSyncCoordinator(owner, new SyncHost(this, owner));
        sync.Start();
    }

    public void OnNetworkAvailable()
    {
        if (stopped || stopping || locking is not null || lifecycle is null || shell is null) return;
        ResumeSync();
    }

    // The network or the session came back: retry now instead of waiting out a local delay.
    private void ResumeSync()
    {
        StartSync();
        sync?.NotifyNetworkAvailable();
    }

    // Cancels the running pass and the wake channel and waits for both to end. Safe to call again.
    private async Task StopSyncAsync()
    {
        var closing = sync;
        sync = null;
        if (closing is null) return;
        try { await closing.DisposeAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Trace.TraceWarning($"Sync stopped with {ex.GetType().Name}."); }
    }

    private void RequestPendingSends() => sync?.Request(SyncWork.PendingSends);

    private void RequestGroupSends() => sync?.Request(SyncWork.GroupSends);

    // Applies what the coordinator reports. Its calls arrive on a background thread.
    private sealed class SyncHost(AccountHost host, AccountLifecycle owner) : IAccountSyncHost
    {
        // Group sends wait while the app is locked or its content is hidden.
        public SyncWork PausedWork => host.pinLocked || host.platformContentHidden ? SyncWork.GroupSends : SyncWork.None;

        public void OnConnection(bool online, bool atCapacity) => Dispatcher.UIThread.Post(() =>
        {
            if (Current) host.shell?.SetConnectionState(online, atCapacity: atCapacity);
        });

        public void OnSession(bool signInNeeded)
        {
            host.signInNeeded = signInNeeded;
            Dispatcher.UIThread.Post(() =>
            {
                if (!Current) return;
                host.UpdateServiceAccess();
                host.UpdateBackgroundDeliveryState();
            });
        }

        public async Task OnInboxSyncedAsync(InboxSyncResult result, bool fullPass, CancellationToken ct)
        {
            if (result.Changed) Dispatcher.UIThread.Post(() => host.RefreshAfterInboxSync(owner, result));
            if (fullPass) await host.RefreshPendingCallsAsync(owner, ct).ConfigureAwait(false);
        }

        public void OnLocalDataChanged() => Dispatcher.UIThread.Post(host.RefreshWorkspaceAfterBackgroundChange);

        public void OnDeviceRemoved(string message) => Dispatcher.UIThread.Post(() => _ = host.HandleSyncedDeviceRemovedAsync(owner, message));

        private bool Current => !host.stopped && !host.stopping && host.locking is null && ReferenceEquals(host.lifecycle, owner);
    }

    private async Task HandleSyncedDeviceRemovedAsync(AccountLifecycle owner, string message)
    {
        if (stopped || stopping || locking is not null || !ReferenceEquals(lifecycle, owner)) return;
        var (removed, eraseLocal) = await owner.ReadOwnRemovalProofAsync(CancellationToken.None);
        if (stopped || stopping || locking is not null || !ReferenceEquals(lifecycle, owner)) return;
        if (removed && (lockMode == AppLockMode.RequireUnlockKey || eraseLocal))
        {
            await WipeRevokedHighRiskDeviceAsync();
            return;
        }
        deviceRemoved = true;
        shell?.SetDeviceRemoved(true);
        UpdateServiceAccess();
        if (!string.IsNullOrEmpty(message)) shell?.ShowOperationError(message);
    }

    private void RefreshWorkspaceAfterBackgroundChange()
    {
        if (stopped || stopping || locking is not null || shell is null) return;
        // The list has no layout behind an open viewer, so it catches up when the viewer closes.
        if (attachmentPreviewActive) refreshAfterPreview = true;
        else _ = RefreshWorkspaceSafeAsync();
    }

    private async Task RefreshWorkspaceSafeAsync()
    {
        if (shell is not { } workspace) return;
        try { await workspace.RefreshLocalWorkspaceAsync(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            Trace.TraceWarning($"Background workspace refresh failed ({ex.GetType().Name}).");
            if (ReferenceEquals(workspace, shell)) workspace.ShowOperationError("Couldn't show the latest messages. Reopen the app if this continues.");
        }
    }

    // Runs while an upload, a recording or a viewer is open too, so their messages still notify.
    internal void RefreshAfterInboxSync(AccountLifecycle owner, InboxSyncResult result)
    {
        if (stopped || stopping || locking is not null || shell is not { } workspace || vault is null ||
            !ReferenceEquals(lifecycle, owner)) return;
        var window = TopLevel.GetTopLevel(this) as Window;
        bool focused = (isForeground?.Invoke() ?? window?.IsActive == true) && !attachmentPreviewActive;
        string? selected = workspace.SelectedConversationId;
        if (workspace.NotificationsEnabled && notifications is not null && result.Received.Count > 0)
        {
            bool sound = workspace.NotificationSoundEnabled;
            bool privateSurface = IsContentPrivate;
            if (privateSurface || !workspace.NotificationShowPreview)
            {
                if (result.Received.Any(chat => chat.Count > 0 && !chat.IsMuted &&
                    (privateSurface || !focused || workspace.CurrentRoute != AppRoute.Messages || selected != chat.ChatId)))
                    notifications.ShowMessage("", null, 0, null, sound, () => OpenFromNotification(owner, null));
            }
            else
            {
                foreach (var chat in result.Received)
                {
                    if (chat.Count <= 0 || chat.IsMuted) continue;
                    if (focused && workspace.CurrentRoute == AppRoute.Messages && selected == chat.ChatId) continue;
                    string chatId = chat.ChatId;
                    string? peerId = workspace.ConversationPeerAccountId(chatId);
                    Action<string>? reply = peerId is null ? null : text =>
                    {
                        // A reply action from a previous lock, background state or account must not send.
                        if (IsContentPrivate || !workspace.NotificationsEnabled || !workspace.NotificationShowPreview ||
                            !ReferenceEquals(lifecycle, owner)) return;
                        RequestSendText(peerId, chatId, text, null, 0);
                    };
                    notifications.ShowMessage(chatId, workspace.ConversationDisplayName(chatId), chat.Count, chat.Preview, sound,
                        () => OpenFromNotification(owner, chatId), reply);
                    sound = false;
                }
            }
        }
        RefreshWorkspaceAfterBackgroundChange();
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
        if (Content is PinLockView pin)
        {
            if (!pin.IsConfirmingErase) return false;
            pin.HideEraseConfirmation();
            return true;
        }
        if (clearPrompt is not null) { clearPrompt(); return true; }
        if (operation is not null)
        {
            if (deviceApprovalPage is not null && ReferenceEquals(Content, deviceApprovalPage)) return true;
            if (activeVoiceRecording is not null || activeVoiceReview is not null)
            {
                StopVoiceForNavigation();
                return true;
            }
            if (shell?.ActiveViewer is AttachmentImageView image) image.Close();
            else if (voiceSessionActive || attachmentPreviewActive) operationCancellation?.Cancel();
            else _ = LockAsync();
            return true;
        }
        if (shell is not null)
        {
            if (pinLocked) return false;
            if (!ReferenceEquals(Content, shell)) { ReturnToWorkspace(); return true; }
            return shell.TryBack();
        }
        if (Content is LoginView) return false;
        if (enrollmentBack is { } back)
        {
            back();
            return true;
        }
        if (vault is null || !vault.HasAccount() && !vault.HasPendingDeviceLink())
        {
            BackFromEntryForm();
            return true;
        }
        _ = LockAsync();
        return true;
    }

    private void UpdateServiceAccess()
    {
        shell?.SetServiceAccess(lifecycle is not null,
            lifecycle?.SessionExpiresAtUnixSeconds > DateTimeOffset.UtcNow.ToUnixTimeSeconds(), signInNeeded, deviceRemoved);
        UpdateCallAvailability();
    }

    // The session can only come back through a sign-in, not through a connection.
    private volatile bool signInNeeded;
    private bool deviceRemoved;

    // The service answered and turned this device down, so it is not offline.
    private static bool IsRefusal(Exception ex) => ex is HttpRequestException
    {
        StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
    };

    // A retired or frozen account, or a broken local identity, cannot renew by reconnecting.
    private static bool IsLocalRefusal(Exception ex) =>
        ex is CryptographicException or InvalidDataException or InvalidOperationException;

    private async Task RenewSessionAsync(AccountLifecycle owner)
    {
        bool renewed = false;
        bool networkFailed = false;
        bool atCapacity = false;
        try
        {
            renewed = await owner.RenewSessionAsync().ConfigureAwait(false);
            signInNeeded = !renewed;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Net.WebSockets.WebSocketException or
            OperationCanceledException or ObjectDisposedException or CryptographicException or InvalidDataException or InvalidOperationException)
        {
            networkFailed = ex is HttpRequestException or IOException or System.Net.WebSockets.WebSocketException;
            atCapacity = ex is ServiceBusyException;
            signInNeeded = IsRefusal(ex) || IsLocalRefusal(ex);
            Trace.TraceWarning($"Session renewal failed ({ex.GetType().Name}).");
        }
        if (!Dispatcher.UIThread.CheckAccess())
            Dispatcher.UIThread.Post(() => FinishSessionRenewal(owner, renewed, networkFailed, atCapacity));
        else
            FinishSessionRenewal(owner, renewed, networkFailed, atCapacity);
    }

    private void FinishSessionRenewal(AccountLifecycle owner, bool renewed, bool networkFailed, bool atCapacity)
    {
        if (stopped || stopping || locking is not null || !ReferenceEquals(lifecycle, owner)) return;
        if (networkFailed) shell?.SetConnectionState(false, atCapacity: atCapacity);
        else if (renewed) shell?.SetConnectionState(true);
        UpdateServiceAccess();
        if (!renewed) return;
        ResumeSync();
        UpdateBackgroundDeliveryState();
    }

    private void RequestSignIn()
    {
        if (lifecycle is null || shell is null) return;
        BeginWorkspace(async ct =>
        {
            string? removed = null;
            bool networkFailed = false;
            try { signInNeeded = !await lifecycle.RenewSessionAsync(ct); }
            catch (DeviceRemovedException ex) { signInNeeded = true; removed = ex.Message; }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is HttpRequestException or IOException or System.Net.WebSockets.WebSocketException)
            {
                networkFailed = true;
                shell?.SetConnectionState(false);
            }
            ct.ThrowIfCancellationRequested();
            if (!networkFailed && !signInNeeded)
            {
                deviceRemoved = false;
                shell?.SetDeviceRemoved(false);
                shell?.SetConnectionState(true);
            }
            UpdateServiceAccess();
            ShowShellContent();
            if (networkFailed)
                shell?.ShowOperationError("Couldn't reach YINWYR. Check your connection and try again.");
            else if (removed is null)
                ResumeSync();
            else
            {
                deviceRemoved = true;
                shell?.SetDeviceRemoved(true);
                UpdateServiceAccess();
                shell?.ShowOperationError(removed);
            }
        });
    }

    private void RequestSignOut() => ShowSignOutOptions();

    private void RequestSignOutCore(string? message, bool destroyLocalVault = false)
    {
        if (stopped || operation is not null || locking is not null || vault is null) return;
        suppressAutoOpen = true;
        Begin(ct => SignOutCoreAsync(message, destroyLocalVault, ct));
    }

    private async Task SignOutCoreAsync(string? message, bool destroyLocalVault, CancellationToken ct)
    {
        bool remoteConfirmed = false, saved = true, cleared = true;
        try
        {
            if (lifecycle is not null)
            {
                try { remoteConfirmed = await lifecycle.SignOutAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    ex is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or OperationCanceledException or
                        Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
                {
                    remoteConfirmed = false;
                }
            }
            else vault?.SetStaySignedIn(false);
            ct.ThrowIfCancellationRequested();
            saved = await DisposeWorkspaceAsync();
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (destroyLocalVault)
        {
            // A PIN lockout must clear the local vault even when the normal sign-out was interrupted.
            saved = false;
            Trace.TraceWarning($"Sign-out before PIN lockout cleanup failed ({ex.GetType().Name}).");
        }
        finally
        {
            bool vaultAbsentAfterDestroy = false;
            if (destroyLocalVault)
            {
                // Destroy the local vault and its hardware key, so a copy of the app
                // data taken earlier cannot be reopened to guess the PIN again.
                await CloseWorkspaceForEraseAsync();
                var store = Store();
                cleared = await DestroyLocalAppArtifactsAsync(store);
                vaultAbsentAfterDestroy = store.Presence == VaultPresence.Absent;
            }
            if (!vaultAbsentAfterDestroy) Store().SetSignedOut(true);
            ShowEntry(cleared ? message ?? SignOutResultMessage(saved, remoteConfirmed)
                : "Signed out. Local data could not be fully cleared; clear this app's storage before signing in again.", allowAutoOpen: false);
        }
    }

    internal static string SignOutResultMessage(bool saved, bool remoteConfirmed)
    {
        if (!saved) return "Signed out. A pending local change could not be saved.";
        return remoteConfirmed
            ? "Signed out."
            : "Signed out on this device. The service didn't confirm revocation; this session can remain active until it expires.";
    }

    private async Task ReturnToEntryAsync(string message)
    {
        ClearLinkPage();
        Content = Page("Locking", "", Progress());
        try
        {
            bool saved = await DisposeWorkspaceAsync();
            string result = saved ? message : "Locked. A pending local change could not be saved.";
            ShowEntry(result, allowAutoOpen: false);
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
        SuspendGroupTyping();
        idleTimer.Stop();
        fence.AdvanceGeneration();
        pinLocked = false;
        pinLockView = null;
        pendingChatAfterUnlock = null;
        if (activeCall is not null || incomingCall is not null) BeginCallShutdownAsync(notifyServer: true);
        Content = Page("Locking", "", Progress());
        ApplyPrivacySurfaces(clearExisting: true);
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
            bool saved = await DisposeWorkspaceAsync(keepLockedWake: true);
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
        StopLockedWake();
        await LockAsync();
        stopped = true;
        idleTimer.Stop();
        Content = null;
    }

    private void StopLockedWake()
    {
        var current = lockedWake;
        lockedWake = null;
        current?.Dispose();
    }

    private async Task<bool> DisposeWorkspaceAsync(bool keepLockedWake = false)
    {
        await StopMediaPlaybackAsync().ConfigureAwait(false);
        await EnsureCallShutdownAsync(notifyServer: true).ConfigureAwait(false);
        notifications?.ClearAll();
        pinLocked = false;
        pinLockView = null;
        pendingChatAfterUnlock = null;
        AppLockMode previousLockMode = lockMode;
        bool wantLockedWake = keepLockedWake && previousLockMode == AppLockMode.RequireUnlockKey &&
            !stopped && !stopping && !signInNeeded && shell?.NotificationsEnabled == true;
        lockMode = AppLockMode.Normal;
        sentDrafts.Clear();
        lastTextWrite = Task.CompletedTask;
        if (sessionExpiry is not null) await sessionExpiry;
        sessionExpiry = null;
        // Cancels the wake channel and the running pass now. Awaited below, before the vault closes.
        var closingSync = sync;
        sync = null;
        Task syncStopped = closingSync?.StopAsync() ?? Task.CompletedTask;
        var closingShell = shell;
        var closingLifecycle = lifecycle;
        var closingVault = vault;
        shell = null;
        lifecycle = null;
        vault = null;
        if (!wantLockedWake) StopLockedWake();
        ApplyPrivacySurfaces(clearExisting: true);
        if (wantLockedWake && closingLifecycle is not null)
        {
            StopLockedWake();
            using var wakeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            LockedWakeHandle? created = null;
            created = await closingLifecycle.OpenLockedWakeAsync(
                () => Dispatcher.UIThread.Post(() =>
                {
                    if (!stopped && !stopping && vault is null)
                        notifications?.ShowMessage("", null, 0, null, true, () => { });
                }),
                () => Dispatcher.UIThread.Post(() =>
                {
                    if (created is not null && ReferenceEquals(lockedWake, created))
                    {
                        lockedWake = null;
                        UpdateBackgroundDeliveryState();
                    }
                }),
                wakeTimeout.Token).ConfigureAwait(false);
            if (created is not null)
            {
                if (stopped || stopping || vault is not null) created.Dispose();
                else lockedWake = created;
            }
        }
        bool keepWakeAlive = lockedWake is not null;
        backgroundDelivery?.UpdateBackgroundDelivery(keepWakeAlive, keepWakeAlive, false);
        bool saved = true;
        try
        {
            if (closingShell is not null)
            {
                UnwireMediaEvents(closingShell);
                UnwireCallEvents(closingShell);
                closingShell.LockRequested -= RequestLock;
                closingShell.SignOutRequested -= RequestSignOut;
                closingShell.DeleteAccountRequested -= ShowDeleteAccountConfirmation;
                closingShell.EraseDeviceRequested -= ShowEraseDeviceConfirmation;
                closingShell.ShowAccountNameOnLockScreenRequested -= RequestShowAccountNameOnLockScreen;
                closingShell.SignInRequested -= RequestSignIn;
                closingShell.LinkDeviceRequested -= ShowApproveDeviceLink;
                closingShell.JoinOwnerGroupRequested -= ShowJoinOwnerGroup;
                closingShell.RevokeDeviceRequested -= ShowRevokeDevice;
                closingShell.AddFriendActions = null;
                usedInvite = null;
                closingShell.DeleteUpload = null;
                closingShell.ChatDevicesRequested -= ShowChatDevices;
                closingShell.CompareCodesRequested -= ShowSafetyCodes;
                closingShell.SendTextRequested -= RequestSendText;
                closingShell.ForwardTextRequested -= RequestForwardText;
                closingShell.ForwardAttachmentRequested -= RequestForwardAttachment;
                closingShell.SaveMessageToSavedRequested -= RequestSaveMessageToSaved;
                closingShell.OwnerSyncQueued -= KickOwnerSync;
                closingShell.AttachmentFilesSelected -= RequestAttachmentFiles;
                closingShell.AttachmentClipboardImageSelected -= RequestClipboardImage;
                closingShell.AttachmentPickerRequested -= RequestAndroidAttachmentPicker;
                closingShell.MediaLibraryActionRequested -= RequestMediaLibraryAction;
                closingShell.AttachmentDraftsDiscardRequested -= RequestAttachmentDraftsDiscard;
                closingShell.AndroidClipboardRequested -= RequestAndroidClipboardFiles;
                closingShell.VoiceNoteRequested -= RequestVoiceNote;
                closingShell.VoiceComposerStopRequested -= StopVoiceForNavigation;
                closingShell.VoiceDraftReviewRequested -= RequestVoiceDraftReview;
                closingShell.StickerEntryLoader = null;
                closingShell.StickerActionHandler = null;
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
                closingShell.AttachmentGalleryRequested -= RequestAttachmentGallery;

                closingShell.MediaDraftReviewRequested -= RequestMediaDraftReview;
                closingShell.DraftThumbnailsRequested -= RequestDraftThumbnails;
                closingShell.AttachmentDownloadRequested -= RequestAttachmentDownload;
                closingShell.ExternalAttachmentOpenRequested -= RequestExternalAttachmentOpen;
                closingShell.SendEditRequested -= RequestMessageEdit;
                closingShell.WithdrawRequested -= RequestMessageWithdrawal;
                closingShell.CancelPendingSendRequested -= RequestCancelPendingSend;
                closingShell.RetryPendingSendRequested -= RequestRetryPendingSend;
                closingShell.SendReactionRequested -= RequestSendReaction;
                    closingShell.BlockContactRequested -= ShowBlockContact;
                    closingShell.UnblockContactRequested -= ShowUnblockContact;
                closingShell.LockModeRequested -= RequestLockMode;
                closingShell.ChangePinRequested -= RequestChangePin;
                closingShell.ScreenProtectionRequested -= RequestScreenProtection;
                closingShell.CleanMediaMetadataRequested -= RequestCleanMediaMetadata;
                UnwireGroupAndPresenceShell(closingShell);
                closingShell.EditProfileRequested -= RequestEditProfile;
                closingShell.PickWallpaperPhotoAsync = null;
                closingShell.LocalProfileDisplayNameRequested -= RequestLocalProfileDisplayName;
                closingShell.LocalProfileAvatarRequested -= RequestLocalProfileAvatar;
                closingShell.LocalProfileAvatarRemoveRequested -= RequestLocalProfileAvatarRemoval;
                closingShell.FindableRequested -= RequestFindable;
                closingShell.DownloadVerificationRequested -= RequestDownloadVerification;
                closingShell.NotificationSettingsChanged -= UpdateBackgroundDeliveryState;
                closingShell.RequestNotificationPermission = null;
                closingShell.OpenNotificationSettings = null;
                saved = await closingShell.CloseLocalWorkspaceAsync();
            }
        }
        finally
        {
            try { await syncStopped; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Trace.TraceWarning($"Sync stopped with {ex.GetType().Name}."); }
            if (closingSync is not null) await closingSync.DisposeAsync();
            if (closingLifecycle is not null) await closingLifecycle.DisposeAsync();
            else closingVault?.Dispose();
        }
        return saved;
    }

    private Task<string> RequestPassphraseAsync(string purpose, CancellationToken ct) =>
        PromptForPassphraseAsync(
            purpose == "vault" ? "Unlock" : "Confirm account change",
            purpose == "vault" ? "Enter your password." : "Enter your password to continue.",
            ct);

    private Task<string> ConfirmNewPassphraseAsync(CancellationToken ct) =>
        Dispatcher.UIThread.InvokeAsync(() => ShowPassphraseSetupAsync(ct));

    private async Task<string> ShowPassphraseSetupAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (stopped || stopping || locking is not null || clearPrompt is not null)
            throw new OperationCanceledException();

        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new PasswordInput("Password", AccountPassword.MaxLength, "Password", "password", showLabel: true);
        var confirm = new PasswordInput("Confirm password", AccountPassword.MaxLength, "Confirm password", "password confirmation", showLabel: true);
        var error = ErrorNote();
        var submit = Primary("Continue");
        var cancel = Link("Cancel");
        var panel = Page("Set password",
            "Used to unlock chats and approve device changes. Fingerprint stays off.",
            first, confirm, error, submit, cancel);

        void ClearInputs()
        {
            first.Clear();
            confirm.Clear();
            panel.IsVisible = false;
        }

        void CancelInput()
        {
            ClearInputs();
            result.TrySetCanceled(ct.IsCancellationRequested ? ct : new CancellationToken(true));
        }

        if (!EnterSensitiveSurface(requireProtection: true))
            throw new ScreenProtectionException();
        clearPrompt = CancelInput;
        void Submit()
        {
            if (ct.IsCancellationRequested) { CancelInput(); return; }
            string candidate = first.Text;
            string repeated = confirm.Text;
            AccountPasswordCheck check = AccountPassword.Validate(candidate);
            if (!check.IsValid)
            {
                error.Text = check.ErrorMessage ?? "Use at least 8 characters.";
                first.FocusInput();
                return;
            }
            if (!string.Equals(candidate, repeated, StringComparison.Ordinal))
            {
                error.Text = "Passwords don't match.";
                confirm.FocusInput();
                return;
            }
            ClearInputs();
            result.TrySetResult(candidate);
        }
        submit.Click += (_, _) => Submit();
        cancel.Click += (_, _) => CancelInput();
        first.OnKeyDown(Key.Enter, () => confirm.FocusInput());
        confirm.OnKeyDown(Key.Enter, Submit);
        first.OnKeyDown(Key.Escape, CancelInput);
        confirm.OnKeyDown(Key.Escape, CancelInput);

        using (ct.Register(() => Dispatcher.UIThread.Post(CancelInput)))
        {
            Content = panel;
            Dispatcher.UIThread.Post(() => first.FocusInput(), DispatcherPriority.Loaded);
            Touch();
            try { return await result.Task; }
            finally
            {
                ClearInputs();
                clearPrompt = null;
                if (ReferenceEquals(Content, panel)) Content = Page("Please wait", "", Progress(), LinkCancel());
                LeaveSensitiveSurface();
            }
        }
    }

    private Task<string> PromptForPassphraseAsync(string title, string description, CancellationToken ct) =>
        Dispatcher.UIThread.InvokeAsync(() => ShowPassphrasePromptAsync(title, description, ct));

    private async Task<string> ShowPassphrasePromptAsync(string title, string description, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (stopped || stopping || locking is not null || clearPrompt is not null)
            throw new OperationCanceledException();

        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new PasswordInput("Password", AccountPassword.MaxLength, "Password", "password", showLabel: true);
        var error = ErrorNote();
        var submit = Primary("Continue");
        var cancel = Link("Cancel");
        var panel = Page(title, description, input, error, submit, cancel);

        void ClearInput()
        {
            input.Clear();
            panel.IsVisible = false;
        }

        void CancelInput()
        {
            ClearInput();
            result.TrySetCanceled(ct.IsCancellationRequested ? ct : new CancellationToken(true));
        }

        if (!EnterSensitiveSurface(requireProtection: true))
            throw new ScreenProtectionException();
        clearPrompt = CancelInput;
        void Submit()
        {
            if (ct.IsCancellationRequested) { CancelInput(); return; }
            string value = input.Text;
            input.Clear();
            if (!AccountPassword.Validate(value).IsValid)
            {
                error.Text = "Incorrect password.";
                input.FocusInput();
                return;
            }
            result.TrySetResult(value);
        }
        submit.Click += (_, _) => Submit();
        cancel.Click += (_, _) => CancelInput();
        input.OnKeyDown(Key.Enter, Submit);
        input.OnKeyDown(Key.Escape, CancelInput);

        using (ct.Register(() => Dispatcher.UIThread.Post(CancelInput)))
        {
            Content = panel;
            Dispatcher.UIThread.Post(() => input.FocusInput(), DispatcherPriority.Loaded);
            Touch();
            try { return await result.Task; }
            finally
            {
                ClearInput();
                clearPrompt = null;
                if (ReferenceEquals(Content, panel)) Content = Page("Please wait", "", Progress(), LinkCancel());
                LeaveSensitiveSurface();
            }
        }
    }

    private async Task<bool> ConfirmRecoveryAsync(string record, CancellationToken ct)
    {
#if DEBUG
        if (debugHooks?.AutoConfirmRecovery == true) return true;
#endif
        await Dispatcher.UIThread.InvokeAsync(() => ShowKeyAsync("Save your recovery key",
            "Use it to reset your password or recover your account. It won't be shown again.", "recovery key", record, ct));
        return true;
    }

    private async Task CopySensitiveTextAsync(string text)
    {
        if (sensitiveClipboard is not null)
        {
            await sensitiveClipboard.SetSensitiveTextAsync(text);
            return;
        }
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) throw new InvalidOperationException("Clipboard is unavailable.");
        await clipboard.SetTextAsync(text);
    }

    private async Task ClearOwnedSensitiveClipboardAsync()
    {
        if (sensitiveClipboard is null) return;
        try { await sensitiveClipboard.ClearIfCurrentAsync(); }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Sensitive clipboard cleanup skipped ({ex.GetType().Name}).");
        }
    }

    // Returns once the person says the key is saved. Leaving the page any other way cancels.
    private async Task ShowKeyAsync(string title, string description, string name, string record, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (stopped || stopping || locking is not null || clearPrompt is not null)
            throw new OperationCanceledException();

        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = new TextBox
        {
            Text = record,
            IsReadOnly = true,
            IsUndoEnabled = false,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = MonoFont,
            FontSize = 14,
            MinHeight = 68,
            MaxHeight = 180
        };
        key.Classes.Add("login");
        AutomationProperties.SetName(key, char.ToUpperInvariant(name[0]) + name[1..]);

        var copy = new Button { Content = $"Copy {name}", HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 44 };
        copy.Classes.Add("secondary");
        var warning = Note("Copying puts this key on the clipboard, where other apps and sync tools can keep their own copy. Paste it somewhere safe, then clear the clipboard.");
        warning.Foreground = Palette.WarningText;
        var status = Note("");
        status.IsVisible = false;
        copy.Click += async (_, _) =>
        {
            try
            {
                await CopySensitiveTextAsync(record);
                copy.Content = "Copied";
                status.Text = "Copied to clipboard. Clear it after pasting.";
            }
            catch (Exception ex) when (ClipboardText.IsFailure(ex))
            {
                status.Text = "Couldn't copy automatically. Select the key and copy it yourself.";
            }
            status.IsVisible = true;
        };

        var saved = ConfirmCheck($"I saved my {name} somewhere safe.");
        var proceed = Primary("Continue");
        proceed.IsEnabled = false;
        saved.IsCheckedChanged += (_, _) => proceed.IsEnabled = saved.IsChecked == true;
        var cancel = Link("Cancel");
        var panel = Page(title, description, key, copy, warning, status, saved, proceed, cancel);

        void Clear()
        {
            key.Text = "";
            saved.IsChecked = false;
            status.Text = "";
            _ = ClearOwnedSensitiveClipboardAsync();
        }

        void Cancel()
        {
            Clear();
            result.TrySetCanceled(ct.IsCancellationRequested ? ct : new CancellationToken(true));
        }

        if (!EnterSensitiveSurface(requireProtection: true))
        {
            Clear();
            throw new ScreenProtectionException();
        }
        clearPrompt = Cancel;
        proceed.Click += (_, _) =>
        {
            Clear();
            result.TrySetResult();
        };
        cancel.Click += (_, _) => Cancel();
        key.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { Cancel(); e.Handled = true; }
        };

        using var registration = ct.Register(() => Dispatcher.UIThread.Post(Cancel));
        Content = panel;
        Touch();
        key.Focus();
        key.SelectAll();
        try { await result.Task; }
        finally
        {
            Clear();
            clearPrompt = null;
            if (ReferenceEquals(Content, panel)) Content = Page("Please wait", "", Progress(), LinkCancel());
            LeaveSensitiveSurface();
        }
    }

    internal static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Menlo, Droid Sans Mono, monospace");

    internal static Control Page(string title, string detail, params Control[] controls)
    {
        var heading = Note(title);
        heading.FontSize = 26;
        heading.LineHeight = 32;
        heading.FontWeight = FontWeight.SemiBold;
        heading.Foreground = Palette.Primary;
        var stack = new StackPanel
        {
            MaxWidth = 400, Spacing = 16, Margin = new Thickness(24, 28, 24, 32),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new WolfMark { Width = 44, Height = 44, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 4) },
                heading
            }
        };
        if (!string.IsNullOrWhiteSpace(detail))
        {
            var subtitle = Note(detail);
            subtitle.Margin = new Thickness(0, -8, 0, 4);
            stack.Children.Add(subtitle);
        }
        foreach (var control in controls) stack.Children.Add(control);
        UiTextScale.Apply(stack, UiTextScale.Current);
        return new ScrollViewer
        {
            Background = Palette.Canvas,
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
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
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
        label.Margin = new Thickness(0, 2, 0, 0);
        label.VerticalAlignment = VerticalAlignment.Center;
        var check = new CheckBox
        {
            Content = label, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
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
        bool isBack = string.Equals(text, "Back", StringComparison.Ordinal);
        var button = new Button
        {
            Content = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            MinWidth = isBack ? 136 : 96,
            MinHeight = OperatingSystem.IsAndroid() ? 46 : 44,
            Padding = new Thickness(isBack ? 24 : 14, 10)
        };
        button.Classes.Add("link");
        return button;
    }
}
