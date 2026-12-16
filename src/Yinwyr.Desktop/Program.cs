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
                    _ => null, captureProtected && lockNotifications);
                window.SetView(host);
                login.PlayReveal(!RecordFirstLaunch() || !WindowsWindowSecurity.AnimationsEnabled());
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

    private static bool RecordFirstLaunch()
    {
        try
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YINWYR");
            Directory.CreateDirectory(root);
            using var marker = File.Open(Path.Combine(root, "welcome.shown"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
