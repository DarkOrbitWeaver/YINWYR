using System.Text;

namespace Yinwyr.Core.Crypto;

// Pure-C# ISO/IEC 18004 QR Code Model 2 encoder (Versions 1..15, ECC Level M, Byte Mode)
// and luminance-frame decoder. Zero external dependencies.
public static class QrCodeCodec
{
    private readonly record struct VersionSpec(
        int Version,
        int TotalCodewords,
        int EccPerBlock,
        int Group1Blocks,
        int Group1Data,
        int Group2Blocks,
        int Group2Data,
        int[] AlignmentCenters)
    {
        public int TotalDataCodewords => Group1Blocks * Group1Data + Group2Blocks * Group2Data;
        public int Size => 17 + 4 * Version;
    }

    // ISO/IEC 18004 Table 9 for ECC Level M, Versions 1..15.
    private static readonly VersionSpec[] Specs =
    [
        new(1,  26, 10, 1, 16, 0,  0, []),
        new(2,  44, 16, 1, 28, 0,  0, [6, 18]),
        new(3,  70, 26, 1, 44, 0,  0, [6, 22]),
        new(4, 100, 18, 2, 32, 0,  0, [6, 26]),
        new(5, 134, 24, 2, 43, 0,  0, [6, 30]),
        new(6, 172, 16, 4, 27, 0,  0, [6, 34]),
        new(7, 196, 18, 4, 31, 0,  0, [6, 22, 38]),
        new(8, 242, 22, 2, 38, 2, 39, [6, 24, 42]),
        new(9, 292, 22, 3, 36, 2, 37, [6, 26, 46]),
        new(10, 346, 26, 4, 43, 1, 44, [6, 28, 50]),
        new(11, 404, 30, 1, 50, 4, 51, [6, 30, 54]),
        new(12, 466, 22, 6, 36, 2, 37, [6, 32, 58]),
        new(13, 532, 22, 8, 37, 1, 38, [6, 34, 62]),
        new(14, 581, 24, 4, 40, 5, 41, [6, 26, 46, 66]),
        new(15, 655, 24, 5, 41, 5, 42, [6, 26, 48, 70]),
    ];

    private static readonly byte[] GfExp = new byte[512];
    private static readonly byte[] GfLog = new byte[256];

