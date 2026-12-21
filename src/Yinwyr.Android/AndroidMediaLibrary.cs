using System.Globalization;
using Android.Content;
using Android.Graphics;
using Android.Provider;
using Yinwyr.Core.Platform;

namespace Yinwyr.Android;

internal sealed class AndroidMediaLibrary(MainActivity activity) : IMediaLibrary
{
    private static readonly string[] Columns =
    [
        IBaseColumns.Id,
        MediaStore.IMediaColumns.DisplayName,
        MediaStore.IMediaColumns.MimeType,
        MediaStore.IMediaColumns.Size,
        MediaStore.IMediaColumns.Duration,
        MediaStore.Files.IFileColumns.MediaType
    ];

    private static readonly string[] AlbumColumns =
    [
        MediaStore.IMediaColumns.BucketId,
        MediaStore.IMediaColumns.BucketDisplayName
    ];

    public bool IsLimitedAccess => activity.IsLimitedMediaAccess;
    public Task<bool> EnsureAccessAsync(CancellationToken ct) => activity.RequestMediaAccessAsync(ct);
    public Task<bool> RequestMoreAccessAsync(CancellationToken ct) => activity.RequestMoreMediaAccessAsync(ct);

    public Task<IReadOnlyList<MediaLibraryItem>> ListAsync(int offset, int limit, string? albumId, CancellationToken ct) =>
        Task.Run(() => QueryPage(offset, limit, albumId, ct), ct);

    public Task<IReadOnlyList<MediaLibraryAlbum>> ListAlbumsAsync(CancellationToken ct) =>
        Task.Run(() => QueryAlbums(ct), ct);

    // One selection for paging and album counts so the two cannot drift apart.
    // Null means there is nothing to query (no access, or a bad album id).
    private (string Selection, string[]? Args)? BuildSelection(string? albumId)
    {
        var mediaTypes = new List<int>(2);
        if (activity.HasImageAccess()) mediaTypes.Add((int)global::Android.Provider.MediaType.Image);
        if (activity.HasVideoAccess()) mediaTypes.Add((int)global::Android.Provider.MediaType.Video);
        if (mediaTypes.Count == 0) return null;

        string mediaType = MediaStore.Files.IFileColumns.MediaType;
        string typeFilter = mediaTypes.Count == 1
            ? $"{mediaType}={mediaTypes[0].ToString(CultureInfo.InvariantCulture)}"
            : $"{mediaType} IN ({mediaTypes[0].ToString(CultureInfo.InvariantCulture)},{mediaTypes[1].ToString(CultureInfo.InvariantCulture)})";
        string selection = $"({typeFilter} AND {MediaStore.IMediaColumns.IsPending}=0 AND " +
            $"{MediaStore.IMediaColumns.IsTrashed}=0 AND {MediaStore.IMediaColumns.Size}>0)";
        if (albumId is null) return (selection, null);
        if (!long.TryParse(albumId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long bucketId)) return null;

        // Album ids come from our own album query, but pass it as an argument anyway.
        string filter = selection + " AND " + MediaStore.IMediaColumns.BucketId + "=?";
        return (filter, [bucketId.ToString(CultureInfo.InvariantCulture)]);
    }

