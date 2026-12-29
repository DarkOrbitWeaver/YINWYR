using Android.App;
using Android.Content;
using AndroidX.Core.Content;

namespace Yinwyr.Android;

[ContentProvider(["${yinwyrAttachmentAuthority}"], Exported = false, GrantUriPermissions = true)]
[MetaData("android.support.FILE_PROVIDER_PATHS", Resource = "@xml/attachment_open_paths")]
public sealed class AttachmentFileProvider : FileProvider
{
    internal static Action<string> RevokeOnExpiry(Context context)
    {
        var application = context.ApplicationContext ?? context;
        return path =>
        {
            try
            {
                using var file = new Java.IO.File(path);
                using var uri = GetUriForFile(application, application.PackageName + ".attachments", file);
                application.RevokeUriPermission(uri, ActivityFlags.GrantReadUriPermission);
            }
            catch (Java.Lang.Exception ex) { throw new IOException("Android could not revoke access to the attachment.", ex); }
        };
    }

    internal static bool Open(Activity activity, string path, string mimeType, string displayName)
    {
        try
        {
            using var file = new Java.IO.File(path);
            using var uri = GetUriForFile(activity, activity.PackageName + ".attachments", file, displayName);
            using var intent = new Intent(Intent.ActionView);
            intent.SetDataAndType(uri, mimeType);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission);
            activity.StartActivity(intent);
            return true;
        }
        catch (ActivityNotFoundException) { return false; }
        catch (Java.Lang.Exception ex) { throw new IOException("Android could not open the attachment.", ex); }
    }
}
