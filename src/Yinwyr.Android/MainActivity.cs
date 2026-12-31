using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Avalonia.Android;
using Avalonia.Controls;
using Yinwyr.Calls;
using Yinwyr.Core;
using Yinwyr.Views;

namespace Yinwyr.Android;

[Activity(Label = AndroidApp.AppLabel, Icon = "@mipmap/app_icon", MainLauncher = true, Exported = true,
    LaunchMode = LaunchMode.SingleTask,
    Theme = "@style/YinwyrTheme",
    // Keep resize, font/display-size and locale changes in place. Recreating the activity
    // would lock the vault and lose focus, caret and scroll position.
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize |
        ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.Density |
        ConfigChanges.FontScale | ConfigChanges.Locale | ConfigChanges.LayoutDirection |
        ConfigChanges.UiMode | ConfigChanges.KeyboardHidden)]
public partial class MainActivity : AvaloniaMainActivity, IBackgroundDelivery
{
    private const int MicrophoneRequest = 7421;
    private const int NotificationRequest = 7422;
    private const int MediaRequest = 7423;
    private const int CameraRequest = 7424;
    private TaskCompletionSource<bool>? microphonePermission;
    private TaskCompletionSource<bool>? notificationPermission;
    private TaskCompletionSource<bool>? mediaPermission;
    private TaskCompletionSource<bool>? cameraPermission;
    private AndroidQrScanner? qrScanner;
    private AndroidNotificationPresenter? notificationPresenter;
    private AndroidSensitiveClipboard? sensitiveClipboard;
    private global::Android.Net.ConnectivityManager? connectivityManager;
    private global::Android.Net.ConnectivityManager.NetworkCallback? networkCallback;
    private PlatformLockReceiver? platformLockReceiver;
    private AccountHost? host;
    private Func<LoginView, Control>? configureMobile;
    private TopLevel? backRoot;
    private bool resumed;
    private string? pendingNotificationChat;
    private string? pendingCallAction;
    private string? pendingCallChatId;
    private string? pendingCallToken;

    public bool RequiresNotificationPermission => OperatingSystem.IsAndroidVersionAtLeast(33);

