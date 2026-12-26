using Avalonia.Media.Imaging;
using Yinwyr.Core.Media;

namespace Yinwyr.Views;

// Caches decoded peer avatar bitmaps keyed by (accountId, revision) so profile updates
// bust stale bitmaps immediately without reloading unchanged images.
public sealed class PeerAvatarCache
{
    private const int MaxEntries = 64;
    // Our own pictures are at most 512 pixels a side. The bytes come from a contact, and a small file can
    // declare a picture large enough to use up memory.
    private const int MaxEdge = 1024;
    private readonly object gate = new();
    private readonly Dictionary<string, (long Revision, Bitmap Bitmap)> entries = new(StringComparer.Ordinal);
    private readonly LinkedList<string> lru = new();

    public Bitmap? Get(string accountId, long revision)
    {
        if (string.IsNullOrEmpty(accountId) || revision <= 0) return null;
        lock (gate)
        {
            if (entries.TryGetValue(accountId, out var entry) && entry.Revision == revision)
            {
                lru.Remove(accountId);
                lru.AddLast(accountId);
                return entry.Bitmap;
            }
            return null;
        }
    }

    public Bitmap? Put(string accountId, long revision, byte[]? encodedBytes)
    {
        if (string.IsNullOrEmpty(accountId) || revision <= 0 || encodedBytes is not { Length: > 0 })
            return null;
        Bitmap? decoded;
        try
        {
            var image = AttachmentMediaBudget.ValidateImage(encodedBytes);
            if (image is not { Width: > 0 and <= MaxEdge, Height: > 0 and <= MaxEdge }) return null;
            using var ms = new MemoryStream(encodedBytes, writable: false);
            decoded = new Bitmap(ms);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or ArgumentException)
        {
            return null;
        }

        Bitmap? evicted = null;
        lock (gate)
        {
            if (entries.TryGetValue(accountId, out var existing))
            {
                if (existing.Revision > revision)
                {
                    decoded.Dispose();
                    return existing.Bitmap;
                }
                if (existing.Revision == revision)
                {
                    decoded.Dispose();
                    return existing.Bitmap;
                }
                evicted = existing.Bitmap;
                lru.Remove(accountId);
            }
            entries[accountId] = (revision, decoded);
            lru.AddLast(accountId);
            while (entries.Count > MaxEntries && lru.First is { } oldest)
            {
                string oldKey = oldest.Value;
                lru.RemoveFirst();
                if (entries.Remove(oldKey, out var oldEntry))
                    oldEntry.Bitmap.Dispose();
            }
        }
        evicted?.Dispose();
        return decoded;
    }

    public void Invalidate(string accountId)
    {
        Bitmap? disposed = null;
        lock (gate)
        {
            if (entries.Remove(accountId, out var existing))
            {
                disposed = existing.Bitmap;
                lru.Remove(accountId);
            }
        }
        disposed?.Dispose();
    }

    public void Clear()
    {
        List<Bitmap> toDispose;
        lock (gate)
        {
            toDispose = entries.Values.Select(v => v.Bitmap).ToList();
            entries.Clear();
            lru.Clear();
        }
        foreach (var b in toDispose) b.Dispose();
    }
}
