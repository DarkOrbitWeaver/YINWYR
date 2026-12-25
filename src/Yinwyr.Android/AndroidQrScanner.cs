using DColor = global::Android.Graphics.Color;
using System.Threading;
using Android.Graphics;
using Android.Hardware.Camera2;
using Android.Hardware.Camera2.Params;
using Android.Media;
using Android.OS;
using Android.Views;
using Android.Widget;
using Yinwyr.Core.Crypto;

namespace Yinwyr.Android;

// Native Camera2 + YUV luminance QR scanner overlay mounted directly inside MainActivity
// so scanning a device-link QR code never recreates the activity or locks the vault.
internal sealed class AndroidQrScanner
{
    private readonly MainActivity activity;
    private readonly Func<CancellationToken, Task<bool>> ensureCameraPermission;
    private readonly object cameraLock = new();

    private FrameLayout? overlayRoot;
    private TextureView? textureView;
    private TextView? hintText;
    private CameraDevice? cameraDevice;
    private CameraCaptureSession? captureSession;
    private ImageReader? imageReader;
    private HandlerThread? cameraThread;
    private Handler? cameraHandler;
    private Java.Util.Concurrent.IExecutorService? sessionExecutor;
    private Surface? previewSurface;
    private TaskCompletionSource<string?>? completion;
    private int sensorOrientation;
    private volatile bool finished;
    private long lastDecodeTick;

    public AndroidQrScanner(MainActivity activity, Func<CancellationToken, Task<bool>> ensureCameraPermission)
    {
        this.activity = activity;
        this.ensureCameraPermission = ensureCameraPermission;
    }

    public bool IsActive => overlayRoot is not null;

