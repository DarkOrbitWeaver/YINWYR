using Avalonia;

namespace Yinwyr.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        App.ConfigureDesktop = (window, login) =>
        {
            if (!OperatingSystem.IsWindows()) return;
            login.ConfigureProtectionCheck(ct => Task.Run(() => OperatingSystem.IsWindows()
                ? WindowsWindowSecurity.CheckProtection() : throw new PlatformNotSupportedException(), ct));
            window.Opened += (_, _) =>
            {
                if (OperatingSystem.IsWindows())
                    login.PlayReveal(!RecordFirstLaunch() || !WindowsWindowSecurity.AnimationsEnabled());
            };
            window.Closed += (_, _) => login.CancelCheck();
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
