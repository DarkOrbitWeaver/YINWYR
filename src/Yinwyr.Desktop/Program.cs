using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Yinwyr.Core;
using Yinwyr.Calls;
using Yinwyr.Desktop.Calls;
using Yinwyr.Views;

namespace Yinwyr.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
#if YINWYR_PERFORMANCE_TRACE
        long started = PerformanceTrace.Timestamp();
        App.RecordStartup = stage => PerformanceTrace.Record(stage,
            PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()));
        App.RecordStartup("desktop-main");
#endif
        if (OperatingSystem.IsWindows()) WindowsWindowSecurity.ApplyProcessHardening();

#if DEBUG
        var dev = DebugDevHarness.ParseArgs(args);
        if (dev.Enabled)
        {
            try
            {
                if (dev.AuditCaptureDir is { } captureDir)
                {
                    Directory.CreateDirectory(captureDir);
                    File.Delete(Path.Combine(captureDir, "audit-ok.txt"));
                    File.Delete(Path.Combine(captureDir, "audit-error.txt"));
                }
                AccountAvailability.SetDebugOverride(true);
                Directory.CreateDirectory(dev.DevRoot);
                Trace.Listeners.Add(new TextWriterTraceListener(Path.Combine(dev.DevRoot, "trace.log")));
                Trace.AutoFlush = true;
                AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                    DebugDevHarness.WriteLog(dev.DevRoot, "UNHANDLED: " + args.ExceptionObject);
                TaskScheduler.UnobservedTaskException += (_, args) =>
                    DebugDevHarness.WriteLog(dev.DevRoot, "UNOBSERVED: " + args.Exception);
                if (dev.SeedDemo)
                    DebugDevHarness.SeedDemoNetworkAsync(dev).GetAwaiter().GetResult();
                if (dev.SeedOnly)
                    return 0;
            }
            catch (Exception ex)
            {
                DebugDevHarness.WriteLog(dev.DevRoot, "FATAL Main init: " + ex);
                throw;
            }
        }
#endif

        bool singleInstance = OperatingSystem.IsWindows();
#if DEBUG
        singleInstance &= !dev.Enabled;
