using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Avalonia;
using Avalonia.Android;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Yinwyr.Controls;
using Yinwyr.Views;

namespace Yinwyr.Product.Tests;

[Application(AllowBackup = false, UsesCleartextTraffic = false, Label = "YINWYR Layout Preview")]
public sealed class PreviewApplication : AvaloniaAndroidApplication<App>
{
    public PreviewApplication(IntPtr handle, JniHandleOwnership transfer) : base(handle, transfer) { }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder) => App.UseAndroidEmojiFont(builder);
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
        if (root is null) return;
        root.BackRequested += OnBackRequested;
        if (Intent?.GetBooleanExtra("gesture-trace", false) == true)
        {
            root.AddHandler(InputElement.ScrollGestureInertiaStartingEvent, OnScrollInertiaStarted,
                RoutingStrategies.Bubble, handledEventsToo: true);
            root.AddHandler(InputElement.ScrollGestureEndedEvent, OnScrollEnded,
                RoutingStrategies.Bubble, handledEventsToo: true);
        }
    }

    private static bool IsEmojiScroll(RoutedEventArgs e) => e.Source is Visual visual &&
        visual.GetVisualAncestors().Any(ancestor => ancestor is MediaPicker);

    private void OnScrollInertiaStarted(object? sender, ScrollGestureInertiaStartingEventArgs e)
    {
        if (IsEmojiScroll(e)) global::Android.Util.Log.Info("YinwyrGesture", "Emoji fling started");
    }

    private void OnScrollEnded(object? sender, ScrollGestureEndedEventArgs e)
    {
        if (IsEmojiScroll(e)) global::Android.Util.Log.Info("YinwyrGesture", "Emoji scroll ended");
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
