using System.Runtime.InteropServices;

namespace Yinwyr.Setup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 1;
        TryEnablePerMonitorDpi();

        bool uninstall = false;
        bool silent = false;
        bool fixture = false;
        string? fixtureRoot = null;
        string? screenshotPath = null;
        bool removeVault = false;
        bool removeSettings = false;
        bool createStartMenu = true;
        bool createDesktop = true;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--uninstall": uninstall = true; break;
                case "--silent": silent = true; break;
                case "--remove-vault": removeVault = true; break;
                case "--remove-settings": removeSettings = true; break;
                case "--no-start-menu": createStartMenu = false; break;
                case "--no-desktop": createDesktop = false; break;
                case "--fixture-root" when i + 1 < args.Length:
                    fixture = true;
                    fixtureRoot = args[++i];
                    break;
                case "--screenshot" when i + 1 < args.Length:
                    screenshotPath = args[++i];
                    break;
            }
        }

        SetupPaths paths = fixture && !string.IsNullOrWhiteSpace(fixtureRoot)
            ? new SetupPaths(
                Path.Combine(fixtureRoot, "Programs", "YINWYR"),
                Path.Combine(fixtureRoot, "Data", "YINWYR"),
                Path.Combine(fixtureRoot, "StartMenu", "YINWYR.lnk"),
                Path.Combine(fixtureRoot, "Desktop", "YINWYR.lnk"),
                @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DarkOrbitWeaver.YINWYR.Fixture",
                @"Local\YINWYR.SetupFixture.Running")
            : SetupPaths.Default();

        string version = InstallerCore.ReadVersion();

        if (silent)
        {
            var progress = new Progress<InstallProgress>(_ => { });
            try
            {
                if (uninstall)
                    InstallerCore.Uninstall(paths, removeVault, removeSettings, progress, scheduleSelfDelete: !fixture);
                else
                    InstallerCore.Install(paths, progress, CancellationToken.None, createStartMenu, createDesktop);
                return 0;
            }
            catch
            {
                return 1;
            }
        }

        var window = new SetupWindow(uninstall, paths, version, screenshotPath);
        return window.Run();
    }

    private static void TryEnablePerMonitorDpi()
    {
        try { SetProcessDpiAwarenessContext((nint)(-4)); }
        catch (EntryPointNotFoundException) { }
    }

    [DllImport("user32.dll")]
    private static extern int SetProcessDpiAwarenessContext(nint value);
}
