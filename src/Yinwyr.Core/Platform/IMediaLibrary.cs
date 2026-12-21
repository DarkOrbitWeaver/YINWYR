namespace Yinwyr.Core.Platform;

public sealed record MediaLibraryItem(
    string Id,
    string Name,
    string MimeType,
    long Size,
    long DurationMilliseconds,
    bool IsVideo,
    string ContentUri);

public sealed record MediaLibraryThumbnail(int Width, int Height, byte[] Pixels);

// Id null means Recents (every photo and video). Other ids are opaque bucket ids
// from ListAlbumsAsync. Albums come back with Recents first, then by newest item.
public sealed record MediaLibraryAlbum(string? Id, string Name, int Count);

// Platform photo/video index. Implementations return only metadata and bounded thumbnails;
// callers copy selected content into the encrypted staging pipeline immediately.
public interface IMediaLibrary
{
    bool IsLimitedAccess { get; }
    Task<bool> EnsureAccessAsync(CancellationToken ct = default);
    Task<bool> RequestMoreAccessAsync(CancellationToken ct = default);
    Task<IReadOnlyList<MediaLibraryAlbum>> ListAlbumsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<MediaLibraryItem>> ListAsync(int offset, int limit, string? albumId, CancellationToken ct = default);
    Task<MediaLibraryThumbnail?> LoadThumbnailAsync(MediaLibraryItem item, int maxEdge, CancellationToken ct = default);
}
