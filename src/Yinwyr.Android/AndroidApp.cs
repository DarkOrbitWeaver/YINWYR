using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;

[assembly: UsesPermission(global::Android.Manifest.Permission.Internet)]
[assembly: UsesPermission(global::Android.Manifest.Permission.UseBiometric)]
[assembly: UsesPermission(global::Android.Manifest.Permission.RecordAudio)]

namespace Yinwyr.Android;

[Application(AllowBackup = false, UsesCleartextTraffic = false, Label = AndroidApp.AppLabel, FullBackupContent = false,
#if DEBUG && YINWYR_LOCAL_WORKER
    NetworkSecurityConfig = "@xml/local_worker_network_security_config",
#endif
    DataExtractionRules = "@xml/data_extraction_rules")]
public class AndroidApp : AvaloniaAndroidApplication<App>
{
#if DEBUG && YINWYR_LOCAL_WORKER
    internal const string AppLabel = "YINWYR Local Worker";
#elif DEBUG && YINWYR_DEBUG_CAPTURE
    internal const string AppLabel = "YINWYR (Dev capture)";
#else
    internal const string AppLabel = "YINWYR";
#endif

    protected AndroidApp(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder) => App.UseAndroidEmojiFont(builder);
}