#endif
        bool firstInstance = true;
        using var instance = singleInstance ? new Mutex(false, @"Local\YINWYR.Running", out firstInstance) : null;
        using var activation = singleInstance
            ? new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\YINWYR.Activate")
            : null;
        bool startInTray = args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));
        if (!firstInstance)
        {
            if (!startInTray) activation?.Set();
            return 0;
        }

        var notifications = new WindowsNotificationPresenter();
        RegisteredWaitHandle? activationWait = null;
        WindowsTrayIcon? trayIcon = null;
        App.ConfigureDesktop = (window, login) =>
        {
            if (!OperatingSystem.IsWindows()) return;
#if DEBUG && YINWYR_DEBUG_CAPTURE
            window.Title = "YINWYR (Dev capture)";
#elif DEBUG
            if (dev.Enabled) window.Title = $"YINWYR - {dev.Profile} (Local Dev)";
#endif
            AccountHost? host = null;
            DesktopPreferences desktopPrefs = DesktopPreferencesStore.Load();
            bool closeApproved = false, closePending = false, forceExit = false;

            void RestoreFromTray()
            {
#if YINWYR_PERFORMANCE_TRACE
                long started = PerformanceTrace.Timestamp();
#endif
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (closePending) return;
                    if (!window.IsVisible) window.Show();
                    if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                    window.Activate();
#if YINWYR_PERFORMANCE_TRACE
                    PerformanceTrace.Record("tray-restore-dispatch-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()));
                    host?.TraceNextFrame("tray-restore-frame-request-us", started);
#endif
                });
            }

            void ExitFromTray()
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    forceExit = true;
                    window.Close();
                });
            }

            if (singleInstance)
                trayIcon = new WindowsTrayIcon("YINWYR", RestoreFromTray, ExitFromTray);

            (bool, bool) ReadDesktopPrefs() => (desktopPrefs.KeepInTrayOnClose, desktopPrefs.StartWithWindows);
            void SaveDesktopPrefs(bool closeToTray, bool launchAtStartup)
            {
                desktopPrefs = new DesktopPreferences(closeToTray, launchAtStartup);
                DesktopPreferencesStore.Save(desktopPrefs);
            }
            window.Deactivated += (_, _) =>
            {
                host?.PauseVoiceOnInterruption();
                host?.SuspendGroupTyping();
            };
            window.Activated += (_, _) =>
            {
#if YINWYR_PERFORMANCE_TRACE
                App.RecordStartup?.Invoke("window-activated");
#endif
                host?.RefreshPlatformState();
            };
            window.Opened += OpenAccount;
            async void OpenAccount(object? sender, EventArgs eventArgs)
            {
                // Showing the window again keeps the existing vault and host.
                window.Opened -= OpenAccount;
#if YINWYR_PERFORMANCE_TRACE
                App.RecordStartup?.Invoke("window-opened");
#endif
                if (!OperatingSystem.IsWindows()) return;
                bool lockNotifications = WindowsWindowSecurity.TryRegisterLockNotifications(window,
                    () => { if (host is not null) host.HandleSystemLock(); },
                    () => { if (host is not null) host.HandleSystemUnlock(); });
                var deviceKeyProtector = new WindowsDeviceKeyProtector();
                var antiClusterKeyProtector = new WindowsAntiClusterKeyProtector();
                var sensitiveClipboard = new WindowsSensitiveClipboard(() => window.TryGetPlatformHandle()?.Handle ?? nint.Zero);
                bool screenProtected = false;
                window.ChildWindowOpened += child =>
                {
                    if (screenProtected) WindowsWindowSecurity.SetCaptureExclusion(child, true);
                };
                bool ApplyScreenProtection(bool enabled)
                {
                    screenProtected = enabled;
                    notifications.SetScreenProtected(enabled);
                    bool ok = WindowsWindowSecurity.SetCaptureExclusion(window, enabled);
                    foreach (Window owned in window.OwnedWindows)
                        WindowsWindowSecurity.SetCaptureExclusion(owned, enabled);
                    return ok;
                }
#if DEBUG
                if (dev.Enabled)
                {
                    var profile = DebugDevHarness.OpenProfile(dev);
                    string directory = profile.AccountDirectory;
                    host = new AccountHost(
                        login,
                        directory,
                        profile.ServiceOrigin,
                        _ => null,
                        true,
                        new WindowsVoiceNoteAudio(),
                        notifications: notifications,
                        deviceKeyProtector: () => deviceKeyProtector,
                        isForeground: () => window.IsActive && window.WindowState != WindowState.Minimized,
                        mediaPlaybackHost: new WindowsMediaPlaybackHost(),
                        callMediaFactory: (lifecycle, call) => new CallMediaSession(lifecycle, call, () => new WindowsCallAudio(), WindowsVideoSourceFactory.Create),
                        videoCallsSupported: true,
                        sensitiveClipboard: sensitiveClipboard,
                        applyScreenProtection: ApplyScreenProtection,
                        verifyDevice: (reason, ct) => WindowsDeviceVerifier.VerifyAsync(window, reason, ct),
                        erasePlatformArtifacts: ct => EraseDesktopArtifactsAsync(directory, ct),
                        attachmentOpenDirectory: Path.Combine(Path.GetDirectoryName(directory)!, "Cache", "OpenAttachments"),
                        openAttachmentFile: OpenAttachmentFile,
                        debugHooks: DebugDevHarness.CreateHooks(dev, profile, window, () => host));
                    window.SetView(host);
                    await host.ShowWelcomeOnceAsync(Path.GetDirectoryName(directory)!, true);
                    return;
                }
#endif
                string productionRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YINWYR");
                string productionDirectory = Path.Combine(productionRoot, "account");
                host = new AccountHost(login, productionDirectory, AccountServiceConfiguration.Origin,
                    _ => null, lockNotifications, new WindowsVoiceNoteAudio(),
                    notifications: notifications, deviceKeyProtector: () => deviceKeyProtector,
                    isForeground: () => window.IsActive && window.WindowState != WindowState.Minimized,
                    mediaPlaybackHost: new WindowsMediaPlaybackHost(),
                    callMediaFactory: (lifecycle, call) => new CallMediaSession(lifecycle, call, () => new WindowsCallAudio(), WindowsVideoSourceFactory.Create),
                    videoCallsSupported: true,
                    sensitiveClipboard: sensitiveClipboard,
                    applyScreenProtection: ApplyScreenProtection,
                    verifyDevice: (reason, ct) => WindowsDeviceVerifier.VerifyAsync(window, reason, ct),
                    erasePlatformArtifacts: ct => EraseDesktopArtifactsAsync(productionDirectory, ct),
                    readDesktopBehavior: ReadDesktopPrefs,
                    saveDesktopBehavior: SaveDesktopPrefs,
                    attachmentOpenDirectory: Path.Combine(productionRoot, "Cache", "OpenAttachments"),
                    openAttachmentFile: OpenAttachmentFile,
                    antiClusterKeyProtector: () => antiClusterKeyProtector);
                window.SetView(host);
                if (activation is not null)
                    activationWait = ThreadPool.RegisterWaitForSingleObject(activation, (_, _) => RestoreFromTray(),
                        null, Timeout.Infinite, executeOnlyOnce: false);
                if (startInTray && trayIcon is not null)
                    window.Hide();
                else
                    await host.ShowWelcomeOnceAsync(Path.GetDirectoryName(productionDirectory)!, !WindowsWindowSecurity.AnimationsEnabled());
            }
            window.Closing += async (_, e) =>
            {
                if (closeApproved || host is null) return;
                if (!forceExit && trayIcon is not null && desktopPrefs.KeepInTrayOnClose)
                {
                    e.Cancel = true;
                    window.Hide();
                    return;
                }
                e.Cancel = true;
                if (closePending) return;
                closePending = true;
                await host.StopAsync();
                closeApproved = true;
                window.Close();
            };
        };
        var app = AppBuilder.Configure<App>().UsePlatformDetect();
        if (OperatingSystem.IsWindows())
            App.UseEmojiFallbacks(app);
        // Popups default to separate top-level windows. Those windows are not covered by the
        // main window's capture exclusion and can float outside a narrow window. Keep them
        // inside the window so they share its protection and bounds.
        if (OperatingSystem.IsWindows())
            app.With(new Win32PlatformOptions { OverlayPopups = true });
        int exitCode;
        try { exitCode = app.StartWithClassicDesktopLifetime(args); }
        finally
        {
            activationWait?.Unregister(null);
            trayIcon?.Dispose();
            notifications.Dispose();
        }
