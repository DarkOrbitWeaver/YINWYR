using System.Buffers.Binary;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Media;

public enum MediaContainerKind { Unknown, Png, Jpeg, WebP, Gif, Mp4, WebM, Wav, Mp3, Flac, Ogg }

public sealed record MediaBudgetMetadata(MediaContainerKind Container, TimeSpan? Duration = null, int? Width = null, int? Height = null);

// Shared pre-decode policy for authenticated media bytes. Native decoders must
// receive only containers whose size, duration, dimensions and media type fit
// these bounds. When CleanMediaMetadata is enabled (the default), JPEG, PNG and
// WebP photos are cleaned locally via AttachmentMetadataCleaner before staging;
// original bytes are preserved when cleaning is off or for other media formats.
public static class AttachmentMediaBudget
{
    public const int MaxEncodedBytes = AttachmentDraft.MaxFileBytes;
    public const int MaxDimension = 4096;
    public const long MaxPixels = 3840L * 2160L;
    public const long MaxDurationMilliseconds = 4L * 60 * 60 * 1000;
    public const int MaxChannels = 8;
    public const int MaxSampleRate = 192_000;
    public const int MaxTracks = 32;
    public const string OriginalMetadataPolicy = "Original file; EXIF/GPS and other metadata are not removed.";
    private const int MaxElements = 4096;
    private const int MaxDepth = 6;