    public bool HasNotificationPermission
    {
        get
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
                CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
                return false;
            return GetSystemService(NotificationService) is NotificationManager manager &&
                manager.AreNotificationsEnabled();
        }
    }

    internal Task<bool> RequestMicrophoneAccessAsync(CancellationToken ct)
    {
        if (Looper.MyLooper() != Looper.MainLooper)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            RunOnUiThread(() => { _ = CompleteMicrophoneAccessAsync(completion, ct); });
            return completion.Task;
        }
        return RequestMicrophoneAccessCoreAsync(ct);
    }

    private async Task CompleteMicrophoneAccessAsync(TaskCompletionSource<bool> completion, CancellationToken ct)
    {
        try { completion.TrySetResult(await RequestMicrophoneAccessCoreAsync(ct)); }
        catch (System.OperationCanceledException) { completion.TrySetCanceled(ct); }
        catch (Exception ex) { completion.TrySetException(ex); }
    }

    private async Task<bool> RequestMicrophoneAccessCoreAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const string permission = global::Android.Manifest.Permission.RecordAudio;
        if (CheckSelfPermission(permission) == Permission.Granted) return true;
        if (microphonePermission is not null) return false;
        var request = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        microphonePermission = request;
        using var registration = ct.Register(() => request.TrySetCanceled(ct));
        try
        {
            RequestPermissions([permission], MicrophoneRequest);
            return await request.Task;
        }
        catch (Java.Lang.Exception ex)
        {
            if (ReferenceEquals(microphonePermission, request)) microphonePermission = null;
            throw new IOException("Couldn't request microphone access.", ex);
        }
    }

    public async Task<bool> RequestNotificationPermissionAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        AndroidNotificationPresenter.EnsureChannels(this);
        if (!OperatingSystem.IsAndroidVersionAtLeast(33)) return HasNotificationPermission;
        const string permission = global::Android.Manifest.Permission.PostNotifications;
        if (CheckSelfPermission(permission) == Permission.Granted) return HasNotificationPermission;
        if (notificationPermission is not null) return false;
        var request = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        notificationPermission = request;
        using var registration = ct.Register(() => request.TrySetCanceled(ct));
        try
        {
            RequestPermissions([permission], NotificationRequest);
            return await request.Task && HasNotificationPermission;
        }
        catch (Java.Lang.Exception ex)
        {
            if (ReferenceEquals(notificationPermission, request)) notificationPermission = null;
            throw new IOException("Couldn't request notification access.", ex);
        }
    }

    internal bool HasCameraPermission() =>
        CheckSelfPermission(global::Android.Manifest.Permission.Camera) == Permission.Granted;

    internal Task<bool> RequestCameraPermissionAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<bool>(ct);
        if (Looper.MyLooper() != Looper.MainLooper)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            RunOnUiThread(() => { _ = CompleteCameraAccessAsync(completion, ct); });
            return completion.Task;
        }
        return RequestCameraAccessCoreAsync(ct);
    }

    private async Task CompleteCameraAccessAsync(TaskCompletionSource<bool> completion, CancellationToken ct)
    {
        try { completion.TrySetResult(await RequestCameraAccessCoreAsync(ct)); }
        catch (System.OperationCanceledException) { completion.TrySetCanceled(ct); }
        catch (Exception ex) { completion.TrySetException(ex); }
    }

    private async Task<bool> RequestCameraAccessCoreAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const string permission = global::Android.Manifest.Permission.Camera;
        if (CheckSelfPermission(permission) == Permission.Granted) return true;
        if (cameraPermission is not null) return false;
        var request = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        cameraPermission = request;
        using var registration = ct.Register(() => request.TrySetCanceled(ct));
        try
        {
            RequestPermissions([permission], CameraRequest);
            return await request.Task;
        }
        catch (Java.Lang.Exception)
        {
            if (ReferenceEquals(cameraPermission, request)) cameraPermission = null;
            return false;
        }
    }

    private async Task<string?> ScanQrWithCameraAsync(CancellationToken ct)
    {
        if (!await RequestCameraPermissionAsync(ct))
            throw new UnauthorizedAccessException("Camera permission is off. Allow it in system settings or enter the 10-character code.");
        qrScanner ??= new AndroidQrScanner(this, RequestCameraPermissionAsync);
        return await qrScanner.ScanAsync(ct);
    }

    internal bool HasImageAccess()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            if (CheckSelfPermission("android.permission.READ_MEDIA_IMAGES") == Permission.Granted) return true;
            return OperatingSystem.IsAndroidVersionAtLeast(34) &&
                CheckSelfPermission("android.permission.READ_MEDIA_VISUAL_USER_SELECTED") == Permission.Granted;
        }
        return CheckSelfPermission("android.permission.READ_EXTERNAL_STORAGE") == Permission.Granted;
    }

    internal bool HasVideoAccess()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            if (CheckSelfPermission("android.permission.READ_MEDIA_VIDEO") == Permission.Granted) return true;
            return OperatingSystem.IsAndroidVersionAtLeast(34) &&
                CheckSelfPermission("android.permission.READ_MEDIA_VISUAL_USER_SELECTED") == Permission.Granted;
        }
        return CheckSelfPermission("android.permission.READ_EXTERNAL_STORAGE") == Permission.Granted;
    }

    internal bool HasFullMediaAccess()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            return CheckSelfPermission("android.permission.READ_MEDIA_IMAGES") == Permission.Granted &&
                CheckSelfPermission("android.permission.READ_MEDIA_VIDEO") == Permission.Granted;
        return CheckSelfPermission("android.permission.READ_EXTERNAL_STORAGE") == Permission.Granted;
    }

    internal bool HasMediaAccess() => HasImageAccess() || HasVideoAccess();
    internal bool IsLimitedMediaAccess => HasMediaAccess() && !HasFullMediaAccess();

    internal Task<bool> RequestMediaAccessAsync(CancellationToken ct) => RequestMediaAccessAsync(ct, false);
    internal Task<bool> RequestMoreMediaAccessAsync(CancellationToken ct) => RequestMediaAccessAsync(ct, true);

    private async Task<bool> RequestMediaAccessAsync(CancellationToken ct, bool requestAgain)
    {
        ct.ThrowIfCancellationRequested();
        if (!requestAgain && HasMediaAccess()) return true;
        if (mediaPermission is not null) return false;
        var request = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        mediaPermission = request;
        using var registration = ct.Register(() => request.TrySetCanceled(ct));
        try
        {
            string[] permissions = OperatingSystem.IsAndroidVersionAtLeast(34)
                ? ["android.permission.READ_MEDIA_IMAGES", "android.permission.READ_MEDIA_VIDEO",
                    "android.permission.READ_MEDIA_VISUAL_USER_SELECTED"]
                : OperatingSystem.IsAndroidVersionAtLeast(33)
                    ? ["android.permission.READ_MEDIA_IMAGES", "android.permission.READ_MEDIA_VIDEO"]
                    : ["android.permission.READ_EXTERNAL_STORAGE"];
            RequestPermissions(permissions, MediaRequest);
            await request.Task;
            return HasMediaAccess();
        }
        catch (Java.Lang.Exception ex)
        {
            throw new IOException("Couldn't request photo access.", ex);
        }
        finally
        {
            if (ReferenceEquals(mediaPermission, request)) mediaPermission = null;
        }
    }

    public void OpenNotificationSettings()
    {
        try
        {
            var intent = new Intent(global::Android.Provider.Settings.ActionAppNotificationSettings);
            intent.PutExtra(global::Android.Provider.Settings.ExtraAppPackage, PackageName);
            intent.AddFlags(ActivityFlags.NewTask);
            StartActivity(intent);
        }
        catch (ActivityNotFoundException)
        {
            var details = new Intent(global::Android.Provider.Settings.ActionApplicationDetailsSettings,
                global::Android.Net.Uri.Parse("package:" + PackageName));
            details.AddFlags(ActivityFlags.NewTask);
            StartActivity(details);
        }
    }

    public void UpdateBackgroundDelivery(bool sessionActive, bool notificationsEnabled, bool keepSyncingWhenLocked)
    {
        if (Looper.MyLooper() != Looper.MainLooper)
        {
            RunOnUiThread(() => UpdateBackgroundDelivery(sessionActive, notificationsEnabled, keepSyncingWhenLocked));
            return;
        }
        if (!sessionActive)
        {
            notificationPresenter?.SetContentHidden(true);
            StopBackgroundService();
            return;
        }
        if (notificationsEnabled || keepSyncingWhenLocked) StartBackgroundService();
        else StopBackgroundService();

        if (!string.IsNullOrEmpty(pendingNotificationChat) && host is not null)
        {
            string chat = pendingNotificationChat!;
            pendingNotificationChat = null;
            host.OpenPendingChat(chat);
        }
    }

    private Task RunOnUiThreadAsync(Action action)
    {
        if (Looper.MyLooper() == Looper.MainLooper)
        {
            try { action(); return Task.CompletedTask; }
            catch (Exception ex) { return Task.FromException(ex); }
        }
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            try { action(); completion.TrySetResult(true); }
            catch (Exception ex) { completion.TrySetException(ex); }
        });
        return completion.Task;
    }

    internal bool SetScreenProtection(bool enabled)
    {
        if (Looper.MyLooper() != Looper.MainLooper || Window is not { } window) return false;
        if (enabled) window.AddFlags(WindowManagerFlags.Secure);
        else window.ClearFlags(WindowManagerFlags.Secure);
        return window.Attributes is { } attributes && attributes.Flags.HasFlag(WindowManagerFlags.Secure) == enabled;
    }

    internal Task StartCallForegroundServiceAsync(CancellationToken ct) =>
        RunOnUiThreadAsync(() =>
        {
            try
            {
                var intent = new Intent(this, typeof(AndroidCallService));
                if (host?.ActiveCallDisplayName is { Length: > 0 } caller)
                    intent.PutExtra(AndroidCallService.CallerExtra, caller);
                if (host?.ActiveCallToken is { Length: > 0 } callToken)
                    intent.PutExtra(AndroidNotificationPresenter.CallTokenExtra, callToken);
                StartForegroundService(intent);
            }
            catch (Java.Lang.Exception ex) { throw new IOException("Call audio service could not start.", ex); }
        }).WaitAsync(ct);

    internal Task StopCallForegroundServiceAsync() =>
        RunOnUiThreadAsync(() =>
        {
            try
            {
                AndroidCallService.Current?.StopSelf();
                StopService(new Intent(this, typeof(AndroidCallService)));
            }
            catch (Java.Lang.Exception ex)
            {
                global::Android.Util.Log.Warn("Yinwyr", "Call audio service could not stop: " + ex.GetType().Name);
            }
        });
    private void StartBackgroundService()
    {
        try
        {
            StartForegroundService(new Intent(this, typeof(AndroidInboxService)));
        }
        catch (Java.Lang.Exception ex)
        {
            global::Android.Util.Log.Warn("Yinwyr", "Background connection could not start: " + ex.GetType().Name);
        }
    }

    private void StopBackgroundService()
    {
        try { StopService(new Intent(this, typeof(AndroidInboxService))); }
        catch (Java.Lang.Exception ex)
        {
            global::Android.Util.Log.Warn("Yinwyr", "Background connection could not stop: " + ex.GetType().Name);
        }
    }

    internal void HandleCallActionFromPlatform(string action, string? chatId, string? callToken = null)
    {
        if (Looper.MyLooper() != Looper.MainLooper)
        {
            RunOnUiThread(() => HandleCallActionFromPlatform(action, chatId, callToken));
            return;
        }
        if (action != CallNotificationActions.Accept && pendingCallAction == CallNotificationActions.Accept)
        {
            pendingCallAction = null;
            pendingCallChatId = null;
            pendingCallToken = null;
        }
        if (action == CallNotificationActions.Accept && !CanAcceptFromPlatform())
        {
            // Keep the tap until the next unlocked foreground moment; the host
            // revalidates that the exact call is still pending before accepting it.
            pendingCallAction = action;
            pendingCallChatId = chatId;
            pendingCallToken = callToken;
            return;
        }
        if (host is not null)
        {
            host.HandleCallNotificationAction(action, chatId, callToken);
            return;
        }
        pendingCallAction = action;
        pendingCallChatId = chatId;
        pendingCallToken = callToken;
    }

    private void DeliverPendingCallAction()
    {
        if (pendingCallAction is not { } action || host is null) return;
        if (action == CallNotificationActions.Accept && !CanAcceptFromPlatform()) return;
        string? chatId = pendingCallChatId;
        string? callToken = pendingCallToken;
        pendingCallAction = null;
        pendingCallChatId = null;
        pendingCallToken = null;
        host.HandleCallNotificationAction(action, chatId, callToken);
    }

    internal void OnNotificationContentVisible()
    {
        if (Looper.MyLooper() != Looper.MainLooper)
        {
            RunOnUiThread(OnNotificationContentVisible);
            return;
        }
        new Handler(Looper.MainLooper!).Post(DeliverPendingCallAction);
    }

    private bool CanAcceptFromPlatform() =>
        resumed && !AndroidNotificationPresenter.IsContentHidden && !IsDeviceLocked();

    private bool IsDeviceLocked()
    {
        if (GetSystemService(KeyguardService) is not KeyguardManager keyguard ||
            keyguard.IsDeviceLocked || keyguard.IsKeyguardLocked)
            return true;
        return GetSystemService(PowerService) is not PowerManager power || !power.IsInteractive;
    }

    private void SyncPlatformLockState()
    {
        if (host is null) return;
        if (IsDeviceLocked()) host.HandleSystemLock();
        else host.HandleSystemUnlock();
    }

    private void RegisterPlatformPrivacyMonitoring()
    {
        try
        {
            var filter = new IntentFilter();
            filter.AddAction(Intent.ActionScreenOff);
            filter.AddAction(Intent.ActionScreenOn);
            filter.AddAction(Intent.ActionUserPresent);
            platformLockReceiver = new PlatformLockReceiver(() => RunOnUiThread(SyncPlatformLockState));
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                RegisterReceiver(platformLockReceiver, filter, ReceiverFlags.NotExported);
            else
                RegisterReceiver(platformLockReceiver, filter);
        }
        catch (Java.Lang.Exception ex)
        {
            platformLockReceiver?.Dispose();
            platformLockReceiver = null;
            global::Android.Util.Log.Warn("Yinwyr", "Lock state monitoring unavailable: " + ex.GetType().Name);
        }
    }

    private void UnregisterPlatformPrivacyMonitoring()
    {
        if (platformLockReceiver is null) return;
        try { UnregisterReceiver(platformLockReceiver); }
        catch (Java.Lang.Exception) { }
        platformLockReceiver.Dispose();
        platformLockReceiver = null;
    }

    internal static void OpenCallAction(Context context, string action, string? chatId, string? callToken = null)
    {
        var intent = new Intent(context, typeof(MainActivity));
        intent.SetAction(action);
        if (!string.IsNullOrEmpty(chatId)) intent.PutExtra(AndroidNotificationPresenter.ChatExtra, chatId);
        if (!string.IsNullOrEmpty(callToken)) intent.PutExtra(AndroidNotificationPresenter.CallTokenExtra, callToken);
        AndroidNotificationPresenter.MarkNotificationLaunch(intent);
        intent.SetFlags(ActivityFlags.SingleTop);
        context.StartActivity(intent);
    }

    internal void UpdateCallNotificationMuted(bool muted)
    {
        try
        {
            var intent = new Intent(this, typeof(AndroidCallService));
            intent.SetAction(AndroidCallService.ActionSetMuted);
            intent.PutExtra(AndroidCallService.MutedExtra, muted);
            StartService(intent);
        }
        catch (Java.Lang.Exception ex)
        {
            global::Android.Util.Log.Warn("Yinwyr", "Call notification could not update: " + ex.GetType().Name);
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == MicrophoneRequest)
        {
            var request = microphonePermission;
            microphonePermission = null;
            request?.TrySetResult(grantResults.Length == 1 && grantResults[0] == Permission.Granted);
            return;
        }
        if (requestCode == NotificationRequest)
        {
            var request = notificationPermission;
            notificationPermission = null;
            request?.TrySetResult(grantResults.Length == 1 && grantResults[0] == Permission.Granted);
            return;
        }
        if (requestCode == MediaRequest)
        {
            var request = mediaPermission;
            mediaPermission = null;
            request?.TrySetResult(true);
            return;
        }
        if (requestCode == CameraRequest)
        {
            var request = cameraPermission;
            cameraPermission = null;
            request?.TrySetResult(grantResults.Length == 1 && grantResults[0] == Permission.Granted);
        }
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        using var trace = new AndroidTraceScope("YINWYR activity create");
#if DEBUG && YINWYR_LOCAL_WORKER && !YINWYR_PERFORMANCE_TRACE
        long started = SystemClock.UptimeMillis();
        App.RecordStartup = stage => global::Android.Util.Log.Info("YinwyrStartup",
            $"{stage} elapsed={SystemClock.UptimeMillis() - started}");
        App.RecordStartup("activity-create");
#endif
#if YINWYR_PERFORMANCE_TRACE
        App.RecordStartup?.Invoke("activity-create");
#endif
        // Let content draw into the camera cutout instead of letterboxing it.
        if (Window?.Attributes is { } attributes)
        {
            attributes.LayoutInDisplayCutoutMode = LayoutInDisplayCutoutMode.Always;
            Window.Attributes = attributes;
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) SetRecentsScreenshotEnabled(false);
        AndroidCallActions.Attach(this);
        if (Intent is { } launch && IsNotificationLaunch(launch))
        {
            if (AndroidCallActions.IsCallAction(launch.Action))
            {
                pendingCallAction = launch.Action;
                pendingCallChatId = TakeNotificationChat(launch);
                pendingCallToken = launch.GetStringExtra(AndroidNotificationPresenter.CallTokenExtra);
                launch.RemoveExtra(AndroidNotificationPresenter.CallTokenExtra);
            }
            else
                pendingNotificationChat = TakeNotificationChat(launch) ?? pendingNotificationChat;
        }
        configureMobile = login =>
        {
            login.EntryActionsReady += ScheduleFullyDrawn;
            notificationPresenter ??= new AndroidNotificationPresenter(this);
            sensitiveClipboard ??= new AndroidSensitiveClipboard(this);
#if DEBUG && YINWYR_LOCAL_WORKER
            host = CreateLocalWorkerHost(login);
#else
            host = new AccountHost(login, Path.Combine(FilesDir!.AbsolutePath, "account"),
                AccountServiceConfiguration.Origin,
                purpose => new AndroidVaultPrompt(this, new AndroidVaultKeyProtector("yinwyr_" + purpose + "_v2")),
                true, new AndroidVoiceNoteAudio(this), ReadClipboardFileUris,
                notifications: notificationPresenter, backgroundDelivery: this,
                deviceKeyProtector: () => new AndroidDeviceKeyProtector(),
                antiClusterKeyProtector: () => new AndroidDeviceKeyProtector("yinwyr_anticluster_v1", requireUnlockedDevice: false),
                isForeground: () => resumed,
                mediaPlaybackHost: new AndroidMediaPlaybackHost(this), mediaLibrary: new AndroidMediaLibrary(this), videoPlaybackHost: new AndroidVideoPlaybackHost(this),
                callMediaFactory: (lifecycle, call) => new CallMediaSession(lifecycle, call, () => new AndroidCallAudio(this)),
                applyScreenProtection: SetScreenProtection,
                sensitiveClipboard: sensitiveClipboard,
                androidGallerySave: (name, kind, bytes, ct, stillAuthorized, commitGate) => AndroidMediaExport.SaveAsync(this, name, kind, bytes, ct, stillAuthorized, commitGate),
                attachmentOpenDirectory: Path.Combine(CacheDir!.AbsolutePath, "open-attachments"),
                openAttachmentFile: (path, mime, name) => AttachmentFileProvider.Open(this, path, mime, name),
                revokeAttachmentOpen: AttachmentFileProvider.RevokeOnExpiry(this),
                verifyDevice: (reason, ct) => AndroidDeviceVerifier.VerifyAsync(this, reason, ct),
                erasePlatformArtifacts: EraseAndroidArtifactsAsync,
                scanQrCamera: ScanQrWithCameraAsync);
#endif
            var current = host;
            current.PropertyChanged += (_, e) =>
            {
                if (e.Property == ContentControl.ContentProperty) ScheduleFullyDrawn();
            };
            current.AttachedToVisualTree += async (_, _) =>
            {
                ScheduleFullyDrawn();
                if (backRoot is not null) backRoot.BackRequested -= OnBackRequested;
                backRoot = TopLevel.GetTopLevel(current);
                if (backRoot is not null) backRoot.BackRequested += OnBackRequested;
                await current.ShowWelcomeOnceAsync(FilesDir!.AbsolutePath, !global::Android.Animation.ValueAnimator.AreAnimatorsEnabled());
            };
            return host;
        };
        App.ConfigureMobile = configureMobile;
        using (new AndroidTraceScope("YINWYR activity base create"))
            base.OnCreate(savedInstanceState);
#if (DEBUG && YINWYR_LOCAL_WORKER) || YINWYR_PERFORMANCE_TRACE
        App.RecordStartup?.Invoke("activity-created");
#endif
        Window?.SetSoftInputMode(SoftInput.AdjustResize);
        // Android 15 no longer makes the window smaller for the keyboard, so the text being typed would sit behind it.
        if (OperatingSystem.IsAndroidVersionAtLeast(35))
            FindViewById(global::Android.Resource.Id.Content)?.SetOnApplyWindowInsetsListener(new KeyboardRoom());
        using (new AndroidTraceScope("YINWYR activity monitors"))
        {
            RegisterNetworkMonitoring();
            RegisterPlatformPrivacyMonitoring();
        }
        _ = Task.Run(() => AndroidMediaExport.ReconcilePendingOnce(this));
        DeliverPendingCallAction();
    }

