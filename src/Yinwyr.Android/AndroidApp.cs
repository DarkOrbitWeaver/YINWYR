using Android.App;
using Android.Runtime;
using Avalonia.Android;

[assembly: UsesPermission(global::Android.Manifest.Permission.Internet)]
[assembly: UsesPermission(global::Android.Manifest.Permission.UseBiometric)]

namespace Yinwyr.Android;

[Application(AllowBackup = false, UsesCleartextTraffic = false, Label = "YINWYR", FullBackupContent = false,
    DataExtractionRules = "@xml/data_extraction_rules")]
public class AndroidApp : AvaloniaAndroidApplication<App>
{
    protected AndroidApp(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }
}
