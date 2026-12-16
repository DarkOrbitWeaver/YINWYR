using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Avalonia.Android;
using Avalonia.Controls;
using Yinwyr.Core;
using Yinwyr.Views;

namespace Yinwyr.Android;

[Activity(Label = AndroidApp.AppLabel, Icon = "@mipmap/app_icon", MainLauncher = true, Exported = true,
    Theme = "@style/YinwyrTheme",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize |
        ConfigChanges.UiMode | ConfigChanges.KeyboardHidden)]
public class MainActivity : AvaloniaMainActivity
{
    private AccountHost? host;
    private Func<LoginView, Control>? configureMobile;
    private TopLevel? backRoot;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
#if !(DEBUG && YINWYR_DEBUG_CAPTURE)
        Window?.AddFlags(WindowManagerFlags.Secure);
#endif
        configureMobile = login =>
        {
            bool captureProtected = Window?.Attributes?.Flags.HasFlag(WindowManagerFlags.Secure) == true;
            host = new AccountHost(login, Path.Combine(FilesDir!.AbsolutePath, "account"),
                AccountServiceConfiguration.Origin, () => AndroidPasskeys.TryCreate(this),
                purpose => new AndroidVaultPrompt(this, new AndroidVaultKeyProtector("yinwyr_" + purpose + "_v2")),
                captureProtected);
            var current = host;
            current.AttachedToVisualTree += (_, _) =>
            {
                bool reducedMotion = true;
                try
                {
                    reducedMotion = global::Android.Provider.Settings.Global.GetFloat(ContentResolver,
                        global::Android.Provider.Settings.Global.AnimatorDurationScale, 0) <= 0;
                }
                catch (Java.Lang.Exception) { }
                current.ShowWelcomeOnce(FilesDir!.AbsolutePath, reducedMotion);
                if (backRoot is not null) backRoot.BackRequested -= OnBackRequested;
                backRoot = TopLevel.GetTopLevel(current);
                if (backRoot is not null) backRoot.BackRequested += OnBackRequested;
            };
            return host;
        };
        App.ConfigureMobile = configureMobile;
        base.OnCreate(savedInstanceState);
        Window?.SetSoftInputMode(SoftInput.AdjustResize);
    }

    private void OnBackRequested(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!e.Handled && host?.TryNavigateBack() == true) e.Handled = true;
    }

    protected override void OnStop()
    {
        if (host is not null) _ = host.LockAsync();
        base.OnStop();
    }

    protected override void OnDestroy()
    {
        if (backRoot is not null) backRoot.BackRequested -= OnBackRequested;
        backRoot = null;
        if (ReferenceEquals(App.ConfigureMobile, configureMobile)) App.ConfigureMobile = null;
        if (host is not null) _ = host.StopAsync();
        base.OnDestroy();
    }

}