    public Task<string?> ScanAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<string?>(ct);
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Looper.MyLooper() != Looper.MainLooper)
        {
            activity.RunOnUiThread(() => _ = StartScanOnUiThreadAsync(tcs, ct));
            return tcs.Task;
        }
        _ = StartScanOnUiThreadAsync(tcs, ct);
        return tcs.Task;
    }

    public bool HandleBackPressed()
    {
        if (!IsActive) return false;
        FinishScan(null);
        return true;
    }

    private async Task StartScanOnUiThreadAsync(TaskCompletionSource<string?> tcs, CancellationToken ct)
    {
        completion?.TrySetResult(null);
        completion = tcs;
        finished = false;

        bool granted = await ensureCameraPermission(ct);
        if (!granted || ct.IsCancellationRequested || activity.IsFinishing || activity.IsDestroyed)
        {
            if (ReferenceEquals(completion, tcs)) completion = null;
            tcs.TrySetResult(null);
            return;
        }

        if (activity.FindViewById(global::Android.Resource.Id.Content) is not ViewGroup contentRoot)
        {
            completion = null;
            tcs.TrySetResult(null);
            return;
        }

        try
        {
            BuildOverlay(contentRoot);
        }
        catch (Java.Lang.Exception)
        {
            FinishScan(null);
            return;
        }

        using var reg = ct.Register(() => activity.RunOnUiThread(() => FinishScan(null)));
        var result = await tcs.Task;
        _ = result;
        GC.KeepAlive(reg);
    }

    private void BuildOverlay(ViewGroup contentRoot)
    {
        float density = activity.Resources?.DisplayMetrics?.Density ?? 2f;
        int Px(double dp) => (int)Math.Round(dp * density);

        var root = new FrameLayout(activity)
        {
            LayoutParameters = new ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent)
        };
        root.SetBackgroundColor(DColor.Black);
        root.Clickable = true;
        root.Focusable = true;

        var preview = new TextureView(activity)
        {
            LayoutParameters = new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent)
        };

        // viewfinder frame
        var viewfinder = new global::Android.Views.View(activity);
        var frameBorder = new global::Android.Graphics.Drawables.GradientDrawable();
        frameBorder.SetColor(DColor.Transparent);
        frameBorder.SetStroke(Px(2), DColor.White);
        frameBorder.SetCornerRadius(Px(18));
        viewfinder.Background = frameBorder;
        int boxSize = Px(250);
        var vfParams = new FrameLayout.LayoutParams(boxSize, boxSize, GravityFlags.Center);
        viewfinder.LayoutParameters = vfParams;

        // Top bar with Back arrow + title
        var topBar = new LinearLayout(activity)
        {
            Orientation = global::Android.Widget.Orientation.Horizontal,
            LayoutParameters = new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top)
        };
        topBar.SetGravity(GravityFlags.CenterVertical);
        topBar.SetBackgroundColor(DColor.Argb(175, 8, 8, 8));
        topBar.SetPadding(Px(8), Px(12), Px(16), Px(12));

        var backBtn = new TextView(activity)
        {
            Text = "\u2190",
            TextSize = 22,
            Gravity = GravityFlags.Center,
            ContentDescription = "Back",
            LayoutParameters = new LinearLayout.LayoutParams(Px(48), Px(48))
        };
        backBtn.SetTextColor(DColor.White);
        backBtn.Click += (_, _) => FinishScan(null);

        var title = new TextView(activity)
        {
            Text = "Scan QR code",
            TextSize = 16,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        };
        title.SetTextColor(DColor.White);

        topBar.AddView(backBtn);
        topBar.AddView(title);

        // Bottom calm instruction
        var hint = new TextView(activity)
        {
            Text = "Point camera at the QR code",
            TextSize = 14,
            Gravity = GravityFlags.Center,
            LayoutParameters = new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom | GravityFlags.CenterHorizontal)
        };
        hint.SetTextColor(DColor.White);
        hint.SetBackgroundColor(DColor.Argb(175, 12, 12, 12));
        hint.SetPadding(Px(18), Px(10), Px(18), Px(10));
        if (hint.LayoutParameters is FrameLayout.LayoutParams hp) hp.BottomMargin = Px(64);

        root.AddView(preview);
        root.AddView(viewfinder);
        root.AddView(topBar);
        root.AddView(hint);

        textureView = preview;
        hintText = hint;
        overlayRoot = root;

        preview.SurfaceTextureAvailable += OnSurfaceAvailable;
        preview.SurfaceTextureDestroyed += OnSurfaceDestroyed;

        root.SetOnApplyWindowInsetsListener(new ScannerInsetsListener(topBar, hint, Px(8), Px(12), Px(16), Px(64)));
        contentRoot.AddView(root);
        root.RequestApplyInsets();
    }

    private sealed class ScannerInsetsListener(LinearLayout topBar, TextView hint, int padLeft, int padTop, int padRight, int baseBottom)
        : Java.Lang.Object, global::Android.Views.View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(global::Android.Views.View? v, WindowInsets? insets)
        {
            if (insets is not null)
            {
                int topInset = 0;
                int bottomInset = 0;
                if (OperatingSystem.IsAndroidVersionAtLeast(30))
                {
                    var bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
                    topInset = bars.Top;
                    bottomInset = bars.Bottom;
                }
                else
                {
#pragma warning disable CA1422
                    topInset = insets.SystemWindowInsetTop;
                    bottomInset = insets.SystemWindowInsetBottom;
#pragma warning restore CA1422
                }
                topBar.SetPadding(padLeft, padTop + topInset, padRight, padTop);
                if (hint.LayoutParameters is FrameLayout.LayoutParams hp)
                {
                    hp.BottomMargin = baseBottom + bottomInset;
                    hint.LayoutParameters = hp;
                }
            }
            return insets!;
        }
    }

    private void OnSurfaceAvailable(object? sender, TextureView.SurfaceTextureAvailableEventArgs e)
    {
        if (finished || e.Surface is null) return;
        try
        {
            StartCamera(e.Surface);
        }
        catch (Java.Lang.Exception)
        {
            if (hintText is not null) hintText.Text = "Camera unavailable. Enter the code instead.";
            new Handler(Looper.MainLooper!).PostDelayed(() => FinishScan(null), 1200);
        }
    }

    private void Fail()
    {
        activity.RunOnUiThread(() =>
        {
            if (finished || overlayRoot is null) return;
            if (hintText is not null) hintText.Text = "Camera stopped. Enter the code instead.";
            new Handler(Looper.MainLooper!).PostDelayed(() => FinishScan(null), 1200);
        });
    }

    private void OnSurfaceDestroyed(object? sender, TextureView.SurfaceTextureDestroyedEventArgs e)
    {
        StopCamera();
    }

    private void StartCamera(SurfaceTexture surfaceTexture)
    {
        var manager = activity.GetSystemService(global::Android.Content.Context.CameraService) as CameraManager;
        if (manager is null) throw new System.IO.IOException("Camera service unavailable.");

        string? cameraId = null;
        CameraCharacteristics? chosen = null;
        foreach (string id in manager.GetCameraIdList())
        {
            var chars = manager.GetCameraCharacteristics(id);
            Java.Lang.Object? facing = chars.Get(CameraCharacteristics.LensFacing!);
            if (facing is not null && Convert.ToInt32(facing.ToString()) == (int)LensFacing.Back)
            {
                cameraId = id;
                chosen = chars;
                break;
            }
            if (cameraId is null)
            {
                cameraId = id;
                chosen = chars;
            }
        }
        if (cameraId is null || chosen is null) throw new System.IO.IOException("No camera available.");

        var orientObj = chosen.Get(CameraCharacteristics.SensorOrientation);
        sensorOrientation = orientObj is not null ? (int)orientObj : 90;

        var map = chosen.Get(CameraCharacteristics.ScalerStreamConfigurationMap) as StreamConfigurationMap;
        var yuvSizes = map?.GetOutputSizes((int)ImageFormatType.Yuv420888);
        int previewW = 1280, previewH = 720;
        if (yuvSizes is { Length: > 0 })
        {
            var best = yuvSizes
                .OrderBy(s => Math.Abs((long)s.Width * s.Height - 1280L * 720L))
                .First();
            previewW = best.Width;
            previewH = best.Height;
        }
        surfaceTexture.SetDefaultBufferSize(previewW, previewH);

        cameraThread = new HandlerThread("YinwyrQrCamera");
        cameraThread.Start();
        cameraHandler = new Handler(cameraThread.Looper!);

        imageReader = ImageReader.NewInstance(previewW, previewH, ImageFormatType.Yuv420888, 2);
        imageReader.SetOnImageAvailableListener(new ScannerImageListener(ProcessLatestImage), cameraHandler);

        previewSurface = new Surface(surfaceTexture);
        var readerSurface = imageReader.Surface!;

        var stateCallback = new ScannerCameraStateCallback(
            onOpened: device =>
            {
                lock (cameraLock)
                {
                    if (finished) { device.Close(); device.Dispose(); return; }
                    cameraDevice = device;
                }
                try
                {
                    var outputs = new List<OutputConfiguration> { new(previewSurface), new(readerSurface) };
                    var sessionCallback = new ScannerSessionStateCallback(
                        onConfigured: session =>
                        {
                            lock (cameraLock)
                            {
                                if (finished) { session.Close(); session.Dispose(); return; }
                                captureSession = session;
                            }
                            try
                            {
                                using var reqBuilder = device.CreateCaptureRequest(CameraTemplate.Preview);
                                reqBuilder.AddTarget(previewSurface);
                                reqBuilder.AddTarget(readerSurface);
                                reqBuilder.Set(CaptureRequest.ControlAfMode!, Java.Lang.Integer.ValueOf((int)ControlAFMode.ContinuousPicture));
                                session.SetRepeatingRequest(reqBuilder.Build(), null, cameraHandler);
                            }
                            catch (Java.Lang.Exception) { Fail(); }
                        }, onFailed: Fail);
                    sessionExecutor = Java.Util.Concurrent.Executors.NewSingleThreadExecutor();
                    var sessionConfig = new SessionConfiguration((int)SessionType.Regular, outputs, sessionExecutor!, sessionCallback);
                    device.CreateCaptureSession(sessionConfig);
                }
                catch (Java.Lang.Exception) { Fail(); }
            },
            onDisconnected: device =>
            {
                device.Close();
                activity.RunOnUiThread(Fail);
                lock (cameraLock) { if (ReferenceEquals(cameraDevice, device)) cameraDevice = null; }
            },
            onError: (device, _) =>
            {
                device.Close();
                lock (cameraLock) { if (ReferenceEquals(cameraDevice, device)) cameraDevice = null; }
                activity.RunOnUiThread(() => FinishScan(null));
            });

        if (activity.CheckSelfPermission(global::Android.Manifest.Permission.Camera) == global::Android.Content.PM.Permission.Granted)
        {
            manager.OpenCamera(cameraId, stateCallback, cameraHandler);
        }
    }

    private void ProcessLatestImage(ImageReader? reader)
    {
        Image? image = null;
        try
        {
            image = reader?.AcquireLatestImage();
            if (image is null || finished) return;

            long now = System.Environment.TickCount64;
            if (now - lastDecodeTick < 140) return;
            lastDecodeTick = now;

            string? decoded = TryDecodeImage(image);
            if (!string.IsNullOrWhiteSpace(decoded))
            {
                activity.RunOnUiThread(() => FinishScan(decoded));
            }
        }
        catch (Exception) { }
        finally
        {
            try { image?.Close(); image?.Dispose(); } catch { }
        }
    }

    private string? TryDecodeImage(Image image)
    {
        var plane = image.GetPlanes()?[0];
        if (plane is null) return null;
        int width = image.Width;
        int height = image.Height;
        if (width < 64 || height < 64) return null;

        int rowStride = plane.RowStride;
        int pixelStride = plane.PixelStride;
        var buffer = plane.Buffer;
        if (buffer is null) return null;

        int rawSize = buffer.Remaining();
        byte[] raw = new byte[rawSize];
        buffer.Get(raw);

        // Tightly pack luminance and downsample 2x for fast scanning
        int step = (width >= 1000 || height >= 1000) ? 2 : 1;
        int sw = width / step;
        int sh = height / step;
        byte[] small = new byte[sw * sh];
        for (int y = 0; y < sh; y++)
        {
            int srcY = y * step;
            int srcRow = srcY * rowStride;
            int dstRow = y * sw;
            for (int x = 0; x < sw; x++)
            {
                int idx = srcRow + x * step * pixelStride;
                small[dstRow + x] = idx < raw.Length ? raw[idx] : (byte)0;
            }
        }

        // Center-crop square viewfinder area (roughly middle 65% of shorter dimension)
        int cropSide = (int)(Math.Min(sw, sh) * 0.68);
        int cropX = (sw - cropSide) / 2;
        int cropY = (sh - cropSide) / 2;
        byte[] crop = new byte[cropSide * cropSide];
        for (int y = 0; y < cropSide; y++)
        {
            Array.Copy(small, (cropY + y) * sw + cropX, crop, y * cropSide, cropSide);
        }

        // Try upright and sensor-aligned orientations + bright-region trim so QR cards on screens decode cleanly.
        int[] rotations = sensorOrientation switch
        {
            90 => [90, 0, 180, 270],
            270 => [270, 0, 90, 180],
            180 => [180, 0, 90, 270],
            _ => [0, 90, 270, 180]
        };

        foreach (int deg in rotations)
        {
            byte[] rotated = RotateSquare(crop, cropSide, deg);
            if (QrCodeCodec.TryDecodeLuminance(rotated, cropSide, cropSide, out string text) &&
                text.StartsWith("YWQR1:", StringComparison.Ordinal))
                return text;

            // Also try trimming bright rectangular screen/QR region inside viewfinder crop
            if (TryExtractBrightCard(rotated, cropSide, out byte[] card, out int cw, out int ch) &&
                QrCodeCodec.TryDecodeLuminance(card, cw, ch, out string cardText) &&
                cardText.StartsWith("YWQR1:", StringComparison.Ordinal))
                return cardText;
        }
        return null;
    }

    private static bool TryExtractBrightCard(byte[] luma, int side, out byte[] card, out int w, out int h)
    {
        card = [];
        w = h = 0;
        // Find bounding box of pixels brighter than mid-high luminance (the white QR card on a screen)
        int thresh = 150;
        int minX = side, minY = side, maxX = -1, maxY = -1;
        for (int y = 0; y < side; y += 2)
        {
            int row = y * side;
            for (int x = 0; x < side; x += 2)
            {
                if (luma[row + x] >= thresh)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        int bw = maxX - minX + 1;
        int bh = maxY - minY + 1;
        if (bw < 40 || bh < 40 || bw > side - 4 || bh > side - 4) return false;

        // Pad slightly with white border so quiet zone is clean
        int pad = 4;
        int cw = bw + pad * 2;
        int ch = bh + pad * 2;
        card = new byte[cw * ch];
        Array.Fill(card, (byte)255);
        for (int y = 0; y < bh; y++)
        {
            Array.Copy(luma, (minY + y) * side + minX, card, (y + pad) * cw + pad, bw);
        }
        w = cw;
        h = ch;
        return true;
    }

    private static byte[] RotateSquare(byte[] src, int n, int degrees)
    {
        if (degrees == 0) return src;
        byte[] dst = new byte[n * n];
        if (degrees == 90)
        {
            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
                dst[x * n + (n - 1 - y)] = src[y * n + x];
        }
        else if (degrees == 180)
        {
            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
                dst[(n - 1 - y) * n + (n - 1 - x)] = src[y * n + x];
        }
        else if (degrees == 270)
        {
            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
                dst[(n - 1 - x) * n + y] = src[y * n + x];
        }
        return dst;
    }

    private void FinishScan(string? result)
    {
        TaskCompletionSource<string?>? tcs;
        lock (this)
        {
            if (finished && completion is null) return;
            finished = true;
            tcs = completion;
            completion = null;
        }
        StopCamera();
        RemoveOverlay();
        tcs?.TrySetResult(result);
    }

    private void StopCamera()
    {
        lock (cameraLock)
        {
            try { captureSession?.StopRepeating(); } catch { }
            try { captureSession?.Close(); } catch { }
            try { captureSession?.Dispose(); } catch { }
            captureSession = null;

            try { cameraDevice?.Close(); } catch { }
            try { cameraDevice?.Dispose(); } catch { }
            cameraDevice = null;

            if (imageReader is not null)
            {
                try { imageReader.Close(); } catch { }
                try { imageReader.Dispose(); } catch { }
                imageReader = null;
            }
        }
        if (cameraThread is not null)
        {
            var thread = cameraThread;
            var handler = cameraHandler;
            cameraThread = null;
            cameraHandler = null;
            try { thread.QuitSafely(); } catch { }
            try { thread.Join(1500); } catch { }
            if (!thread.IsAlive)
            {
                try { thread.Dispose(); } catch { }
                try { handler?.Dispose(); } catch { }
            }
        }
        if (previewSurface is not null)
        {
            try { previewSurface.Release(); } catch { }
            try { previewSurface.Dispose(); } catch { }
            previewSurface = null;
        }
        if (sessionExecutor is not null)
        {
            try { sessionExecutor.ShutdownNow(); } catch { }
            try { sessionExecutor.Dispose(); } catch { }
            sessionExecutor = null;
        }
    }

    private void RemoveOverlay()
    {
        if (textureView is not null)
        {
            textureView.SurfaceTextureAvailable -= OnSurfaceAvailable;
            textureView.SurfaceTextureDestroyed -= OnSurfaceDestroyed;
            textureView = null;
        }
        if (overlayRoot is not null)
        {
            try
            {
                if (overlayRoot.Parent is ViewGroup parent) parent.RemoveView(overlayRoot);
                overlayRoot.RemoveAllViews();
                overlayRoot.Dispose();
            }
            catch { }
            overlayRoot = null;
        }
        hintText = null;
    }

    private sealed class ScannerCameraStateCallback(
        Action<CameraDevice> onOpened,
        Action<CameraDevice> onDisconnected,
        Action<CameraDevice, CameraError> onError) : CameraDevice.StateCallback
    {
        public override void OnOpened(CameraDevice camera) => onOpened(camera);
        public override void OnDisconnected(CameraDevice camera) => onDisconnected(camera);
        public override void OnError(CameraDevice camera, CameraError error) => onError(camera, error);
    }

    private sealed class ScannerImageListener(Action<ImageReader?> onAvailable) : Java.Lang.Object, ImageReader.IOnImageAvailableListener
    {
        public void OnImageAvailable(ImageReader? reader) => onAvailable(reader);
    }

    private sealed class ScannerSessionStateCallback(
        Action<CameraCaptureSession> onConfigured,
        Action? onFailed = null) : CameraCaptureSession.StateCallback
    {
        public override void OnConfigured(CameraCaptureSession session) => onConfigured(session);
        public override void OnConfigureFailed(CameraCaptureSession session)
        {
            try { session.Close(); session.Dispose(); } catch { }
            onFailed?.Invoke();
        }
    }
}