#if DEBUG && YINWYR_LOCAL_WORKER
    private AccountHost CreateLocalWorkerHost(LoginView login)
    {
#if YINWYR_STAGING_PROFILE
        string directory = Path.Combine(FilesDir!.AbsolutePath, "local-staging");
        var stagingEndpoint = AndroidStagingEndpoint();
        string stagingKey = AndroidStagingKey();
        string witnessFile = Path.Combine(directory, "witness.key");
        var (stagingSeed, stagingPublicKey) = LoadOrCreateStagingWitness(witnessFile);
        var profile = new LocalWorkerProfile(directory, stagingEndpoint, stagingSeed, stagingPublicKey,
            stagingEndpoint, stagingKey, deviceLocalTestProtection: true);
#else
        string directory = Path.Combine(FilesDir!.AbsolutePath, "local-worker");
        string witnessFile = Path.Combine(directory, "witness.key");
        LocalWorkerProfile? profile = null;
        if (File.Exists(witnessFile))
        {
            var (seed, publicKey) = LocalWorkerProfile.ReadWitnessKeys(witnessFile);
            profile = new LocalWorkerProfile(directory, LocalWorkerProfile.LoopbackEndpoint, seed, publicKey);
        }
#endif

        AccountAvailability.SetDebugOverride(profile is not null);
        return new AccountHost(login, Path.Combine(directory, "account"),
            profile?.ServiceOrigin,
            _ => null, platformReady: true, new AndroidVoiceNoteAudio(this), ReadClipboardFileUris,
            notifications: notificationPresenter, backgroundDelivery: this,
            deviceKeyProtector: () => new AndroidDeviceKeyProtector(),
            isForeground: () => resumed,
            mediaPlaybackHost: new AndroidMediaPlaybackHost(this), mediaLibrary: new AndroidMediaLibrary(this), videoPlaybackHost: new AndroidVideoPlaybackHost(this),
            callMediaFactory: (lifecycle, call) => new CallMediaSession(lifecycle, call, () => new AndroidCallAudio(this)),
            applyScreenProtection: SetScreenProtection,
            sensitiveClipboard: sensitiveClipboard,
            androidGallerySave: (name, kind, bytes, ct, stillAuthorized, commitGate) => AndroidMediaExport.SaveAsync(this, name, kind, bytes, ct, stillAuthorized, commitGate),
            attachmentOpenDirectory: Path.Combine(CacheDir!.AbsolutePath, "open-attachments"),
            openAttachmentFile: (path, mime, name) => AttachmentFileProvider.Open(this, path, mime, name),
            revokeAttachmentOpen: AttachmentFileProvider.RevokeOnExpiry(this),
            verifyDevice: (reason, ct) => AndroidDeviceVerifier.VerifyAsync(this, reason, ct),
            scanQrCamera: ScanQrWithCameraAsync,
            debugHooks: profile?.CreateHooks(() => host, autoUnlock: false, allowImportedTestVault: true));
    }

