using Android.Content;
using Android.Provider;
using Android.Webkit;
using Yinwyr.Core.Messaging;
using AndroidUri = Android.Net.Uri;

namespace Yinwyr.Android;

// Saves decrypted attachments into shared media collections so they appear in the
// phone gallery under a YINWYR album. The minimum API level (31) needs no storage
// permission for the app's own MediaStore inserts.
internal static class AndroidMediaExport
{
    internal static async Task<string?> SaveAsync(Context context, string fileName, AttachmentKind kind, byte[] bytes, CancellationToken ct)
    {
        try { return await WriteCopyAsync(context, fileName, kind, bytes, ct).ConfigureAwait(false); }
        catch (Java.Lang.Exception ex) { throw new IOException("Couldn’t save the copy to this device.", ex); }
    }

    private static async Task<string?> WriteCopyAsync(Context context, string fileName, AttachmentKind kind, byte[] bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (bytes.Length == 0) return null;
        string safe = AttachmentExportFile.SafeFileName(fileName);
        var resolver = context.ContentResolver ?? throw new InvalidOperationException("The gallery is unavailable.");
        AndroidUri collection;
        switch (kind)
        {
            case AttachmentKind.Image:
            case AttachmentKind.Sticker:
                collection = MediaStore.Images.Media.ExternalContentUri!;
                break;
            case AttachmentKind.Video:
                collection = MediaStore.Video.Media.ExternalContentUri!;
                break;
            case AttachmentKind.Audio:
            case AttachmentKind.Voice:
                collection = MediaStore.Audio.Media.ExternalContentUri!;
                break;
            default:
                collection = MediaStore.Downloads.ExternalContentUri!;
                break;
        }
        string relative = AttachmentExportFile.AndroidFolderName(kind) + "/YINWYR";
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
            await using (var output = resolver.OpenOutputStream(uri) ?? throw new IOException("The gallery file could not be opened."))
            {
                await output.WriteAsync(bytes, ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            using var done = new ContentValues();
            done.Put(MediaStore.IMediaColumns.IsPending, 0);
            if (resolver.Update(uri, done, null, null) != 1) throw new IOException("Couldn’t publish the copy.");
            return relative + "/" + safe;
        }
        catch
        {
            try { resolver.Delete(uri, null, null); }
            catch (Java.Lang.Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Could not remove the pending media copy ({ex.GetType().Name}).");
            }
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
