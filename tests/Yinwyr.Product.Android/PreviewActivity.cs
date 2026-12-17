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
    private ChatPane? attachmentPreview;
    private TopLevel? root;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        App.ConfigureMobile = _ =>
        {
            if (Intent?.GetBooleanExtra("attachment-review", false) == true)
            {
                attachmentPreview = PreviewWorkspace.CreateAttachmentReview();
                attachmentPreview.AttachedToVisualTree += (_, _) => AttachBackHandler(attachmentPreview);
                return attachmentPreview;
            }
            shell = PreviewWorkspace.Create();
            shell.AttachedToVisualTree += (_, _) => AttachBackHandler(shell);
            return shell;
        };
        base.OnCreate(savedInstanceState);
        Window?.SetSoftInputMode(SoftInput.AdjustResize);
    }

    private void AttachBackHandler(Control view)
    {
        if (root is not null) root.BackRequested -= OnBackRequested;
        root = TopLevel.GetTopLevel(view);
        if (root is not null) root.BackRequested += OnBackRequested;
    }

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (!e.Handled && (attachmentPreview?.CloseTransientSearch() == true || shell?.TryBack() == true)) e.Handled = true;
    }

    protected override void OnDestroy()
    {
        if (root is not null) root.BackRequested -= OnBackRequested;
        App.ConfigureMobile = null;
        base.OnDestroy();
    }
}