#if DEBUG
        if (dev.AuditCaptureDir is { } resultDir && !File.Exists(Path.Combine(resultDir, "audit-ok.txt")))
            return 1;
#endif
        return exitCode;
    }

    private static bool OpenAttachmentFile(string path, string mimeType, string displayName)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
                { UseShellExecute = true, Verb = "open" });
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1155)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception ex) { throw new IOException("Windows could not open the attachment.", ex); }
    }

    private static Task EraseDesktopArtifactsAsync(string accountDirectory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Exception? failure = null;
        string? appRoot = Path.GetDirectoryName(accountDirectory);
        if (!string.IsNullOrWhiteSpace(appRoot))
        {
            TryCleanup(() => File.Delete(Path.Combine(appRoot, "welcome.shown")));
            DeleteDirectory(Path.Combine(appRoot, "Cache"));
            DeleteDirectory(Path.Combine(appRoot, "Temp"));
        }
        DeleteDirectory(Path.Combine(Path.GetTempPath(), "YINWYR"));
        if (failure is not null) throw new IOException("Desktop artifact cleanup was incomplete.", failure);
        return Task.CompletedTask;

        void DeleteDirectory(string directory) => TryCleanup(() =>
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (DirectoryNotFoundException) { }
        });

        void TryCleanup(Action clean)
        {
            try { clean(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failure ??= ex; }
        }
    }
}