#if YINWYR_STAGING_PROFILE
    private static System.Uri AndroidStagingEndpoint()
    {
        if (!System.Uri.TryCreate(LocalStagingConfig.Endpoint, System.UriKind.Absolute, out var uri) ||
            uri.Scheme != System.Uri.UriSchemeHttps || uri.Port != 443 || uri.AbsolutePath != "/" ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0 || uri.IsLoopback ||
            uri.IdnHost.EndsWith(".example", System.StringComparison.OrdinalIgnoreCase) ||
            System.Uri.CheckHostName(uri.IdnHost) != System.UriHostNameType.Dns ||
            LocalStagingConfig.Endpoint != uri.GetLeftPart(System.UriPartial.Authority))
            throw new InvalidDataException("Android staging profile needs a valid HTTPS origin.");
        return uri;
    }

    private static string AndroidStagingKey()
    {
        string key = LocalStagingConfig.AccessKey;
        if (key.Length != 64 || key.Any(c => (c < '0' || c > '9') && (c < 'a' || c > 'f')))
            throw new InvalidDataException("Android staging profile needs a 64 lowercase hex staging access key.");
        return key;
    }

    private static (byte[] Seed, byte[] PublicKey) LoadOrCreateStagingWitness(string path)
    {
        if (File.Exists(path)) return LocalWorkerProfile.ReadWitnessKeys(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var (seed, publicKey) = Yinwyr.Core.Crypto.SignaturePrimitives.Generate(
            Yinwyr.Core.Crypto.SignatureAlgorithmKind.MlDsa44);
        File.WriteAllLines(path, [Convert.ToBase64String(seed), Convert.ToBase64String(publicKey)]);
        return (seed, publicKey);
    }
#endif
#endif

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (intent is null) return;
        Intent = intent;
        if (!IsNotificationLaunch(intent)) return;
        if (AndroidCallActions.IsCallAction(intent.Action))
        {
            string action = intent.Action!;
            string? callChat = intent.GetStringExtra(AndroidNotificationPresenter.ChatExtra);
            string? callToken = intent.GetStringExtra(AndroidNotificationPresenter.CallTokenExtra);
            intent.RemoveExtra(AndroidNotificationPresenter.ChatExtra);
            intent.RemoveExtra(AndroidNotificationPresenter.CallTokenExtra);
            HandleCallActionFromPlatform(action, callChat, callToken);
            return;
        }
        string? chat = TakeNotificationChat(intent);
        if (string.IsNullOrEmpty(chat)) return;
        if (host is not null) host.OpenPendingChat(chat);
        else pendingNotificationChat = chat;
    }

    private static bool IsNotificationLaunch(Intent intent) =>
        (intent.Action == AndroidNotificationPresenter.OpenChatAction || AndroidCallActions.IsCallAction(intent.Action)) &&
        AndroidNotificationPresenter.ConsumeNotificationLaunch(intent);

    private Task EraseAndroidArtifactsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Exception? failure = null;
        TryCleanup(() =>
        {
            string? filesPath = FilesDir?.AbsolutePath;
            if (!string.IsNullOrWhiteSpace(filesPath))
                System.IO.File.Delete(System.IO.Path.Combine(filesPath, "welcome.shown"));
        });
        TryCleanup(() =>
        {
            string? cachePath = CacheDir?.AbsolutePath;
            if (string.IsNullOrWhiteSpace(cachePath)) throw new IOException("Android did not report the cache directory.");
            if (System.IO.Directory.Exists(cachePath))
            {
                foreach (string entry in System.IO.Directory.GetFileSystemEntries(cachePath))
                    TryCleanup(() =>
                    {
                        if (System.IO.Directory.Exists(entry)) System.IO.Directory.Delete(entry, recursive: true);
                        else System.IO.File.Delete(entry);
                    });
            }
        });
        TryCleanup(() => AndroidMediaExport.ClearPendingExportState(this));
        if (failure is not null) throw new IOException("Android artifact cleanup was incomplete.", failure);
        return Task.CompletedTask;

        void TryCleanup(Action clean)
        {
            try { clean(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Java.Lang.Exception or InvalidOperationException)
            { failure ??= ex; }
        }
    }

    private static string? TakeNotificationChat(Intent? intent)
    {
        if (intent?.GetStringExtra(AndroidNotificationPresenter.ChatExtra) is not { Length: > 0 } chat) return null;
        intent.RemoveExtra(AndroidNotificationPresenter.ChatExtra);
        return chat;
    }

    private IReadOnlyList<System.Uri> ReadClipboardFileUris()
    {
        if (!HasWindowFocus || GetSystemService(ClipboardService) is not ClipboardManager clipboard) return [];
        using var clip = clipboard.PrimaryClip;
        if (clip is null || clip.ItemCount == 0) return [];
        if (clip.ItemCount > Yinwyr.Core.Messaging.AttachmentDraft.MaxFiles)
            throw new InvalidDataException("Too many clipboard files.");
        var uris = new List<System.Uri>(clip.ItemCount);
        for (int i = 0; i < clip.ItemCount; i++)
        {
            using var item = clip.GetItemAt(i);
            using var uri = item?.Uri;
            if (uri?.Scheme != "content" || !System.Uri.TryCreate(uri.ToString(), UriKind.Absolute, out var parsed))
                return [];
            uris.Add(parsed);
        }
        return uris;
    }

    private void OnBackRequested(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!e.Handled && qrScanner?.HandleBackPressed() == true) { e.Handled = true; return; }
        if (!e.Handled && host?.TryNavigateBack() == true) e.Handled = true;
    }

    protected override void OnResume()
    {
#if YINWYR_PERFORMANCE_TRACE
        long started = PerformanceTrace.Timestamp();
#endif
        using var trace = new AndroidTraceScope("YINWYR activity resume");
        base.OnResume();
        resumed = true;
        SyncPlatformLockState();
        host?.RefreshPlatformState();
        host?.RestorePinGate();
        host?.OnNetworkAvailable();
        DeliverPendingCallAction();
        ScheduleFullyDrawn();
#if YINWYR_PERFORMANCE_TRACE
        host?.TraceNextFrame("android-resume-frame-request-us", started);
#endif
    }

    private sealed class KeyboardRoom : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View view, WindowInsets insets)
        {
            // Avalonia already keeps clear of the navigation bar, which the keyboard's height includes.
            int keyboard = insets.GetInsets(WindowInsets.Type.Ime()).Bottom - insets.GetInsets(WindowInsets.Type.NavigationBars()).Bottom;
            view.SetPadding(0, 0, 0, Math.Max(0, keyboard));
            return insets;
        }
    }

    private void RegisterNetworkMonitoring()
    {
        try
        {
            connectivityManager = GetSystemService(ConnectivityService) as global::Android.Net.ConnectivityManager;
            if (connectivityManager is null) return;
            networkCallback = new NetworkAvailableCallback(() => RunOnUiThread(() => host?.OnNetworkAvailable()));
            connectivityManager.RegisterDefaultNetworkCallback(networkCallback);
        }
        catch (Java.Lang.Exception)
        {
            networkCallback?.Dispose();
            networkCallback = null;
        }
    }

    private sealed class NetworkAvailableCallback(Action callback) : global::Android.Net.ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(global::Android.Net.Network network) => callback();
    }

    private sealed class PlatformLockReceiver(Action changed) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent) => changed();
    }

    // Leaving the app to paste a copied recovery key must not erase it. Clear after a grace period instead.
    private const long SensitiveClipboardGraceMs = 60_000;
    private Handler? clipboardHandler;
    private Java.Lang.IRunnable? clipboardClear;

    private void ScheduleSensitiveClipboardClear()
    {
        if (sensitiveClipboard is null) return;
        clipboardHandler ??= new Handler(Looper.MainLooper!);
        clipboardClear ??= new Java.Lang.Runnable(() => _ = sensitiveClipboard?.ClearIfCurrentAsync());
        clipboardHandler.RemoveCallbacks(clipboardClear);
        clipboardHandler.PostDelayed(clipboardClear, SensitiveClipboardGraceMs);
    }

    protected override void OnPause()
    {
        using var trace = new AndroidTraceScope("YINWYR activity pause");
        resumed = false;
        ScheduleSensitiveClipboardClear();
        host?.PauseVoiceOnInterruption();
        base.OnPause();
    }

    protected override void OnStop()
    {
        using var trace = new AndroidTraceScope("YINWYR activity stop");
        _ = qrScanner?.HandleBackPressed();
        SyncPlatformLockState();
        host?.HandleAppBackground();
        base.OnStop();
    }

    protected override void OnDestroy()
    {
        RemoveStartupDrawListener();
        UnregisterPlatformPrivacyMonitoring();
        if (clipboardHandler is not null && clipboardClear is not null) clipboardHandler.RemoveCallbacks(clipboardClear);
        _ = sensitiveClipboard?.ClearIfCurrentAsync();
        AndroidCallActions.Detach(this);
        if (connectivityManager is not null && networkCallback is not null)
        {
            try { connectivityManager.UnregisterNetworkCallback(networkCallback); }
            catch (Java.Lang.Exception) { }
            networkCallback.Dispose();
            networkCallback = null;
        }
        connectivityManager = null;
        microphonePermission?.TrySetCanceled();
        microphonePermission = null;
        notificationPermission?.TrySetCanceled();
        notificationPermission = null;
        mediaPermission?.TrySetCanceled();
        mediaPermission = null;
        cameraPermission?.TrySetCanceled();
        cameraPermission = null;
        _ = qrScanner?.HandleBackPressed();
        StopBackgroundService();
        notificationPresenter?.SetContentHidden(true);
        if (backRoot is not null) backRoot.BackRequested -= OnBackRequested;
        backRoot = null;
        if (ReferenceEquals(App.ConfigureMobile, configureMobile)) App.ConfigureMobile = null;
        if (host is not null) _ = host.StopAsync();
        base.OnDestroy();
    }
}