    private IReadOnlyList<MediaLibraryAlbum> QueryAlbums(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var resolver = activity.ContentResolver ?? throw new IOException("The media library is unavailable.");
            var collection = MediaStore.Files.GetContentUri("external")
                ?? throw new IOException("The media library is unavailable.");
            var built = BuildSelection(null);
            if (built is null) return [];

            var queryArgs = new global::Android.OS.Bundle();
            queryArgs.PutString(ContentResolver.QueryArgSqlSelection, built.Value.Selection);
            queryArgs.PutString(ContentResolver.QueryArgSqlSortOrder,
                $"{MediaStore.IMediaColumns.DateAdded} DESC, {IBaseColumns.Id} DESC");
            using var cursor = resolver.Query(collection, AlbumColumns, queryArgs, null);
            if (cursor is null) throw new IOException("The media library didn't return a result.");

            // Sorted newest first, so a bucket's first row is its newest item:
            // first-seen order here is the album order, no second sort needed.
            int total = 0;
            var bucketIds = new List<long>();
            var bucketNames = new List<string>();
            var bucketCounts = new List<int>();
            var bucketIndex = new Dictionary<long, int>();
            while (cursor.MoveToNext())
            {
                ct.ThrowIfCancellationRequested();
                total++;
                if (cursor.IsNull(0)) continue;
                long bucketId = cursor.GetLong(0);
                if (bucketIndex.TryGetValue(bucketId, out int index))
                {
                    bucketCounts[index]++;
                    continue;
                }
                string name = cursor.IsNull(1) ? "" : cursor.GetString(1) ?? "";
                if (string.IsNullOrWhiteSpace(name)) name = "Unknown album";
                bucketIndex[bucketId] = bucketIds.Count;
                bucketIds.Add(bucketId);
                bucketNames.Add(name);
                bucketCounts.Add(1);
            }
            if (total == 0) return [];
            var albums = new List<MediaLibraryAlbum>(bucketIds.Count + 1) { new(null, "Recents", total) };
            for (int i = 0; i < bucketIds.Count; i++)
                albums.Add(new MediaLibraryAlbum(
                    bucketIds[i].ToString(CultureInfo.InvariantCulture), bucketNames[i], bucketCounts[i]));
            return albums;
        }
        catch (OperationCanceledException) { throw; }
        catch (Java.Lang.SecurityException ex)
        {
            throw new UnauthorizedAccessException("Photo access is unavailable.", ex);
        }
        catch (Java.Lang.Exception ex)
        {
            throw new IOException("Couldn't read photos and videos.", ex);
        }
    }

    private IReadOnlyList<MediaLibraryItem> QueryPage(int offset, int limit, string? albumId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var resolver = activity.ContentResolver ?? throw new IOException("The media library is unavailable.");
            var collection = MediaStore.Files.GetContentUri("external")
                ?? throw new IOException("The media library is unavailable.");
            var built = BuildSelection(albumId);
            if (built is null) return [];
            var (selection, selectionArgs) = built.Value;
            int pageSize = Math.Clamp(limit, 1, 120);
            var queryArgs = new global::Android.OS.Bundle();
            queryArgs.PutString(ContentResolver.QueryArgSqlSelection, selection);
            if (selectionArgs is not null)
                queryArgs.PutStringArray(ContentResolver.QueryArgSqlSelectionArgs, selectionArgs);
            queryArgs.PutString(ContentResolver.QueryArgSqlSortOrder,
                $"{MediaStore.IMediaColumns.DateAdded} DESC, {IBaseColumns.Id} DESC");
            queryArgs.PutInt(ContentResolver.QueryArgLimit, pageSize);
            queryArgs.PutInt(ContentResolver.QueryArgOffset, Math.Max(0, offset));
            var items = new List<MediaLibraryItem>(pageSize);
            using var cursor = resolver.Query(collection, Columns, queryArgs, null);
            if (cursor is null) throw new IOException("The media library didn't return a result.");

            while (cursor.MoveToNext())
            {
                ct.ThrowIfCancellationRequested();
                long id = cursor.GetLong(0);
                string name = cursor.IsNull(1) ? "Media" : cursor.GetString(1) ?? "Media";
                string mime = cursor.IsNull(2) ? "" : cursor.GetString(2) ?? "";
                long size = cursor.IsNull(3) ? 0 : cursor.GetLong(3);
                long duration = cursor.IsNull(4) ? 0 : cursor.GetLong(4);
                int kind = cursor.IsNull(5) ? 0 : cursor.GetInt(5);
                bool video = kind == (int)global::Android.Provider.MediaType.Video;
                var baseUri = video ? MediaStore.Video.Media.ExternalContentUri : MediaStore.Images.Media.ExternalContentUri;
                if (baseUri is null) continue;
                var uri = ContentUris.WithAppendedId(baseUri, id);
                if (uri is null) continue;
                items.Add(new MediaLibraryItem($"{kind}:{id}", name, mime, size, duration, video, uri.ToString()!));
            }
            return items;
        }
        catch (OperationCanceledException) { throw; }
        catch (Java.Lang.SecurityException ex)
        {
            throw new UnauthorizedAccessException("Photo access is unavailable.", ex);
        }
        catch (Java.Lang.Exception ex)
        {
            throw new IOException("Couldn't read photos and videos.", ex);
        }
    }

    public Task<MediaLibraryThumbnail?> LoadThumbnailAsync(MediaLibraryItem item, int maxEdge, CancellationToken ct) =>
        Task.Run(() => LoadThumbnail(item, maxEdge, ct), ct);

    private MediaLibraryThumbnail? LoadThumbnail(MediaLibraryItem item, int maxEdge, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var resolver = activity.ContentResolver ?? throw new IOException("The media library is unavailable.");
            var uri = global::Android.Net.Uri.Parse(item.ContentUri);
            if (uri is null) return null;
            int edge = Math.Clamp(maxEdge, 48, 1600);
            using var signal = new global::Android.OS.CancellationSignal();
            using var registration = ct.Register(signal.Cancel);
            using var loaded = resolver.LoadThumbnail(uri, new global::Android.Util.Size(edge, edge), signal);
            if (loaded is null || loaded.Width <= 0 || loaded.Height <= 0) return null;

            return CopyThumbnail(loaded);
        }
        catch (OperationCanceledException) { throw; }
        catch (Java.Lang.SecurityException ex)
        {
            throw new UnauthorizedAccessException("Photo access is unavailable.", ex);
        }
        catch (Java.Lang.Exception ex)
        {
            throw new IOException("Couldn't load a media thumbnail.", ex);
        }
    }

    internal static MediaLibraryThumbnail? CopyThumbnail(Bitmap loaded)
    {
        Bitmap? software = null;
        if (loaded.GetConfig() == Bitmap.Config.Hardware)
        {
            software = loaded.Copy(Bitmap.Config.Argb8888!, false);
            if (software is null) return null;
        }
        var bitmap = software ?? loaded;
        try
        {
            int width = bitmap.Width, height = bitmap.Height;
            int[] pixels = new int[width * height];
            bitmap.GetPixels(pixels, 0, width, 0, 0, width, height);
            byte[] bgra = new byte[width * height * 4];
            for (int i = 0; i < pixels.Length; i++)
            {
                int color = pixels[i];
                int alpha = color >>> 24;
                int offset = i * 4;
                if (alpha == 255)
                {
                    bgra[offset] = (byte)color;
                    bgra[offset + 1] = (byte)(color >> 8);
                    bgra[offset + 2] = (byte)(color >> 16);
                    bgra[offset + 3] = 255;
                }
                else if (alpha != 0)
                {
                    // GetPixels returns straight alpha. The shared bitmap surface expects premultiplied BGRA.
                    bgra[offset] = (byte)(((color & 0xFF) * alpha + 127) / 255);
                    bgra[offset + 1] = (byte)((((color >> 8) & 0xFF) * alpha + 127) / 255);
                    bgra[offset + 2] = (byte)((((color >> 16) & 0xFF) * alpha + 127) / 255);
                    bgra[offset + 3] = (byte)alpha;
                }
            }
            Array.Clear(pixels);
            return new MediaLibraryThumbnail(width, height, bgra);
        }
        finally { software?.Dispose(); }
    }
}
