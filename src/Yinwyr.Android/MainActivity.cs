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
    private const int MicrophoneRequest = 7421;
    private TaskCompletionSource<bool>? microphonePermission;
    private AccountHost? host;
    private Func<LoginView, Control>? configureMobile;
    private TopLevel? backRoot;

    internal async Task<bool> RequestMicrophoneAccessAsync(CancellationToken ct)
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
            throw new IOException("Couldn’t request microphone access.", ex);
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != MicrophoneRequest) return;
        var request = microphonePermission;
        microphonePermission = null;
        request?.TrySetResult(grantResults.Length == 1 && grantResults[0] == Permission.Granted);
    }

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
                captureProtected, new AndroidVoiceNoteAudio(this));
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

    protected override void OnPause()
    {
        host?.CancelVoiceOnInterruption();
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        microphonePermission?.TrySetCanceled();
        microphonePermission = null;
        if (backRoot is not null) backRoot.BackRequested -= OnBackRequested;
        backRoot = null;
        if (ReferenceEquals(App.ConfigureMobile, configureMobile)) App.ConfigureMobile = null;
        if (host is not null) _ = host.StopAsync();
        base.OnDestroy();
    }

}
