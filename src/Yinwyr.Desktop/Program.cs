using Avalonia;
using Yinwyr.Core;
using Yinwyr.Views;

namespace Yinwyr.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (OperatingSystem.IsWindows()) WindowsWindowSecurity.ApplyProcessHardening();
        App.ConfigureDesktop = (window, login) =>
        {
            if (!OperatingSystem.IsWindows()) return;
#if DEBUG && YINWYR_DEBUG_CAPTURE
            window.Title = "YINWYR (Dev capture)";
#endif
            AccountHost? host = null;
            bool closeApproved = false, closePending = false;
            window.Deactivated += (_, _) => host?.CancelVoiceOnInterruption();
            window.Opened += (_, _) =>
            {
                if (!OperatingSystem.IsWindows()) return;
#if DEBUG && YINWYR_DEBUG_CAPTURE
                bool captureProtected = false;
#else
                bool captureProtected = WindowsWindowSecurity.TrySetCaptureExclusion(window);
#endif
                bool lockNotifications = WindowsWindowSecurity.TryRegisterLockNotifications(window, () => { if (host is not null) _ = host.LockAsync(); });
                string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YINWYR", "account");
                host = new AccountHost(login, directory, AccountServiceConfiguration.Origin,
                    () => OperatingSystem.IsWindows() && WindowsPasskeys.PlatformAvailable && window.TryGetPlatformHandle() is { } handle
                        ? new WindowsPasskeys(handle.Handle) : null,
                    _ => null, captureProtected && lockNotifications, new WindowsVoiceNoteAudio());
                window.SetView(host);
                host.ShowWelcomeOnce(Path.GetDirectoryName(directory)!, !WindowsWindowSecurity.AnimationsEnabled());
            };
            window.Closing += async (_, e) =>
            {
                if (closeApproved || host is null) return;
                e.Cancel = true;
                if (closePending) return;
                closePending = true;
                await host.StopAsync();
                closeApproved = true;
                window.Close();
            };
        };
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args);
    }

}
