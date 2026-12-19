using Android.Content;
using Android.Provider;
using Android.Webkit;
using Yinwyr.Core.Messaging;
using AndroidEnvironment = Android.OS.Environment;
using AndroidUri = Android.Net.Uri;

namespace Yinwyr.Android;

// Saves decrypted attachments into shared media collections so they appear in the
// phone gallery under a YINWYR album. The minimum API level (31) needs no storage
// permission for the app's own MediaStore inserts.
internal static class AndroidMediaExport
{
    internal static string? Save(Context context, string fileName, AttachmentKind kind, byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        string safe = AttachmentExportFile.SafeFileName(fileName);
        var resolver = context.ContentResolver ?? throw new InvalidOperationException("The gallery is unavailable.");
        AndroidUri collection;
        string relative;
        switch (kind)
        {
            case AttachmentKind.Image:
            case AttachmentKind.Sticker:
                collection = MediaStore.Images.Media.ExternalContentUri!;
                relative = AndroidEnvironment.DirectoryPictures + "/YINWYR";
                break;
            case AttachmentKind.Video:
                collection = MediaStore.Video.Media.ExternalContentUri!;
                relative = AndroidEnvironment.DirectoryMovies + "/YINWYR";
                break;
            case AttachmentKind.Audio:
            case AttachmentKind.Voice:
                collection = MediaStore.Audio.Media.ExternalContentUri!;
                relative = AndroidEnvironment.DirectoryMusic + "/YINWYR";
                break;
            default:
                collection = MediaStore.Downloads.ExternalContentUri!;
                relative = AndroidEnvironment.DirectoryDownloads + "/YINWYR";
                break;
        }
        using var values = new ContentValues();
        values.Put(MediaStore.IMediaColumns.DisplayName, safe);
        string extension = Path.GetExtension(safe).TrimStart('.').ToLowerInvariant();
        string? mime = MimeTypeMap.Singleton?.GetMimeTypeFromExtension(extension);
        values.Put(MediaStore.IMediaColumns.MimeType, mime ?? FallbackMime(kind));
        values.Put(MediaStore.IMediaColumns.RelativePath, relative);
        values.Put(MediaStore.IMediaColumns.IsPending, 1);
        var uri = resolver.Insert(collection, values) ?? throw new IOException("The gallery refused the file.");
        try
        {
            using (var output = resolver.OpenOutputStream(uri) ?? throw new IOException("The gallery file could not be opened."))
            {
                output.Write(bytes, 0, bytes.Length);
                output.Flush();
            }
            using var done = new ContentValues();
            done.Put(MediaStore.IMediaColumns.IsPending, 0);
            resolver.Update(uri, done, null, null);
            return relative + "/" + safe;
        }
        catch
        {
            resolver.Delete(uri, null, null);
            throw;
        }
    }

    private static string FallbackMime(AttachmentKind kind) => kind switch
    {
        AttachmentKind.Image or AttachmentKind.Sticker => "image/*",
        AttachmentKind.Video => "video/*",
        AttachmentKind.Audio or AttachmentKind.Voice => "audio/*",
        AttachmentKind.Text => "text/plain",
        _ => "application/octet-stream"
    };
}
