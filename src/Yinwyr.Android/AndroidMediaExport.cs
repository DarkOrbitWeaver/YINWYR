using Android.Content;
using Android.Provider;
using Android.Webkit;
using System.Security.Cryptography;
using Yinwyr.Core.Messaging;
using AndroidUri = Android.Net.Uri;

namespace Yinwyr.Android;

// Saves decrypted attachments into shared media collections so they appear in the
// phone gallery under a YINWYR album. The minimum API level (31) needs no storage
// permission for the app's own MediaStore inserts.
internal static class AndroidMediaExport
{
    private const string PreferencesName = "yinwyr_media_export";
    private const string NamespaceKey = "pending_namespace";
    private static readonly object ReconcileGate = new();
    private static readonly object NamespaceGate = new();
    private static bool reconciled;

    internal static void ClearPendingExportState(Context context)
    {
        lock (NamespaceGate)
        {
            var prefs = context.GetSharedPreferences(PreferencesName, FileCreationMode.Private);
            if (prefs?.Edit()?.Clear()?.Commit() != true)
                throw new IOException("Couldn't clear pending media export preferences.");
        }
    }

    internal static async Task<string?> SaveAsync(Context context, string fileName, AttachmentKind kind, byte[] bytes,
        CancellationToken ct, Func<bool>? stillAuthorized = null, AttachmentExportGate? commitGate = null)
    {
        try { return await WriteCopyAsync(context, fileName, kind, bytes, ct, stillAuthorized, commitGate).ConfigureAwait(false); }
        catch (Java.Lang.Exception ex) { throw new IOException("Couldn't save the copy to this device.", ex); }
    }

    internal static void ReconcilePendingOnce(Context context)
    {
        lock (ReconcileGate)
        {
            if (reconciled) return;
            reconciled = true;
        }
        using var trace = new AndroidTraceScope("YINWYR media reconciliation");
#if YINWYR_PERFORMANCE_TRACE
        long started = Yinwyr.Core.PerformanceTrace.Timestamp();
#endif
        try { ReconcilePending(context); }
        catch (Exception ex) when (ex is Java.Lang.Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"Pending media export cleanup skipped ({ex.GetType().Name}).");
        }
#if YINWYR_PERFORMANCE_TRACE
        finally
        {
            Yinwyr.Core.PerformanceTrace.Record("media-reconcile-us",
                Yinwyr.Core.PerformanceTrace.Microseconds(started, Yinwyr.Core.PerformanceTrace.Timestamp()));
        }
#endif
    }

    private static void ReconcilePending(Context context)
    {
        var resolver = context.ContentResolver ?? throw new InvalidOperationException("The gallery is unavailable.");
        string pattern = AttachmentExportFile.PendingMediaPattern(PendingNamespace(context));
        string selection = $"{MediaStore.IMediaColumns.IsPending}=1 AND {MediaStore.IMediaColumns.DisplayName} LIKE ?";
        foreach (AndroidUri collection in Collections())
        {
            using var cursor = resolver.Query(collection, [IBaseColumns.Id], selection, [pattern], null);
            if (cursor is null) continue;
            while (cursor.MoveToNext())
            {
                long id = cursor.GetLong(0);
                resolver.Delete(ContentUris.WithAppendedId(collection, id), null, null);
            }
        }
    }

    private static IEnumerable<AndroidUri> Collections()
    {
        yield return MediaStore.Images.Media.ExternalContentUri!;
        yield return MediaStore.Video.Media.ExternalContentUri!;
        yield return MediaStore.Audio.Media.ExternalContentUri!;
        yield return MediaStore.Downloads.ExternalContentUri!;
    }

    private static AndroidUri CollectionFor(AttachmentKind kind) => kind switch
    {
        AttachmentKind.Image or AttachmentKind.Sticker => MediaStore.Images.Media.ExternalContentUri!,
        AttachmentKind.Video => MediaStore.Video.Media.ExternalContentUri!,
        AttachmentKind.Audio or AttachmentKind.Voice => MediaStore.Audio.Media.ExternalContentUri!,
        _ => MediaStore.Downloads.ExternalContentUri!
    };

    private static string PendingNamespace(Context context)
    {
        // Startup reconciliation and a first export can race to mint the
        // token; one lock keeps a single durable value for both.
        lock (NamespaceGate)
        {
            var preferences = context.GetSharedPreferences(PreferencesName, FileCreationMode.Private)
                ?? throw new InvalidOperationException("Export preferences are unavailable.");
            string? current = preferences.GetString(NamespaceKey, null);
            if (current is { Length: 32 } && current.All(IsLowerHex)) return current;
            string created = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var editor = preferences.Edit() ?? throw new InvalidOperationException("Export preferences are unavailable.");
            editor.PutString(NamespaceKey, created);
            // Commit synchronously: if the process dies right after minting the
            // token, Apply() may lose it and orphan this install's pending rows
            // beyond the startup pattern match. A failed commit fails the
            // export instead of proceeding with a token that may not survive.
            if (!editor.Commit()) throw new InvalidOperationException("Export preferences could not be saved.");
            return created;
        }
    }

    private static bool IsLowerHex(char c) => c is (>= '0' and <= '9') or (>= 'a' and <= 'f');

    private static async Task<string?> WriteCopyAsync(Context context, string fileName, AttachmentKind kind, byte[] bytes,
        CancellationToken ct, Func<bool>? stillAuthorized, AttachmentExportGate? commitGate)
    {
        ct.ThrowIfCancellationRequested();
        if (bytes.Length == 0) return null;
        string safe = AttachmentExportFile.SafeFileName(fileName);
        var resolver = context.ContentResolver ?? throw new InvalidOperationException("The gallery is unavailable.");
        AndroidUri collection = CollectionFor(kind);
        string relative = AttachmentExportFile.AndroidFolderName(kind) + "/YINWYR";
        string pendingName = AttachmentExportFile.PendingMediaName(PendingNamespace(context), Guid.NewGuid());
        using var values = new ContentValues();
        values.Put(MediaStore.IMediaColumns.DisplayName, pendingName);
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
            if (stillAuthorized is not null && !stillAuthorized()) throw new OperationCanceledException();
            using var done = new ContentValues();
            done.Put(MediaStore.IMediaColumns.DisplayName, safe);
            done.Put(MediaStore.IMediaColumns.IsPending, 0);
            void Publish()
            {
                if (resolver.Update(uri, done, null, null) != 1) throw new IOException("Couldn't publish the copy.");
            }
            if (commitGate is null)
            {
                Publish();
                if (ct.IsCancellationRequested || (stillAuthorized is not null && !stillAuthorized()))
                    throw new OperationCanceledException();
            }
            else if (!commitGate.TryCommit(() => !ct.IsCancellationRequested &&
                         (stillAuthorized?.Invoke() ?? true), Publish))
            {
                throw new OperationCanceledException();
            }
            string published = safe;
            try
            {
                using var cursor = resolver.Query(uri, [MediaStore.IMediaColumns.DisplayName], null, null);
                if (cursor?.MoveToFirst() == true)
                {
                    int column = cursor.GetColumnIndex(MediaStore.IMediaColumns.DisplayName);
                    if (column >= 0 && cursor.GetString(column) is { Length: > 0 } actual) published = actual;
                }
            }
            catch (Java.Lang.Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Could not read the published media name ({ex.GetType().Name}).");
            }
            return relative + "/" + published;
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
