using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Avalonia.Android;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Yinwyr.Views;

namespace Yinwyr.Product.Tests;

[Application(AllowBackup = false, UsesCleartextTraffic = false, Label = "YINWYR Layout Preview")]
public sealed class PreviewApplication : AvaloniaAndroidApplication<App>
{
    public PreviewApplication(IntPtr handle, JniHandleOwnership transfer) : base(handle, transfer) { }
}

[Activity(Label = "YINWYR Layout Preview", MainLauncher = true, Exported = true,
    Theme = "@style/YinwyrTheme", ConfigurationChanges = ConfigChanges.Orientation |
        ConfigChanges.ScreenSize | ConfigChanges.UiMode | ConfigChanges.KeyboardHidden)]
public sealed class PreviewActivity : AvaloniaMainActivity
{
    private AppShellView? shell;
    private TopLevel? root;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        App.ConfigureMobile = _ =>
        {
            shell = PreviewWorkspace.Create();
            shell.AttachedToVisualTree += (_, _) =>
            {
                if (root is not null) root.BackRequested -= OnBackRequested;
                root = TopLevel.GetTopLevel(shell);
                if (root is not null) root.BackRequested += OnBackRequested;
            };
            return shell;
        };
        base.OnCreate(savedInstanceState);
        Window?.SetSoftInputMode(SoftInput.AdjustResize);
    }

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (!e.Handled && shell?.TryBack() == true) e.Handled = true;
    }

    protected override void OnDestroy()
    {
        if (root is not null) root.BackRequested -= OnBackRequested;
        App.ConfigureMobile = null;
        base.OnDestroy();
    }
}