    static QrCodeCodec()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            GfExp[i] = (byte)x;
            GfLog[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0) x ^= 0x11D;
        }
        for (int i = 255; i < 512; i++) GfExp[i] = GfExp[i - 255];
    }

    private static byte GfMul(byte a, byte b) => a == 0 || b == 0 ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];

    public static bool[,] Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        byte[] data = System.Text.Encoding.UTF8.GetBytes(text);
        var spec = SelectSpec(data.Length);
        byte[] codewords = EncodeDataCodewords(data, spec);
        byte[] interleaved = AddEccAndInterleave(codewords, spec);

        int size = spec.Size;
        var modules = new bool[size, size];
        var isFunc = new bool[size, size];

        DrawFunctionPatterns(modules, isFunc, spec);
        DrawCodewords(modules, isFunc, interleaved);

        int bestMask = 0;
        int bestPenalty = int.MaxValue;
        var bestModules = new bool[size, size];
        for (int mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])modules.Clone();
            ApplyMask(candidate, isFunc, mask);
            DrawFormatBits(candidate, mask);
            int penalty = ComputePenalty(candidate);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
                bestModules = candidate;
            }
        }
        return bestModules;
    }

    public static bool[,] EncodeWithQuietZone(string text, int quietModules = 4)
    {
        if (quietModules < 0) throw new ArgumentOutOfRangeException(nameof(quietModules));
        bool[,] core = Encode(text);
        int n = core.GetLength(0);
        int full = n + 2 * quietModules;
        var padded = new bool[full, full];
        for (int r = 0; r < n; r++)
        for (int c = 0; c < n; c++)
            padded[r + quietModules, c + quietModules] = core[r, c];
        return padded;
    }

    // Render a grayscale image (white=255, black=0) with integer pixel scale and quiet zone.
    public static byte[] RenderLuminance(bool[,] modules, int scale, int quietModules, out int width, out int height)
    {
        if (scale < 1) throw new ArgumentOutOfRangeException(nameof(scale));
        int n = modules.GetLength(0);
        int dim = (n + 2 * quietModules) * scale;
        width = dim;
        height = dim;
        var luma = new byte[dim * dim];
        Array.Fill(luma, (byte)255);
        for (int r = 0; r < n; r++)
        for (int c = 0; c < n; c++)
        {
            if (!modules[r, c]) continue;
            int y0 = (r + quietModules) * scale;
            int x0 = (c + quietModules) * scale;
            for (int dy = 0; dy < scale; dy++)
                Array.Fill(luma, (byte)0, (y0 + dy) * dim + x0, scale);
        }
        return luma;
    }

    private static VersionSpec SelectSpec(int byteLength)
    {
        foreach (var spec in Specs)
        {
            int countBits = spec.Version <= 9 ? 8 : 16;
            int neededBits = 4 + countBits + byteLength * 8;
            if (neededBits <= spec.TotalDataCodewords * 8)
                return spec;
        }
        throw new ArgumentException("QR payload exceeds maximum supported byte capacity.");
    }

    private static byte[] EncodeDataCodewords(byte[] data, VersionSpec spec)
    {
        int capBits = spec.TotalDataCodewords * 8;
        var bits = new List<int>(capBits);
        void AppendBits(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--) bits.Add((value >> i) & 1);
        }

        AppendBits(0b0100, 4); // Byte mode
        AppendBits(data.Length, spec.Version <= 9 ? 8 : 16);
        foreach (byte b in data) AppendBits(b, 8);

        int terminator = Math.Min(4, capBits - bits.Count);
        AppendBits(0, terminator);
        while (bits.Count % 8 != 0) bits.Add(0);

        var codewords = new List<byte>(spec.TotalDataCodewords);
        for (int i = 0; i < bits.Count; i += 8)
        {
            int v = 0;
            for (int j = 0; j < 8; j++) v = (v << 1) | bits[i + j];
            codewords.Add((byte)v);
        }
        byte[] pad = [0xEC, 0x11];
        int p = 0;
        while (codewords.Count < spec.TotalDataCodewords) codewords.Add(pad[p++ & 1]);
        return codewords.ToArray();
    }

    private static byte[] AddEccAndInterleave(byte[] data, VersionSpec spec)
    {
        int blockCount = spec.Group1Blocks + spec.Group2Blocks;
        var dataBlocks = new byte[blockCount][];
        var eccBlocks = new byte[blockCount][];
        byte[] gen = RsGenerator(spec.EccPerBlock);

        int offset = 0;
        for (int b = 0; b < blockCount; b++)
        {
            int len = b < spec.Group1Blocks ? spec.Group1Data : spec.Group2Data;
            dataBlocks[b] = data[offset..(offset + len)];
            offset += len;
            eccBlocks[b] = RsComputeRemainder(dataBlocks[b], gen);
        }

        var result = new byte[spec.TotalCodewords];
        int pos = 0;
        int maxDataLen = Math.Max(spec.Group1Data, spec.Group2Data);
        for (int i = 0; i < maxDataLen; i++)
        {
            for (int b = 0; b < blockCount; b++)
                if (i < dataBlocks[b].Length)
                    result[pos++] = dataBlocks[b][i];
        }
        for (int i = 0; i < spec.EccPerBlock; i++)
        {
            for (int b = 0; b < blockCount; b++)
                result[pos++] = eccBlocks[b][i];
        }
        return result;
    }

    private static byte[] RsGenerator(int degree)
    {
        byte[] poly = [1];
        for (int i = 0; i < degree; i++)
        {
            byte root = GfExp[i];
            var next = new byte[poly.Length + 1];
            for (int j = 0; j < poly.Length; j++)
            {
                next[j] ^= poly[j];
                next[j + 1] ^= GfMul(poly[j], root);
            }
            poly = next;
        }
        return poly;
    }

    private static byte[] RsComputeRemainder(byte[] data, byte[] gen)
    {
        int degree = gen.Length - 1;
        var rem = new byte[degree];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, degree - 1);
            rem[degree - 1] = 0;
            if (factor != 0)
            {
                for (int i = 0; i < degree; i++)
                    rem[i] ^= GfMul(gen[i + 1], factor);
            }
        }
        return rem;
    }

    private static void SetFunc(bool[,] modules, bool[,] isFunc, int r, int c, bool dark)
    {
        if (r >= 0 && r < modules.GetLength(0) && c >= 0 && c < modules.GetLength(1))
        {
            modules[r, c] = dark;
            isFunc[r, c] = true;
        }
    }

    private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunc, VersionSpec spec)
    {
        int size = spec.Size;
        // Timing patterns
        for (int i = 0; i < size; i++)
        {
            if (!isFunc[6, i]) SetFunc(modules, isFunc, 6, i, (i & 1) == 0);
            if (!isFunc[i, 6]) SetFunc(modules, isFunc, i, 6, (i & 1) == 0);
        }
        // 3 Finder patterns + separators
        DrawFinder(modules, isFunc, 0, 0);
        DrawFinder(modules, isFunc, 0, size - 7);
        DrawFinder(modules, isFunc, size - 7, 0);

        // Reserve format info + dark module
        DrawFormatBits(modules, 0);
        MarkFormatReserved(isFunc, size);
        SetFunc(modules, isFunc, size - 8, 8, true);

        // Alignment patterns
        int[] centers = spec.AlignmentCenters;
        foreach (int cr in centers)
        foreach (int cc in centers)
        {
            if ((cr == 6 && cc == 6) || (cr == 6 && cc == size - 7) || (cr == size - 7 && cc == 6))
                continue;
            DrawAlignment(modules, isFunc, cr, cc);
        }

        // Version information (Version >= 7)
        if (spec.Version >= 7)
            DrawVersionBits(modules, isFunc, spec.Version, size);
    }

    private static void DrawFinder(bool[,] modules, bool[,] isFunc, int top, int left)
    {
        int size = modules.GetLength(0);
        for (int dy = -1; dy <= 7; dy++)
        for (int dx = -1; dx <= 7; dx++)
        {
            int r = top + dy, c = left + dx;
            if (r < 0 || r >= size || c < 0 || c >= size) continue;
            bool dark = dy is >= 0 and <= 6 && dx is >= 0 and <= 6 &&
                (dy is 0 or 6 || dx is 0 or 6 || (dy is >= 2 and <= 4 && dx is >= 2 and <= 4));
            SetFunc(modules, isFunc, r, c, dark);
        }
    }

    private static void DrawAlignment(bool[,] modules, bool[,] isFunc, int centerR, int centerC)
    {
        for (int dy = -2; dy <= 2; dy++)
        for (int dx = -2; dx <= 2; dx++)
        {
            bool dark = Math.Abs(dy) == 2 || Math.Abs(dx) == 2 || (dy == 0 && dx == 0);
            SetFunc(modules, isFunc, centerR + dy, centerC + dx, dark);
        }
    }

    private static void MarkFormatReserved(bool[,] isFunc, int size)
    {
        for (int i = 0; i <= 8; i++)
        {
            if (i != 6) { isFunc[8, i] = true; isFunc[i, 8] = true; }
        }
        for (int i = 0; i < 8; i++)
        {
            isFunc[8, size - 1 - i] = true;
            isFunc[size - 1 - i, 8] = true;
        }
    }

    // ISO/IEC 18004 Section 7.9.1: 15-bit BCH(15,5) format info for ECC Level M (bits 00) and mask 0..7.
    private static int FormatBitsEccM(int mask)
    {
        int data = (0b00 << 3) | (mask & 7);
        int rem = data << 10;
        for (int i = 4; i >= 0; i--)
            if ((rem & (1 << (i + 10))) != 0)
                rem ^= 0x537 << i;
        return ((data << 10) | rem) ^ 0x5412;
    }

    private static void DrawFormatBits(bool[,] modules, int mask)
    {
        int size = modules.GetLength(0);
        int bits = FormatBitsEccM(mask);
        // Bit 14 (MSB) down to 0 (LSB)
        for (int i = 0; i <= 5; i++) modules[8, i] = ((bits >> (14 - i)) & 1) != 0;
        modules[8, 7] = ((bits >> 8) & 1) != 0;
        modules[8, 8] = ((bits >> 7) & 1) != 0;
        modules[7, 8] = ((bits >> 6) & 1) != 0;
        for (int i = 9; i < 15; i++) modules[14 - i, 8] = ((bits >> (14 - i)) & 1) != 0;

        // ISO/IEC 18004 Figure 25 Copy 2: TR row 8 holds bits 0..7 (LSB at right), BL col 8 holds bits 8..14.
        for (int i = 0; i < 8; i++) modules[8, size - 1 - i] = ((bits >> i) & 1) != 0;
        for (int i = 0; i < 7; i++) modules[size - 7 + i, 8] = ((bits >> (8 + i)) & 1) != 0;
    }

    private static void DrawVersionBits(bool[,] modules, bool[,] isFunc, int version, int size)
    {
        int rem = version << 12;
        for (int i = 5; i >= 0; i--)
            if ((rem & (1 << (i + 12))) != 0)
                rem ^= 0x1F25 << i;
        int bits = (version << 12) | rem;
        for (int i = 0; i < 18; i++)
        {
            bool dark = ((bits >> i) & 1) != 0;
            int a = size - 11 + (i % 3);
            int b = i / 3;
            SetFunc(modules, isFunc, a, b, dark);
            SetFunc(modules, isFunc, b, a, dark);
        }
    }

    private static void DrawCodewords(bool[,] modules, bool[,] isFunc, byte[] codewords)
    {
        int size = modules.GetLength(0);
        int bitIndex = 0;
        int totalBits = codewords.Length * 8;
        bool upward = true;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int step = 0; step < size; step++)
            {
                int r = upward ? size - 1 - step : step;
                for (int dx = 0; dx < 2; dx++)
                {
                    int c = right - dx;
                    if (isFunc[r, c]) continue;
                    bool dark = false;
                    if (bitIndex < totalBits)
                    {
                        dark = ((codewords[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
                        bitIndex++;
                    }
                    modules[r, c] = dark;
                }
            }
            upward = !upward;
        }
    }

    private static bool MaskBit(int mask, int r, int c) => mask switch
    {
        0 => ((r + c) & 1) == 0,
        1 => (r & 1) == 0,
        2 => c % 3 == 0,
        3 => (r + c) % 3 == 0,
        4 => ((r / 2) + (c / 3)) % 2 == 0,
        5 => (r * c) % 2 + (r * c) % 3 == 0,
        6 => ((r * c) % 2 + (r * c) % 3) % 2 == 0,
        7 => ((r + c) % 2 + (r * c) % 3) % 2 == 0,
        _ => false,
    };

    private static void ApplyMask(bool[,] modules, bool[,] isFunc, int mask)
    {
        int size = modules.GetLength(0);
        for (int r = 0; r < size; r++)
        for (int c = 0; c < size; c++)
            if (!isFunc[r, c] && MaskBit(mask, r, c))
                modules[r, c] = !modules[r, c];
    }

    private static int ComputePenalty(bool[,] m)
    {
        int size = m.GetLength(0);
        int penalty = 0;
        // Rule 1: runs of 5+ same-color modules in rows and columns
        for (int r = 0; r < size; r++)
        {
            int runColor = -1, runLen = 0;
            for (int c = 0; c < size; c++)
            {
                int v = m[r, c] ? 1 : 0;
                if (v == runColor) { runLen++; if (runLen == 5) penalty += 3; else if (runLen > 5) penalty++; }
                else { runColor = v; runLen = 1; }
            }
        }
        for (int c = 0; c < size; c++)
        {
            int runColor = -1, runLen = 0;
            for (int r = 0; r < size; r++)
            {
                int v = m[r, c] ? 1 : 0;
                if (v == runColor) { runLen++; if (runLen == 5) penalty += 3; else if (runLen > 5) penalty++; }
                else { runColor = v; runLen = 1; }
            }
        }
        // Rule 2: 2x2 blocks of same color
        for (int r = 0; r < size - 1; r++)
        for (int c = 0; c < size - 1; c++)
            if (m[r, c] == m[r, c + 1] && m[r, c] == m[r + 1, c] && m[r, c] == m[r + 1, c + 1])
                penalty += 3;
        // Rule 3: finder-like 1:1:3:1:1 patterns
        for (int r = 0; r < size; r++)
        for (int c = 0; c <= size - 7; c++)
            if (IsFinderLike(m, r, c, true)) penalty += 40;
        for (int c = 0; c < size; c++)
        for (int r = 0; r <= size - 7; r++)
            if (IsFinderLike(m, r, c, false)) penalty += 40;
        // Rule 4: dark module balance
        int dark = 0;
        for (int r = 0; r < size; r++)
        for (int c = 0; c < size; c++)
            if (m[r, c]) dark++;
        int pct = (dark * 100) / (size * size);
        penalty += (Math.Abs(pct - 50) / 5) * 10;
        return penalty;
    }

    private static bool IsFinderLike(bool[,] m, int r, int c, bool horiz)
    {
        bool B(int k) => horiz ? m[r, c + k] : m[r + k, c];
        return !B(0) && B(1) && !B(2) && B(3) && B(4) && B(5) && !B(6);
    }

    // Decodes a QR code from an 8-bit grayscale luminance buffer (works on rendered QR images and camera frames).
    public static bool TryDecodeLuminance(byte[] luma, int width, int height, out string text)
    {
        text = "";
        if (width < 21 || height < 21 || (long)width * height > luma.Length) return false;

        // Compute adaptive threshold from min/max luminance.
        byte min = 255, max = 0;
        for (int i = 0; i < width * height; i++)
        {
            byte v = luma[i];
            if (v < min) min = v;
            if (v > max) max = v;
        }
        if (max - min < 40) return false;
        int threshold = (min + max) / 2;

        if (!TryLocateQrBounds(luma, width, height, threshold, out int minX, out int minY, out int boxW, out int boxH))
            return false;

        // First try exact bounding-box fit (exact for cropped/framed QR images & centered camera crops).
        foreach (var spec in Specs)
        {
            double modW = (double)boxW / spec.Size;
            double modH = (double)boxH / spec.Size;
            if (modW < 1.0 || modH < 1.0 || Math.Abs(modW - modH) > 0.25 * Math.Max(modW, modH) + 1.0)
                continue;
            if (TrySampleAndDecode(luma, width, height, threshold, spec, modW, modH, minX, minY, out text))
                return true;
        }

        // Second try 1:1:3:1:1 top-left finder detection (handles extra dark margins or camera framing).
        if (TryLocateFromFinder(luma, width, height, threshold, minX, minY, boxW, boxH, out double mod, out double ox, out double oy))
        {
            foreach (var spec in Specs)
            {
                if (ox + spec.Size * mod > width + 2 || oy + spec.Size * mod > height + 2) continue;
                if (TrySampleAndDecode(luma, width, height, threshold, spec, mod, mod, ox, oy, out text))
                    return true;
            }
        }
        return false;
    }

    private static bool TryLocateQrBounds(
        byte[] luma, int width, int height, int threshold,
        out int minX, out int minY, out int boxW, out int boxH)
    {
        minX = width; minY = height; int maxX = -1, maxY = -1;
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                if (luma[row + x] >= threshold) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }
        boxW = maxX - minX + 1;
        boxH = maxY - minY + 1;
        return boxW >= 21 && boxH >= 21 && Math.Abs(boxW - boxH) <= Math.Max(8, boxW / 3);
    }

    private static bool TryLocateFromFinder(
        byte[] luma, int width, int height, int threshold,
        int minX, int minY, int boxW, int boxH,
        out double moduleSize, out double originX, out double originY)
    {
        moduleSize = 0; originX = minX; originY = minY;
        // Search rows near top-left for a 1:1:3:1:1 finder run (total width ~7 modules).
        for (int dy = 0; dy < Math.Min(boxH / 4, 120); dy += Math.Max(1, boxH / 60))
        {
            int y = minY + dy;
            if (y < 0 || y >= height) continue;
            int row = y * width;
            int x = minX;
            while (x < Math.Min(minX + boxW / 2, width))
            {
                while (x < width && luma[row + x] >= threshold) x++;
                if (x >= width) break;
                int s = x;
                while (x < width && luma[row + x] < threshold) x++;
                int run = x - s;
                if (run >= 3 && run * 3 < boxW)
                {
                    // Check if dark run is 3-module center of finder: check above and below for 7-module outer bar
                    double mod = run / 3.0;
                    int checkY1 = Math.Max(0, (int)(y - 2.5 * mod));
                    int checkY2 = Math.Min(height - 1, (int)(y + 2.5 * mod));
                    int outerRun = CountDarkRun(luma, width, height, threshold, s - (int)(2 * mod), checkY1)
                                  + CountDarkRun(luma, width, height, threshold, s - (int)(2 * mod), checkY2);
                    if (outerRun > 0)
                    {
                        moduleSize = mod;
                        originX = s - 2.0 * mod;
                        originY = y - 3.0 * mod;
                        return moduleSize >= 1.0;
                    }
                }
            }
        }
        return false;
    }

    private static int CountDarkRun(byte[] luma, int width, int height, int threshold, int x0, int y)
    {
        if (y < 0 || y >= height) return 0;
        int row = y * width;
        int count = 0;
        for (int x = Math.Max(0, x0); x < width && luma[row + x] < threshold; x++) count++;
        return count;
    }

    private static bool TrySampleAndDecode(
        byte[] luma, int width, int height, int threshold,
        VersionSpec spec, double moduleSizeX, double moduleSizeY, double originX, double originY, out string text)
    {
        text = "";
        int size = spec.Size;
        if (originX + size * moduleSizeX > width + 1.5 || originY + size * moduleSizeY > height + 1.5)
            return false;

        var modules = new bool[size, size];
        for (int r = 0; r < size; r++)
        for (int c = 0; c < size; c++)
        {
            int sx = (int)Math.Round(originX + (c + 0.5) * moduleSizeX);
            int sy = (int)Math.Round(originY + (r + 0.5) * moduleSizeY);
            if (sx < 0 || sx >= width || sy < 0 || sy >= height) return false;
            modules[r, c] = luma[sy * width + sx] < threshold;
        }

        // Verify 3 finder patterns before decoding.
        if (!HasFinderAt(modules, 0, 0) || !HasFinderAt(modules, 0, size - 7) || !HasFinderAt(modules, size - 7, 0))
            return false;

        // Read format info (try both copies, pick valid BCH).
        int mask = ReadFormatMask(modules);
        if (mask < 0) return false;

        var isFunc = new bool[size, size];
        var dummy = new bool[size, size];
        DrawFunctionPatterns(dummy, isFunc, spec);

        ApplyMask(modules, isFunc, mask);

        // Extract raw codewords.
        int totalBits = spec.TotalCodewords * 8;
        var raw = new byte[spec.TotalCodewords];
        int bitIndex = 0;
        bool upward = true;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int step = 0; step < size; step++)
            {
                int r = upward ? size - 1 - step : step;
                for (int dx = 0; dx < 2; dx++)
                {
                    int c = right - dx;
                    if (isFunc[r, c]) continue;
                    if (bitIndex < totalBits && modules[r, c])
                        raw[bitIndex >> 3] |= (byte)(1 << (7 - (bitIndex & 7)));
                    bitIndex++;
                }
            }
            upward = !upward;
        }
        if (bitIndex < totalBits) return false;

        byte[] data = DeinterleaveData(raw, spec);
        return TryDecodeByteMode(data, spec, out text);
    }

    private static bool HasFinderAt(bool[,] m, int top, int left)
    {
        for (int dy = 0; dy < 7; dy++)
        for (int dx = 0; dx < 7; dx++)
        {
            bool expected = dy is 0 or 6 || dx is 0 or 6 || (dy is >= 2 and <= 4 && dx is >= 2 and <= 4);
            if (m[top + dy, left + dx] != expected) return false;
        }
        return true;
    }

    private static int ReadFormatMask(bool[,] m)
    {
        int size = m.GetLength(0);
        int bits1 = 0;
        for (int i = 0; i <= 5; i++) if (m[8, i]) bits1 |= 1 << (14 - i);
        if (m[8, 7]) bits1 |= 1 << 8;
        if (m[8, 8]) bits1 |= 1 << 7;
        if (m[7, 8]) bits1 |= 1 << 6;
        for (int i = 9; i < 15; i++) if (m[14 - i, 8]) bits1 |= 1 << (14 - i);

        // Copy 2 is read MSB-first: bottom-left bits 14..8 upward, then
        // top-right bits 7..0 from column size-8 through the final column.
        int bits2 = 0;
        for (int r = size - 1; r >= size - 7; r--) bits2 = (bits2 << 1) | (m[r, 8] ? 1 : 0);
        for (int c = size - 8; c < size; c++) bits2 = (bits2 << 1) | (m[8, c] ? 1 : 0);

        foreach (int rawBits in new[] { bits1, bits2 })
        {
            int unmasked = rawBits ^ 0x5412;
            for (int mask = 0; mask < 8; mask++)
                if (FormatBitsEccM(mask) == rawBits) return mask;
            _ = unmasked;
        }
        return -1;
    }

    private static byte[] DeinterleaveData(byte[] raw, VersionSpec spec)
    {
        int blockCount = spec.Group1Blocks + spec.Group2Blocks;
        var blocks = new byte[blockCount][];
        for (int b = 0; b < blockCount; b++)
            blocks[b] = new byte[b < spec.Group1Blocks ? spec.Group1Data : spec.Group2Data];

        int pos = 0;
        int maxLen = Math.Max(spec.Group1Data, spec.Group2Data);
        for (int i = 0; i < maxLen; i++)
        {
            for (int b = 0; b < blockCount; b++)
                if (i < blocks[b].Length)
                    blocks[b][i] = raw[pos++];
        }
        var data = new byte[spec.TotalDataCodewords];
        int outPos = 0;
        for (int b = 0; b < blockCount; b++)
        {
            Array.Copy(blocks[b], 0, data, outPos, blocks[b].Length);
            outPos += blocks[b].Length;
        }
        return data;
    }

    private static bool TryDecodeByteMode(byte[] data, VersionSpec spec, out string text)
    {
        text = "";
        int bitPos = 0;
        int totalBits = data.Length * 8;
        int ReadBits(int count)
        {
            int v = 0;
            for (int i = 0; i < count; i++)
            {
                if (bitPos >= totalBits) return -1;
                v = (v << 1) | ((data[bitPos >> 3] >> (7 - (bitPos & 7))) & 1);
                bitPos++;
            }
            return v;
        }

        int mode = ReadBits(4);
        if (mode != 0b0100) return false;
        int len = ReadBits(spec.Version <= 9 ? 8 : 16);
        if (len < 0 || bitPos + len * 8 > totalBits) return false;
        var payload = new byte[len];
        for (int i = 0; i < len; i++)
        {
            int b = ReadBits(8);
            if (b < 0) return false;
            payload[i] = (byte)b;
        }
        text = System.Text.Encoding.UTF8.GetString(payload);
        return true;
    }
}
