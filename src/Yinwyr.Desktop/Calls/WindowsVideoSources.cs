using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;
using Yinwyr.Core.Calls;
using Yinwyr.Core.Platform;

namespace Yinwyr.Desktop.Calls;

internal static class WindowsVideoSourceFactory
{
    internal static ICallVideoSource? Create(CallVideoSourceKind kind) => kind switch
    {
        CallVideoSourceKind.Camera => new WindowsCameraVideoSource(),
        CallVideoSourceKind.Screen => new WindowsScreenVideoSource(),
        _ => null
    };
}

// Captures the primary display with GDI into a fixed-size I420 frame stream.
// It is a plain screen share, so protected or hardware-overlay surfaces may be black.
internal sealed class WindowsScreenVideoSource : ICallVideoSource
{
    private const uint SrcCopy = 0x00CC0020;
    private const int Halftone = 4;
    private CancellationTokenSource? stop;
    private Task? captureTask;
    private int started;
    private bool disposed;

    public CallVideoSourceKind Kind => CallVideoSourceKind.Screen;
    public int Width => 640;
    public int Height => 352;
    public int FramesPerSecond => 10;

    public event Action<byte[]>? FrameReady;
    public event Action<Exception>? Failed;

    public async Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("Screen capture is already running.");
        if (!OperatingSystem.IsWindows())
            throw new NotSupportedException("Screen capture is only available on Windows.");
        var cancellation = new CancellationTokenSource();
        stop = cancellation;
        var ready = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        captureTask = Task.Run(() => CaptureLoopAsync(cancellation.Token, ready));
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            await StopAsync().ConfigureAwait(false);
            throw new IOException("Screen capture did not start in time.", ex);
        }
        catch (OperationCanceledException)
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }
        Exception? failure = ready.Task.Result;
        if (failure is not null)
        {
            await StopAsync().ConfigureAwait(false);
            throw new IOException("Screen capture could not start.", failure);
        }
    }

    private async Task CaptureLoopAsync(CancellationToken ct, TaskCompletionSource<Exception?> ready)
    {
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memoryDc = IntPtr.Zero;
        IntPtr bitmap = IntPtr.Zero;
        IntPtr previousObject = IntPtr.Zero;
        bool readySet = false;
        var bgra = new byte[Width * Height * 4];
        var i420 = new byte[Width * Height * 3 / 2];
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) throw new IOException("The display could not be opened.");
            int screenWidth = GetSystemMetrics(0);
            int screenHeight = GetSystemMetrics(1);
            if (screenWidth <= 0 || screenHeight <= 0) throw new IOException("The display size is unavailable.");
            memoryDc = CreateCompatibleDC(screenDc);
            if (memoryDc == IntPtr.Zero) throw new IOException("The capture surface could not be created.");
            var info = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    Width = Width,
                    Height = -Height,
                    Planes = 1,
                    BitCount = 32,
                    Compression = 0,
                    SizeImage = (uint)bgra.Length
                }
            };
            bitmap = CreateDIBSection(screenDc, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero || bits == IntPtr.Zero) throw new IOException("The capture bitmap could not be created.");
            previousObject = SelectObject(memoryDc, bitmap);
            SetStretchBltMode(memoryDc, Halftone);
            SetBrushOrgEx(memoryDc, 0, 0, out _);
            ready.TrySetResult(null);
            readySet = true;
            TimeSpan interval = TimeSpan.FromSeconds(1.0 / FramesPerSecond);
            var clock = Stopwatch.StartNew();
            long next = 0;
            while (!ct.IsCancellationRequested)
            {
                if (!StretchBlt(memoryDc, 0, 0, Width, Height, screenDc, 0, 0, screenWidth, screenHeight, SrcCopy))
                    throw new IOException("The screen could not be captured.");
                Marshal.Copy(bits, bgra, 0, bgra.Length);
                CallVideoPixels.BgraToI420(bgra, Width, Height, i420);
                FrameReady?.Invoke(i420);
                next += interval.Ticks;
                long wait = next - clock.Elapsed.Ticks;
                if (wait > 0) await Task.Delay(TimeSpan.FromTicks(wait), ct).ConfigureAwait(false);
                else next = clock.Elapsed.Ticks;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!readySet) ready.TrySetResult(null);
        }
        catch (Exception ex)
        {
            if (!readySet) ready.TrySetResult(ex);
            else Failed?.Invoke(ex);
        }
        finally
        {
            if (previousObject != IntPtr.Zero && memoryDc != IntPtr.Zero) SelectObject(memoryDc, previousObject);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memoryDc != IntPtr.Zero) DeleteDC(memoryDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cancellation = Interlocked.Exchange(ref stop, null);
        if (cancellation is null) return;
        cancellation.Cancel();
        Task task = captureTask ?? Task.CompletedTask;
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        cancellation.Dispose();
        captureTask = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopAsync().GetAwaiter().GetResult();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Colors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage,
        out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(IntPtr destination, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, uint operation);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, out NativePoint previous);
}

// Captures a webcam through Windows MediaCapture into the same I420 contract as screen share.
internal sealed class WindowsCameraVideoSource : ICallVideoSource
{
    private const int CameraWidth = 448;
    private const int CameraHeight = 336;
    private readonly object frameGate = new();
    private readonly byte[] targetBgra = new byte[CameraWidth * CameraHeight * 4];
    private readonly byte[] i420 = new byte[CameraWidth * CameraHeight * 3 / 2];
    private MediaCapture? capture;
    private MediaFrameReader? reader;
    private byte[]? frameBytes;
    private int started;
    private int stopped;
    private bool disposed;

