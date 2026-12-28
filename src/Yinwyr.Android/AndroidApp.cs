using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;

[assembly: UsesPermission(global::Android.Manifest.Permission.Internet)]
[assembly: UsesPermission("android.permission.READ_MEDIA_IMAGES")]
[assembly: UsesPermission("android.permission.READ_MEDIA_VIDEO")]
[assembly: UsesPermission("android.permission.READ_MEDIA_VISUAL_USER_SELECTED")]
[assembly: UsesPermission("android.permission.READ_EXTERNAL_STORAGE", MaxSdkVersion = 32)]
[assembly: UsesPermission(global::Android.Manifest.Permission.AccessNetworkState)]
[assembly: UsesPermission(global::Android.Manifest.Permission.UseBiometric)]
[assembly: UsesPermission(global::Android.Manifest.Permission.RecordAudio)]
[assembly: UsesPermission(global::Android.Manifest.Permission.Camera)]
[assembly: UsesFeature("android.hardware.camera", Required = false)]
[assembly: UsesPermission(global::Android.Manifest.Permission.PostNotifications)]
[assembly: UsesPermission(global::Android.Manifest.Permission.ForegroundService)]
[assembly: UsesPermission(global::Android.Manifest.Permission.ForegroundServiceRemoteMessaging)]
[assembly: UsesPermission(global::Android.Manifest.Permission.ForegroundServiceMicrophone)]
[assembly: UsesPermission(global::Android.Manifest.Permission.ModifyAudioSettings)]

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

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        using var trace = new AndroidTraceScope("YINWYR Android app setup");
#if YINWYR_PERFORMANCE_TRACE
        long started = Yinwyr.Core.PerformanceTrace.Timestamp();
        Yinwyr.Core.PerformanceTrace.Sink = AndroidPerformanceTrace.Record;
        App.RecordStartup = stage =>
        {
            long elapsed = Yinwyr.Core.PerformanceTrace.Microseconds(started, Yinwyr.Core.PerformanceTrace.Timestamp());
            Yinwyr.Core.PerformanceTrace.Record(stage, elapsed);
            global::Android.Util.Log.Info("YinwyrStartup", $"{stage} elapsed-us={elapsed}");
        };
        App.RecordStartup("android-managed-entry");
#endif
        return App.UseAndroidEmojiFont(builder);
    }
}
