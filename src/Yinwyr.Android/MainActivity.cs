using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Avalonia.Android;
using Yinwyr.Views;

namespace Yinwyr.Android;

[Activity(Label = "YINWYR", Icon = "@mipmap/app_icon", MainLauncher = true, Exported = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize |
        ConfigChanges.UiMode | ConfigChanges.KeyboardHidden)]
public class MainActivity : AvaloniaMainActivity
{
    private LoginView? login;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Window?.AddFlags(WindowManagerFlags.Secure);
        App.ActivityLoginFactory = CreateLogin;
        base.OnCreate(savedInstanceState);
        Window?.SetSoftInputMode(SoftInput.AdjustResize);
    }

    private LoginView CreateLogin()
    {
        login = new LoginView();
        login.ConfigureProtectionCheck(ct => AndroidVaultPrompt.CheckAsync(this, ct));
        return login;
    }

    protected override void OnStop()
    {
        login?.CancelCheck();
        base.OnStop();
    }

    protected override void OnDestroy()
    {
        if (App.ActivityLoginFactory == CreateLogin) App.ActivityLoginFactory = null;
        login?.CancelCheck();
        login = null;
        base.OnDestroy();
    }
}