    public CallVideoSourceKind Kind => CallVideoSourceKind.Camera;
    public int Width => CameraWidth;
    public int Height => CameraHeight;
    public int FramesPerSecond => 15;

    public event Action<byte[]>? FrameReady;
    public event Action<Exception>? Failed;

    public async Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("Camera capture is already running.");
        if (!OperatingSystem.IsWindows())
            throw new NotSupportedException("Camera capture is only available on Windows.");
        MediaCapture? camera = null;
        MediaFrameReader? frameReader = null;
        try
        {
            camera = new MediaCapture();
            await camera.InitializeAsync(new MediaCaptureInitializationSettings
            {
                StreamingCaptureMode = StreamingCaptureMode.Video,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                SharingMode = MediaCaptureSharingMode.SharedReadOnly
            }).AsTask(ct).ConfigureAwait(false);
            MediaFrameSource? source = null;
            foreach (var pair in camera.FrameSources)
            {
                if (pair.Value.Info.SourceKind != MediaFrameSourceKind.Color) continue;
                source = pair.Value;
                break;
            }
            if (source is null) throw new IOException("No camera was found.");
            frameReader = await camera.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8).AsTask(ct).ConfigureAwait(false);
            frameReader.FrameArrived += OnFrameArrived;
            await frameReader.StartAsync().AsTask(ct).ConfigureAwait(false);
            capture = camera;
            reader = frameReader;
            camera = null;
            frameReader = null;
        }
        catch (OperationCanceledException)
        {
            frameReader?.Dispose();
            camera?.Dispose();
            throw;
        }
        catch (Exception ex) when (ex is not IOException)
        {
            frameReader?.Dispose();
            camera?.Dispose();
            throw new IOException("Camera access is unavailable.", ex);
        }
        catch
        {
            frameReader?.Dispose();
            camera?.Dispose();
            throw;
        }
    }

    private void OnFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        if (Volatile.Read(ref stopped) != 0) return;
        try
        {
            using MediaFrameReference? frame = sender.TryAcquireLatestFrame();
            using SoftwareBitmap? bitmap = frame?.VideoMediaFrame?.SoftwareBitmap;
            if (bitmap is null) return;
            int sourceWidth = bitmap.PixelWidth;
            int sourceHeight = bitmap.PixelHeight;
            if (sourceWidth <= 0 || sourceHeight <= 0) return;
            int byteCount = checked(sourceWidth * sourceHeight * 4);
            lock (frameGate)
            {
                if (frameBytes is null || frameBytes.Length != byteCount) frameBytes = new byte[byteCount];
                if (bitmap.BitmapPixelFormat == BitmapPixelFormat.Bgra8 && bitmap.BitmapAlphaMode == BitmapAlphaMode.Premultiplied)
                {
                    var buffer = new Windows.Storage.Streams.Buffer((uint)byteCount) { Length = (uint)byteCount };
                    bitmap.CopyToBuffer(buffer);
                    using var dataReader = DataReader.FromBuffer(buffer);
                    dataReader.ReadBytes(frameBytes);
                }
                else
                {
                    using SoftwareBitmap converted = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                    var buffer = new Windows.Storage.Streams.Buffer((uint)byteCount) { Length = (uint)byteCount };
                    converted.CopyToBuffer(buffer);
                    using var dataReader = DataReader.FromBuffer(buffer);
                    dataReader.ReadBytes(frameBytes);
                }
                Resample(frameBytes, sourceWidth, sourceHeight, targetBgra);
                CallVideoPixels.BgraToI420(targetBgra, Width, Height, i420);
                FrameReady?.Invoke(i420);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or COMException)
        {
            Failed?.Invoke(new IOException("Camera frames stopped.", ex));
        }
    }

    private void Resample(byte[] source, int sourceWidth, int sourceHeight, byte[] target)
    {
        Array.Clear(target);
        double scale = Math.Min((double)Width / sourceWidth, (double)Height / sourceHeight);
        int fittedWidth = Math.Max(1, (int)Math.Round(sourceWidth * scale));
        int fittedHeight = Math.Max(1, (int)Math.Round(sourceHeight * scale));
        int xOffset = (Width - fittedWidth) / 2;
        int yOffset = (Height - fittedHeight) / 2;
        for (int y = 0; y < fittedHeight; y++)
        {
            int sourceY = Math.Min(sourceHeight - 1, y * sourceHeight / fittedHeight);
            int targetRow = (y + yOffset) * Width * 4;
            int sourceRow = sourceY * sourceWidth * 4;
            for (int x = 0; x < fittedWidth; x++)
            {
                int sourceX = Math.Min(sourceWidth - 1, x * sourceWidth / fittedWidth);
                int sourcePixel = sourceRow + sourceX * 4;
                int targetPixel = targetRow + (x + xOffset) * 4;
                target[targetPixel] = source[sourcePixel];
                target[targetPixel + 1] = source[sourcePixel + 1];
                target[targetPixel + 2] = source[sourcePixel + 2];
                target[targetPixel + 3] = 255;
            }
        }
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        MediaFrameReader? frameReader = Interlocked.Exchange(ref reader, null);
        MediaCapture? camera = Interlocked.Exchange(ref capture, null);
        if (frameReader is not null)
        {
            frameReader.FrameArrived -= OnFrameArrived;
            try { await frameReader.StopAsync().AsTask().ConfigureAwait(false); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
            frameReader.Dispose();
        }
        camera?.Dispose();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopAsync().GetAwaiter().GetResult();
    }
}