    public static MediaContainerKind Sniff(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return MediaContainerKind.Png;
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return MediaContainerKind.Jpeg;
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
            return MediaContainerKind.WebP;
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WAVE"u8))
            return MediaContainerKind.Wav;
        if (bytes.Length >= 6 && (bytes[..6].SequenceEqual("GIF87a"u8) || bytes[..6].SequenceEqual("GIF89a"u8)))
            return MediaContainerKind.Gif;
        if (bytes.Length >= 12 && bytes.Slice(4, 4).SequenceEqual("ftyp"u8))
            return MediaContainerKind.Mp4;
        if (bytes.Length >= 4 && bytes[..4].SequenceEqual(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }))
            return MediaContainerKind.WebM;
        if (bytes.Length >= 4 && bytes[..4].SequenceEqual("fLaC"u8))
            return MediaContainerKind.Flac;
        if (bytes.Length >= 4 && bytes[..4].SequenceEqual("OggS"u8))
            return MediaContainerKind.Ogg;
        if (LooksLikeMp3(bytes))
            return MediaContainerKind.Mp3;
        return MediaContainerKind.Unknown;
    }

    public static MediaBudgetMetadata Validate(byte[] encoded, AttachmentInfo info, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(encoded);
        ArgumentNullException.ThrowIfNull(info);
        ValidateEncodedSize(encoded, ct);
        string extension = Path.GetExtension(info.Name).ToLowerInvariant();
        return info.Kind switch
        {
            AttachmentKind.Image => ValidateImage(encoded, info.Name, ct),
            AttachmentKind.Video => ValidateVideo(encoded, info.Name, ct),
            AttachmentKind.Audio => ValidateAudio(encoded, info.Name, ct),
            _ => new MediaBudgetMetadata(Sniff(encoded))
        };
    }

    public static MediaBudgetMetadata ValidateImage(ReadOnlySpan<byte> encoded, string? fileName = null, CancellationToken ct = default)
    {
        ValidateEncodedSize(encoded, ct);
        MediaContainerKind container = Sniff(encoded);
        string? extension = string.IsNullOrEmpty(fileName) ? null : Path.GetExtension(fileName).ToLowerInvariant();
        MediaBudgetMetadata metadata = container switch
        {
            MediaContainerKind.Png when extension is null or ".png" => ValidatePng(encoded),
            MediaContainerKind.Jpeg when extension is null or ".jpg" or ".jpeg" => ValidateJpeg(encoded, ct),
            MediaContainerKind.WebP when extension is null or ".webp" => ValidateWebP(encoded, ct),
            MediaContainerKind.Gif when extension is null or ".gif" => ValidateGif(encoded),
            _ when extension is not null => throw new InvalidDataException("The image file does not match its name."),
            _ => throw new InvalidDataException("This image format cannot be previewed.")
        };
        if (metadata.Width is { } width && metadata.Height is { } height)
            ValidateDimensions(width, height, "image");
        return metadata;
    }

    public static MediaBudgetMetadata ValidateVideo(byte[] encoded, string? fileName = null, CancellationToken ct = default)
    {
        ValidateEncodedSize(encoded, ct);
        MediaContainerKind container = Sniff(encoded);
        string? extension = string.IsNullOrEmpty(fileName) ? null : Path.GetExtension(fileName).ToLowerInvariant();
        if (container == MediaContainerKind.Mp4 && extension is null or ".mp4" or ".mov")
            return ValidateMp4(encoded, requireVideo: true, requireAudio: false, ct);
        if (container == MediaContainerKind.WebM && extension is null or ".webm")
            return ValidateWebM(encoded, ct);
        throw new InvalidDataException("The video file does not match its name or format.");
    }

    public static MediaBudgetMetadata ValidateAudio(ReadOnlySpan<byte> encoded, string fileName, CancellationToken ct = default)
    {
        ValidateEncodedSize(encoded, ct);
        string extension = Path.GetExtension(fileName).ToLowerInvariant();
        MediaContainerKind container = Sniff(encoded);
        return (extension, container) switch
        {
            (".m4a", MediaContainerKind.Mp4) => ValidateMp4(encoded, requireVideo: false, requireAudio: true, ct),
            (".mp3", MediaContainerKind.Mp3) => ValidateMp3(encoded, ct),
            (".wav", MediaContainerKind.Wav) => ValidateWav(encoded, ct),
            (".flac", MediaContainerKind.Flac) => ValidateFlac(encoded, ct),
            (".ogg" or ".opus", MediaContainerKind.Ogg) => ValidateOgg(encoded, ct),
            _ => throw new InvalidDataException("The audio file does not match its name or format.")
        };
    }

    private static void ValidateEncodedSize(ReadOnlySpan<byte> encoded, CancellationToken ct)
    {
        if (encoded.Length is < 1 or > MaxEncodedBytes)
            throw new InvalidDataException("Media must be nonempty and no larger than 8 MiB.");
        ct.ThrowIfCancellationRequested();
    }

    private static void ValidateDimensions(int width, int height, string kind)
    {
        if (width is < 1 or > MaxDimension || height is < 1 or > MaxDimension ||
            (long)width * height > MaxPixels)
            throw new InvalidDataException($"The {kind} dimensions exceed the decoder budget.");
    }

    private static int BoundedInt(uint value, string message) =>
        value > int.MaxValue ? throw new InvalidDataException(message) : (int)value;

    private static int BoundedInt(ulong value, string message) =>
        value > int.MaxValue ? throw new InvalidDataException(message) : (int)value;

    private static void ValidateDuration(double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds <= 0 || milliseconds > MaxDurationMilliseconds)
            throw new InvalidDataException("The media duration is invalid or exceeds the decoder budget.");
    }

    private static MediaBudgetMetadata ValidatePng(ReadOnlySpan<byte> data)
    {
        if (data.Length < 33 || !data.Slice(12, 4).SequenceEqual("IHDR"u8))
            throw new InvalidDataException("The PNG header is incomplete.");
        int chunkLength = BoundedInt(BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4)), "The PNG header is malformed.");
        if (chunkLength < 13 || data.Length < 8 + 4 + 4 + chunkLength)
            throw new InvalidDataException("The PNG header is malformed.");
        int width = BoundedInt(BinaryPrimitives.ReadUInt32BigEndian(data.Slice(16, 4)), "The image dimensions exceed the decoder budget.");
        int height = BoundedInt(BinaryPrimitives.ReadUInt32BigEndian(data.Slice(20, 4)), "The image dimensions exceed the decoder budget.");
        return new MediaBudgetMetadata(MediaContainerKind.Png, Width: width, Height: height);
    }

    private static MediaBudgetMetadata ValidateJpeg(ReadOnlySpan<byte> data, CancellationToken ct)
    {
        int offset = 2;
        for (int markerCount = 0; markerCount < MaxElements; markerCount++)
        {
            ct.ThrowIfCancellationRequested();
            if (offset + 2 > data.Length || data[offset] != 0xFF)
                throw new InvalidDataException("The JPEG structure is malformed.");
            while (offset < data.Length && data[offset] == 0xFF) offset++;
            if (offset >= data.Length) break;
            byte marker = data[offset++];
            if (marker == 0xDA || marker == 0xD9) break;
            if (marker is 0x01 or >= 0xD0 and <= 0xD7) continue;
            if (offset + 2 > data.Length) throw new InvalidDataException("The JPEG segment is truncated.");
            int length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
            if (length < 2 || offset + length > data.Length)
                throw new InvalidDataException("The JPEG segment is malformed.");
            if (marker is >= 0xC0 and <= 0xC3 or >= 0xC5 and <= 0xC7 or >= 0xC9 and <= 0xCB or >= 0xCD and <= 0xCF)
            {
                if (length < 7) throw new InvalidDataException("The JPEG frame header is malformed.");
                int height = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 3, 2));
                int width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 5, 2));
                return new MediaBudgetMetadata(MediaContainerKind.Jpeg, Width: width, Height: height);
            }
            offset += length;
        }
        throw new InvalidDataException("The JPEG dimensions could not be verified.");
    }

    private static MediaBudgetMetadata ValidateWebP(ReadOnlySpan<byte> data, CancellationToken ct)
    {
        if (data.Length < 20) throw new InvalidDataException("The WebP header is incomplete.");
        long riffSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        if (riffSize < 4 || riffSize + 8 > data.Length)
            throw new InvalidDataException("The WebP container is truncated.");
        int offset = 12;
        for (int chunkCount = 0; chunkCount < 64; chunkCount++)
        {
            ct.ThrowIfCancellationRequested();
            if (offset + 8 > data.Length) break;
            var fourcc = data.Slice(offset, 4);
            int chunkSize = BoundedInt(BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4)), "The WebP chunk is malformed.");
            int payload = offset + 8;
            if (chunkSize < 0 || payload + chunkSize > data.Length)
                throw new InvalidDataException("The WebP chunk is malformed.");
            if (fourcc.SequenceEqual("VP8X"u8))
            {
                if (chunkSize < 10) throw new InvalidDataException("The WebP canvas header is malformed.");
                int width = 1 + (data[payload + 4] | data[payload + 5] << 8 | data[payload + 6] << 16);
                int height = 1 + (data[payload + 7] | data[payload + 8] << 8 | data[payload + 9] << 16);
                return new MediaBudgetMetadata(MediaContainerKind.WebP, Width: width, Height: height);
            }
            if (fourcc.SequenceEqual("VP8 "u8))
            {
                if (chunkSize < 10 || !data.Slice(payload + 3, 3).SequenceEqual(new byte[] { 0x9D, 0x01, 0x2A }))
                    throw new InvalidDataException("The WebP frame header is malformed.");
                int width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(payload + 6, 2)) & 0x3FFF;
                int height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(payload + 8, 2)) & 0x3FFF;
                return new MediaBudgetMetadata(MediaContainerKind.WebP, Width: width, Height: height);
            }
            if (fourcc.SequenceEqual("VP8L"u8))
            {
                if (chunkSize < 5 || data[payload] != 0x2F)
                    throw new InvalidDataException("The WebP lossless header is malformed.");
                uint bits = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payload + 1, 4));
                int width = (int)(bits & 0x3FFF) + 1;
                int height = (int)((bits >> 14) & 0x3FFF) + 1;
                return new MediaBudgetMetadata(MediaContainerKind.WebP, Width: width, Height: height);
            }
            offset = payload + chunkSize + (chunkSize & 1);
        }
        throw new InvalidDataException("The WebP dimensions could not be verified.");
    }

    private static MediaBudgetMetadata ValidateGif(ReadOnlySpan<byte> data)
    {
        if (data.Length < 10) throw new InvalidDataException("The GIF header is incomplete.");
        int width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8, 2));
        return new MediaBudgetMetadata(MediaContainerKind.Gif, Width: width, Height: height);
    }

    private sealed class Mp4State
    {
        public int Boxes;
        public int Tracks;
        public bool HasMovieHeader;
        public bool HasVideo;
        public bool HasAudio;
        public uint Timescale;
        public ulong Duration;
        public int Width;
        public int Height;
        public uint CurrentMediaTimescale;
        public ulong CurrentSampleTicks;
        public double MaxTrackDurationMs;
    }

    private static MediaBudgetMetadata ValidateMp4(ReadOnlySpan<byte> data, bool requireVideo, bool requireAudio,
        CancellationToken ct)
    {
        if (data.Length < 12 || !data.Slice(4, 4).SequenceEqual("ftyp"u8))
            throw new InvalidDataException("The MP4 header is invalid.");
        var state = new Mp4State();
        ScanMp4Boxes(data, 0, data.Length, 0, state, ct);
        if (!state.HasMovieHeader || state.Timescale == 0 || state.Duration == 0)
            throw new InvalidDataException("The MP4 duration could not be verified.");
        double durationMs = state.Duration * 1000.0 / state.Timescale;
        ValidateDuration(durationMs);
        if (state.MaxTrackDurationMs > MaxDurationMilliseconds)
            throw new InvalidDataException("The MP4 sample table exceeds the decoder duration budget.");
        if (requireVideo)
        {
            if (!state.HasVideo || state.Width == 0 || state.Height == 0)
                throw new InvalidDataException("The MP4 contains no verifiable video track.");
            ValidateDimensions(state.Width, state.Height, "video");
        }
        if (requireAudio && !state.HasAudio)
            throw new InvalidDataException("The MP4 contains no audio track.");
        return new MediaBudgetMetadata(MediaContainerKind.Mp4, TimeSpan.FromMilliseconds(durationMs),
            requireVideo ? state.Width : null, requireVideo ? state.Height : null);
    }

    private static void ScanMp4Boxes(ReadOnlySpan<byte> data, int start, int end, int depth, Mp4State state,
        CancellationToken ct)
    {
        int offset = start;
        while (offset + 8 <= end)
        {
            ct.ThrowIfCancellationRequested();
            if (++state.Boxes > MaxElements) throw new InvalidDataException("The MP4 container has too many boxes.");
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
            int header = 8;
            long size;
            if (size32 == 1)
            {
                if (offset + 16 > end) throw new InvalidDataException("The MP4 box header is truncated.");
                ulong extended = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset + 8, 8));
                if (extended > int.MaxValue) throw new InvalidDataException("The MP4 box is too large.");
                size = (long)extended;
                header = 16;
            }
            else if (size32 == 0) size = end - offset;
            else size = size32;
            if (size < header || size > end - offset)
                throw new InvalidDataException("The MP4 box is truncated or malformed.");
            var type = data.Slice(offset + 4, 4);
            var payload = data.Slice(offset + header, (int)size - header);
            if (type.SequenceEqual("trak"u8))
            {
                if (++state.Tracks > MaxTracks) throw new InvalidDataException("The MP4 has too many tracks.");
                if (depth >= MaxDepth) throw new InvalidDataException("The MP4 container is nested too deeply.");
                state.CurrentMediaTimescale = 0;
                state.CurrentSampleTicks = 0;
                ScanMp4Boxes(payload, 0, payload.Length, depth + 1, state, ct);
                if (state.CurrentMediaTimescale > 0 && state.CurrentSampleTicks > 0)
                {
                    double trackMs = state.CurrentSampleTicks * 1000.0 / state.CurrentMediaTimescale;
                    if (!double.IsFinite(trackMs) || trackMs > MaxDurationMilliseconds)
                        throw new InvalidDataException("The MP4 track exceeds the decoder duration budget.");
                    state.MaxTrackDurationMs = Math.Max(state.MaxTrackDurationMs, trackMs);
                }
            }
            else if (type.SequenceEqual("mvhd"u8)) ReadMp4MovieHeader(payload, state);
            else if (type.SequenceEqual("tkhd"u8)) ReadMp4TrackHeader(payload, state);
            else if (type.SequenceEqual("mdhd"u8)) ReadMp4MediaHeader(payload, state);
            else if (type.SequenceEqual("stts"u8)) ReadMp4SampleTable(payload, state);
            else if (type.SequenceEqual("hdlr"u8)) ReadMp4Handler(payload, state);
            else if (type.SequenceEqual("moov"u8) || type.SequenceEqual("mdia"u8) ||
                     type.SequenceEqual("minf"u8) || type.SequenceEqual("stbl"u8))
            {
                if (depth >= MaxDepth) throw new InvalidDataException("The MP4 container is nested too deeply.");
                ScanMp4Boxes(payload, 0, payload.Length, depth + 1, state, ct);
            }
            offset += (int)size;
        }
        if (offset != end && !IsZeroPadding(data[offset..end]))
            throw new InvalidDataException("The MP4 container has a truncated trailing box.");
    }

    private static bool IsZeroPadding(ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes) if (value != 0) return false;
        return true;
    }

    private static void ReadMp4MovieHeader(ReadOnlySpan<byte> payload, Mp4State state)
    {
        if (state.HasMovieHeader || payload.Length < 20)
            throw new InvalidDataException("The MP4 movie header is malformed.");
        uint scale;
        ulong duration;
        if (payload[0] == 1)
        {
            if (payload.Length < 32) throw new InvalidDataException("The MP4 movie header is truncated.");
            scale = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(20, 4));
            duration = BinaryPrimitives.ReadUInt64BigEndian(payload.Slice(24, 8));
        }
        else
        {
            scale = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(12, 4));
            duration = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(16, 4));
        }
        state.HasMovieHeader = true;
        state.Timescale = scale;
        state.Duration = duration;
    }

    private static void ReadMp4TrackHeader(ReadOnlySpan<byte> payload, Mp4State state)
    {
        if (payload.Length < 4) throw new InvalidDataException("The MP4 track header is malformed.");
        int offset = payload[0] == 1 ? 88 : 76;
        if (payload.Length < offset + 8) return;
        int width = (int)(BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(offset, 4)) >> 16);
        int height = (int)(BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(offset + 4, 4)) >> 16);
        if (width <= 0 || height <= 0) return;
        ValidateDimensions(width, height, "video");
        state.Width = Math.Max(state.Width, width);
        state.Height = Math.Max(state.Height, height);
    }

    private static void ReadMp4MediaHeader(ReadOnlySpan<byte> payload, Mp4State state)
    {
        if (payload.Length < 20) throw new InvalidDataException("The MP4 media header is malformed.");
        state.CurrentMediaTimescale = payload[0] == 1
            ? (payload.Length >= 32 ? BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(20, 4)) : throw new InvalidDataException("The MP4 media header is truncated."))
            : BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(12, 4));
    }

    private static void ReadMp4SampleTable(ReadOnlySpan<byte> payload, Mp4State state)
    {
        if (payload.Length < 8) throw new InvalidDataException("The MP4 sample table is malformed.");
        uint entries = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4));
        if (entries > 4096 || payload.Length < 8 + entries * 8L)
            throw new InvalidDataException("The MP4 sample table is too large or truncated.");
        ulong ticks = state.CurrentSampleTicks;
        for (uint i = 0; i < entries; i++)
        {
            uint count = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(8 + (int)i * 8, 4));
            uint delta = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(12 + (int)i * 8, 4));
            ulong add = (ulong)count * delta;
            if (ulong.MaxValue - ticks < add) throw new InvalidDataException("The MP4 sample table overflowed.");
            ticks += add;
        }
        state.CurrentSampleTicks = ticks;
    }

    private static void ReadMp4Handler(ReadOnlySpan<byte> payload, Mp4State state)
    {
        if (payload.Length < 12) return;
        var handler = payload.Slice(8, 4);
        if (handler.SequenceEqual("vide"u8)) state.HasVideo = true;
        else if (handler.SequenceEqual("soun"u8)) state.HasAudio = true;
    }

    // WebM and FLAC duration fields are declared container metadata, so they are
    // advisory limits in addition to the hard 8 MiB encoded-byte cap. MP4 tracks
    // are also checked against stts sample tables when present.
    private static MediaBudgetMetadata ValidateWebM(byte[] data, CancellationToken ct)
    {
        byte[] bytes = data;
        int offset = 0;
        if (!TryReadEbmlElement(bytes, ref offset, bytes.Length, out uint headerId, out long headerSize,
                out int headerPayload, out bool unknown) || headerId != 0x1A45DFA3 || unknown ||
            headerSize > 1_000_000)
            throw new InvalidDataException("The WebM header is invalid.");
        bool isWebM = false;
        WalkWebMChildren(bytes, headerPayload, headerPayload + (int)headerSize, 1, (id, start, length) =>
        {
            if (id == 0x4282)
                isWebM = length >= 4 && bytes.AsSpan(start, length).SequenceEqual("webm"u8);
        }, ct);
        if (!isWebM) throw new InvalidDataException("The WebM document type is invalid.");
        offset = headerPayload + (int)headerSize;
        while (offset < bytes.Length)
        {
            if (!TryReadEbmlElement(bytes, ref offset, bytes.Length, out uint id, out long size, out int payload,
                    out unknown)) throw new InvalidDataException("The WebM container is truncated.");
            if (id == 0x18538067)
            {
                if (!unknown && (size < 0 || size > bytes.Length - payload))
                    throw new InvalidDataException("The WebM segment is truncated.");
                int segmentEnd = unknown ? bytes.Length : payload + (int)size;
                return ParseWebMSegment(bytes, payload, segmentEnd, ct);
            }
            if (unknown || payload + size > bytes.Length) throw new InvalidDataException("The WebM container is malformed.");
            offset = payload + (int)size;
        }
        throw new InvalidDataException("The WebM segment is missing.");
    }

    private static MediaBudgetMetadata ParseWebMSegment(byte[] data, int start, int end, CancellationToken ct)
    {
        double? duration = null;
        bool hasVideoTrack = false;
        int videoWidth = 0, videoHeight = 0;
        int trackCount = 0;
        WalkWebMChildren(data, start, end, 1, (id, payload, length) =>
        {
            if (id == 0x1549A966)
            {
                double scale = 1_000_000;
                double? rawDuration = null;
                WalkWebMChildren(data, payload, payload + length, 2, (child, childPayload, childLength) =>
                {
                    if (child == 0x2AD7B1) scale = ReadBigEndianUnsigned(data.AsSpan(childPayload, childLength));
                    else if (child == 0x4489) rawDuration = ReadBigEndianFloat(data.AsSpan(childPayload, childLength));
                }, ct);
                if (scale <= 0 || rawDuration is not { } value || !double.IsFinite(value) || value <= 0)
                    throw new InvalidDataException("The WebM duration could not be verified.");
                duration = value * scale / 1_000_000.0;
            }
            else if (id == 0x1654AE6B)
            {
                WalkWebMChildren(data, payload, payload + length, 2, (entry, entryPayload, entryLength) =>
                {
                    if (entry != 0xAE) return;
                    if (++trackCount > MaxTracks) throw new InvalidDataException("The WebM has too many tracks.");
                    int trackType = 0;
                    int width = 0, height = 0;
                    WalkWebMChildren(data, entryPayload, entryPayload + entryLength, 3,
                        (field, fieldPayload, fieldLength) =>
                        {
                            if (field == 0x83) trackType = BoundedInt(ReadBigEndianUnsigned(data.AsSpan(fieldPayload, fieldLength)), "The WebM track type is invalid.");
                            else if (field == 0xE0)
                            {
                                WalkWebMChildren(data, fieldPayload, fieldPayload + fieldLength, 4,
                                    (videoField, videoPayload, videoLength) =>
                                    {
                                        if (videoField == 0xB0) width = BoundedInt(ReadBigEndianUnsigned(data.AsSpan(videoPayload, videoLength)), "The WebM dimensions exceed the decoder budget.");
                                        else if (videoField == 0xBA) height = BoundedInt(ReadBigEndianUnsigned(data.AsSpan(videoPayload, videoLength)), "The WebM dimensions exceed the decoder budget.");
                                    }, ct);
                            }
                        }, ct);
                    if (trackType == 1)
                    {
                        if (width <= 0 || height <= 0)
                            throw new InvalidDataException("The WebM video track has no verifiable dimensions.");
                        ValidateDimensions(width, height, "video");
                        hasVideoTrack = true;
                        videoWidth = Math.Max(videoWidth, width);
                        videoHeight = Math.Max(videoHeight, height);
                    }
                }, ct);
            }
        }, ct, allowUnknownClusterTail: true);
        if (duration is not { } milliseconds)
            throw new InvalidDataException("The WebM duration could not be verified.");
        ValidateDuration(milliseconds);
        if (!hasVideoTrack)
            throw new InvalidDataException("The WebM contains no verifiable video track.");
        return new MediaBudgetMetadata(MediaContainerKind.WebM, TimeSpan.FromMilliseconds(milliseconds),
            videoWidth, videoHeight);
    }

    private static void WalkWebMChildren(byte[] data, int start, int end, int depth,
        Action<uint, int, int> visit, CancellationToken ct, bool allowUnknownClusterTail = false)
    {
        if (depth > MaxDepth) throw new InvalidDataException("The WebM container is nested too deeply.");
        int offset = start;
        int elements = 0;
        while (offset < end)
        {
            ct.ThrowIfCancellationRequested();
            if (++elements > MaxElements)
                throw new InvalidDataException("The WebM container has too many elements.");
            if (!TryReadEbmlElement(data, ref offset, end, out uint id, out long size, out int payload, out bool unknown))
                throw new InvalidDataException("The WebM element is truncated or malformed.");
            if (unknown)
            {
                if (allowUnknownClusterTail && id == 0x1F43B675) break;
                throw new InvalidDataException("The WebM element has an unknown size.");
            }
            if (size < 0 || payload + size > end)
                throw new InvalidDataException("The WebM element exceeds its parent.");
            visit(id, payload, (int)size);
            offset = payload + (int)size;
        }
        if (offset != end) throw new InvalidDataException("The WebM element has trailing bytes.");
    }

    private static bool TryReadEbmlElement(byte[] data, ref int offset, int end, out uint id,
        out long size, out int payload, out bool unknown)
    {
        id = 0; size = 0; payload = 0; unknown = false;
        if (offset >= end || !TryReadEbmlId(data.AsSpan(), ref offset, end, out ulong idValue) ||
            !TryReadEbmlSize(data.AsSpan(), ref offset, end, out ulong sizeValue, out unknown))
            return false;
        id = (uint)idValue;
        payload = offset;
        if (unknown) return true;
        if (sizeValue > int.MaxValue || sizeValue > (ulong)(end - payload)) return false;
        size = (long)sizeValue;
        return true;
    }

    private static bool TryReadEbmlId(ReadOnlySpan<byte> data, ref int offset, int end, out ulong value)
    {
        value = 0;
        if (offset >= end) return false;
        byte first = data[offset];
        int length = first switch
        {
            >= 0x80 => 1,
            >= 0x40 => 2,
            >= 0x20 => 3,
            >= 0x10 => 4,
            _ => 0
        };
        if (length == 0 || offset + length > end) return false;
        for (int i = 0; i < length; i++) value = value << 8 | data[offset + i];
        offset += length;
        return true;
    }

    private static bool TryReadEbmlSize(ReadOnlySpan<byte> data, ref int offset, int end, out ulong value,
        out bool unknown)
    {
        value = 0;
        unknown = false;
        if (offset >= end) return false;
        byte first = data[offset];
        int length = 1;
        byte mask = 0x80;
        while (length <= 8 && (first & mask) == 0)
        {
            length++;
            mask >>= 1;
        }
        if (length > 8 || offset + length > end) return false;
        value = (ulong)(first & (mask - 1));
        for (int i = 1; i < length; i++) value = value << 8 | data[offset + i];
        ulong maximum = length == 8 ? (1UL << 56) - 1 : (1UL << (7 * length)) - 1;
        unknown = value == maximum;
        offset += length;
        return true;
    }

    private static ulong ReadBigEndianUnsigned(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > 8) throw new InvalidDataException("The media integer is malformed.");
        ulong value = 0;
        foreach (byte b in bytes) value = value << 8 | b;
        return value;
    }

    private static double ReadBigEndianFloat(ReadOnlySpan<byte> bytes) => bytes.Length switch
    {
        4 => BinaryPrimitives.ReadSingleBigEndian(bytes),
        8 => BinaryPrimitives.ReadDoubleBigEndian(bytes),
        _ => throw new InvalidDataException("The media duration field is malformed.")
    };

    private static MediaBudgetMetadata ValidateWav(ReadOnlySpan<byte> data, CancellationToken ct)
    {
        if (data.Length < 44) throw new InvalidDataException("The WAV header is incomplete.");
        uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        if (riffSize < 4 || (long)riffSize + 8 > data.Length)
            throw new InvalidDataException("The WAV container is truncated.");
        bool hasFormat = false, hasData = false;
        int channels = 0, sampleRate = 0, byteRate = 0, bits = 0;
        long dataSize = 0;
        int offset = 12;
        int chunks = 0;
        while (offset + 8 <= data.Length)
        {
            ct.ThrowIfCancellationRequested();
            if (++chunks > 256) throw new InvalidDataException("The WAV has too many chunks.");
            var fourcc = data.Slice(offset, 4);
            int size = BoundedInt(BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4)), "The WAV chunk is malformed.");
            int payload = offset + 8;
            if (size < 0 || payload + size > data.Length)
                throw new InvalidDataException("The WAV chunk is malformed.");
            if (fourcc.SequenceEqual("fmt "u8))
            {
                if (size < 16) throw new InvalidDataException("The WAV format chunk is incomplete.");
                int format = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(payload, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(payload + 2, 2));
                sampleRate = BoundedInt(BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payload + 4, 4)), "The WAV format parameters exceed the decoder budget.");
                byteRate = BoundedInt(BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payload + 8, 4)), "The WAV format parameters exceed the decoder budget.");
                int blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(payload + 12, 2));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(payload + 14, 2));
                if (format is not (1 or 3 or 0xFFFE) || channels is < 1 or > MaxChannels ||
                    sampleRate is < 8000 or > MaxSampleRate || bits is < 8 or > 64 || bits % 8 != 0 ||
                    blockAlign != channels * (bits / 8) || byteRate <= 0 || byteRate != sampleRate * blockAlign)
                    throw new InvalidDataException("The WAV format parameters exceed the decoder budget.");
                hasFormat = true;
            }
            else if (fourcc.SequenceEqual("data"u8))
            {
                if (size <= 0) throw new InvalidDataException("The WAV contains no audio data.");
                dataSize = size;
                hasData = true;
            }
            offset = payload + size + (size & 1);
        }
        if (!hasFormat || !hasData || byteRate <= 0)
            throw new InvalidDataException("The WAV format or audio data is missing.");
        double durationMs = dataSize * 1000.0 / byteRate;
        ValidateDuration(durationMs);
        return new MediaBudgetMetadata(MediaContainerKind.Wav, TimeSpan.FromMilliseconds(durationMs));
    }

    private static MediaBudgetMetadata ValidateMp3(ReadOnlySpan<byte> data, CancellationToken ct)
    {
        int offset = 0;
        if (data.Length >= 10 && data[..3].SequenceEqual("ID3"u8))
        {
            if (data[3] == 0xFF || data[4] == 0xFF || ((data[6] | data[7] | data[8] | data[9]) & 0x80) != 0)
                throw new InvalidDataException("The MP3 ID3 header is malformed.");
            int tagSize = data[6] << 21 | data[7] << 14 | data[8] << 7 | data[9];
            int total = 10 + tagSize + ((data[5] & 0x10) != 0 ? 10 : 0);
            if (total > data.Length) throw new InvalidDataException("The MP3 ID3 tag is truncated.");
            offset = total;
        }
        int frames = 0, sampleRate = 0, channels = 0, samplesPerFrame = 0;
        while (offset + 4 <= data.Length)
        {
            ct.ThrowIfCancellationRequested();
            if (data.Length - offset <= 128 && data.Slice(offset, 3).SequenceEqual("TAG"u8)) break;
            if (data.Length - offset >= 8 && data.Slice(offset, 8).SequenceEqual("APETAGEX"u8)) break;
            uint header = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
            if (!TryParseMp3Frame(header, out int frameRate, out int bitrateKbps, out int frameChannels,
                    out int frameBytes, out int frameSamples) ||
                frameBytes < 4 || frameBytes > data.Length - offset)
            {
                if (IsAllowedMp3Trailer(data[offset..])) break;
                throw new InvalidDataException("The MP3 contains an invalid frame.");
            }
            if (frames == 0)
            {
                sampleRate = frameRate; channels = frameChannels; samplesPerFrame = frameSamples;
            }
            else if (sampleRate != frameRate || samplesPerFrame != frameSamples)
                throw new InvalidDataException("The MP3 stream changes format unexpectedly.");
            frames++;
            offset += frameBytes;
            double durationMs = frames * (double)samplesPerFrame * 1000 / sampleRate;
            ValidateDuration(durationMs);
            if (frames > 100_000) throw new InvalidDataException("The MP3 has too many frames.");
            _ = bitrateKbps;
        }
        if (frames == 0 || sampleRate is < 8000 or > MaxSampleRate || channels is < 1 or > MaxChannels)
            throw new InvalidDataException("The MP3 stream is missing valid audio frames.");
        double totalMs = frames * (double)samplesPerFrame * 1000 / sampleRate;
        return new MediaBudgetMetadata(MediaContainerKind.Mp3, TimeSpan.FromMilliseconds(totalMs));
    }

    private static bool IsAllowedMp3Trailer(ReadOnlySpan<byte> remaining)
    {
        if (remaining.Length <= 128 && remaining[..3].SequenceEqual("TAG"u8)) return true;
        if (remaining.Length >= 8 && remaining[..8].SequenceEqual("APETAGEX"u8)) return true;
        foreach (byte b in remaining) if (b != 0) return false;
        return true;
    }

    private static bool LooksLikeMp3(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[..3].SequenceEqual("ID3"u8)) return true;
        if (bytes.Length < 4) return false;
        uint header = BinaryPrimitives.ReadUInt32BigEndian(bytes[..4]);
        return TryParseMp3Frame(header, out _, out _, out _, out _, out _);
    }

    private static bool TryParseMp3Frame(uint header, out int sampleRate, out int bitrateKbps,
        out int channels, out int frameBytes, out int samplesPerFrame)
    {
        sampleRate = 0; bitrateKbps = 0; channels = 0; frameBytes = 0; samplesPerFrame = 0;
        if ((header & 0xFFE00000) != 0xFFE00000) return false;
        int versionBits = (int)(header >> 19) & 3;
        int layerBits = (int)(header >> 17) & 3;
        if (versionBits == 1 || layerBits == 0) return false;
        int bitrateIndex = (int)(header >> 12) & 15;
        int rateIndex = (int)(header >> 10) & 3;
        if (bitrateIndex is 0 or 15 || rateIndex == 3) return false;
        bool mpeg1 = versionBits == 3;
        sampleRate = versionBits switch
        {
            3 => rateIndex switch { 0 => 44100, 1 => 48000, _ => 32000 },
            2 => rateIndex switch { 0 => 22050, 1 => 24000, _ => 16000 },
            _ => rateIndex switch { 0 => 11025, 1 => 12000, _ => 8000 }
        };
        int[] rates = mpeg1
            ? (layerBits == 3 ? [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448, 0]
                : layerBits == 2 ? [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 0]
                : [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0])
            : layerBits == 3 ? [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256, 0]
            : [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];
        bitrateKbps = rates[bitrateIndex];
        samplesPerFrame = layerBits == 3 ? 384 : layerBits == 2 ? 1152 : mpeg1 ? 1152 : 576;
        int bitrate = bitrateKbps * 1000;
        int padding = (int)(header >> 9) & 1;
        frameBytes = layerBits == 3
            ? (12 * bitrate / sampleRate + padding) * 4
            : (samplesPerFrame / 8) * bitrate / sampleRate + padding;
        channels = (((header >> 6) & 3) == 3) ? 1 : 2;
        return frameBytes >= 4 && sampleRate is >= 8000 and <= MaxSampleRate;
    }

    private static MediaBudgetMetadata ValidateFlac(ReadOnlySpan<byte> data, CancellationToken ct)
    {
        if (data.Length < 42 || !data[..4].SequenceEqual("fLaC"u8))
            throw new InvalidDataException("The FLAC header is invalid.");
        int offset = 4;
        bool sawStreamInfo = false;
        bool sawLast = false;
        int sampleRate = 0, channels = 0, bits = 0;
        ulong totalSamples = 0;
        for (int blocks = 0; blocks < 64 && offset + 4 <= data.Length; blocks++)
        {
            ct.ThrowIfCancellationRequested();
            byte header = data[offset];
            bool last = (header & 0x80) != 0;
            int type = header & 0x7F;
            int length = data[offset + 1] << 16 | data[offset + 2] << 8 | data[offset + 3];
            offset += 4;
            if (length < 0 || length > data.Length - offset)
                throw new InvalidDataException("The FLAC metadata block is malformed.");
            if (blocks == 0 && type != 0)
                throw new InvalidDataException("The FLAC stream info is missing.");
            if (type == 0)
            {
                if (sawStreamInfo || length < 34) throw new InvalidDataException("The FLAC stream info is malformed.");
                ulong packed = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset + 10, 8));
                sampleRate = (int)((packed >> 44) & 0xFFFFF);
                channels = (int)((packed >> 41) & 7) + 1;
                bits = (int)((packed >> 36) & 31) + 1;
                totalSamples = packed & 0xFFFFFFFFF;
                if (sampleRate is < 8000 or > MaxSampleRate || channels is < 1 or > MaxChannels ||
                    bits is < 4 or > 32 || totalSamples == 0)
                    throw new InvalidDataException("The FLAC stream parameters exceed the decoder budget.");
                sawStreamInfo = true;
            }
            offset += length;
            if (last)
            {
                sawLast = true;
                break;
            }
        }
        if (!sawStreamInfo || !sawLast || offset >= data.Length)
            throw new InvalidDataException("The FLAC audio stream is incomplete.");
        double durationMs = totalSamples * 1000.0 / sampleRate;
        ValidateDuration(durationMs);
        return new MediaBudgetMetadata(MediaContainerKind.Flac, TimeSpan.FromMilliseconds(durationMs));
    }

    private static MediaBudgetMetadata ValidateOgg(ReadOnlySpan<byte> data, CancellationToken ct)
    {
        if (data.Length < 27 || !data[..4].SequenceEqual("OggS"u8))
            throw new InvalidDataException("The Ogg header is invalid.");
        int offset = 0;
        int pages = 0;
        uint? firstSerial = null;
        bool codecKnown = false;
        int channels = 0, sampleRate = 0;
        long lastGranule = -1;
        while (offset + 27 <= data.Length)
        {
            ct.ThrowIfCancellationRequested();
            if (++pages > MaxElements) throw new InvalidDataException("The Ogg has too many pages.");
            if (!data.Slice(offset, 4).SequenceEqual("OggS"u8) || data[offset + 4] != 0)
                throw new InvalidDataException("The Ogg page header is malformed.");
            byte headerType = data[offset + 5];
            long granule = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset + 6, 8));
            uint serial = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 14, 4));
            int segments = data[offset + 26];
            int table = offset + 27;
            if (table + segments > data.Length)
                throw new InvalidDataException("The Ogg lacing table is truncated.");
            int payloadLength = 0;
            for (int i = 0; i < segments; i++) payloadLength += data[table + i];
            int payload = table + segments;
            if (payloadLength > data.Length - payload)
                throw new InvalidDataException("The Ogg page payload is truncated.");
            firstSerial ??= serial;
            if (serial == firstSerial)
            {
                if (!codecKnown)
                {
                    if ((headerType & 0x01) != 0 || segments == 0)
                        throw new InvalidDataException("The Ogg identification header is malformed.");
                    int packetLength = data[table];
                    if (packetLength == 255 || packetLength > payloadLength)
                        throw new InvalidDataException("The Ogg identification header is fragmented.");
                    var packet = data.Slice(payload, packetLength);
                    if (packet.Length >= 19 && packet[..8].SequenceEqual("OpusHead"u8))
                    {
                        if (packet[8] != 1) throw new InvalidDataException("The Opus header version is unsupported.");
                        channels = packet[9];
                        sampleRate = 48000;
                        codecKnown = true;
                    }
                    else if (packet.Length >= 30 && packet[0] == 1 && packet.Slice(1, 6).SequenceEqual("vorbis"u8))
                    {
                        channels = packet[11];
                        sampleRate = BoundedInt(BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(12, 4)), "The Ogg audio parameters exceed the decoder budget.");
                        codecKnown = true;
                    }
                    else throw new InvalidDataException("The Ogg audio codec is not supported.");
                    if (channels is < 1 or > MaxChannels || sampleRate is < 8000 or > MaxSampleRate)
                        throw new InvalidDataException("The Ogg audio parameters exceed the decoder budget.");
                }
                if (granule >= 0) lastGranule = granule;
            }
            offset = payload + payloadLength;
        }
        if (!codecKnown || lastGranule < 0)
            throw new InvalidDataException("The Ogg duration could not be verified.");
        double durationMs = lastGranule * 1000.0 / sampleRate;
        ValidateDuration(durationMs);
        return new MediaBudgetMetadata(MediaContainerKind.Ogg, TimeSpan.FromMilliseconds(durationMs));
    }
}
