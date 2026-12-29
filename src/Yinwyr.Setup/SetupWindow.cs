using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Yinwyr.Setup;

[SupportedOSPlatform("windows")]
internal sealed unsafe class SetupWindow
{
    private const int LogicalW = 540;
    private const int LogicalH = 380;

    private const int IdPrimary = 101;
    private const int IdCancel = 102;
    private const int IdVaultCheck = 103;
    private const int IdPrefsCheck = 104;
    private const int IdStartMenuCheck = 105;
    private const int IdDesktopCheck = 106;

    private const uint WsOverlapped = 0x00000000;
    private const uint WsCaption = 0x00C00000;
    private const uint WsSysMenu = 0x00080000;
    private const uint WsMinBox = 0x00020000;
    private const uint WsVisible = 0x10000000;
    private const uint WsClipChildren = 0x02000000;

    private const uint WmDestroy = 0x0002;
    private const uint WmPaint = 0x000F;
    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmClose = 0x0010;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmMouseMove = 0x0200;
    private const uint WmKeyDown = 0x0100;
    private const uint WmAppProgress = 0x8001;
    private const uint WmAppDone = 0x8002;

    private const int VkReturn = 0x0D;
    private const int VkEscape = 0x1B;

    private enum State { Ready, Working, Done, Failed }

    private static SetupWindow? current;
    private readonly bool uninstallMode;
    private readonly bool isUpdate;
    private readonly SetupPaths paths;
    private readonly string version;
    private readonly string? screenshotPath;

    private nint hwnd;
    private nint gdiplusToken;
    private nint wolfImage;
    private nint wordmarkImage;
    private nint wolfStream;
    private nint wordmarkStream;
    private float dpiScale = 1f;

    private State state = State.Ready;
    private string statusText = "";
    private string detailText = "";
    private int doneCount;
    private int totalCount = 1;
    private bool removeVault = true;
    private bool removeSettings = true;
    private bool createStartMenu = true;
    private bool createDesktop = true;
    private int hoverId;
    private int downId;
    private bool closeWhenDone;
    private CancellationTokenSource? cts;

    private Rect primaryRect;
    private Rect cancelRect;
    private Rect vaultCheckRect;
    private Rect prefsCheckRect;
    private Rect startMenuCheckRect;
    private Rect desktopCheckRect;

    private readonly record struct Rect(int X, int Y, int W, int H)
    {
        public bool Contains(int px, int py) => px >= X && py >= Y && px < X + W && py < Y + H;
    }

    internal SetupWindow(bool uninstallMode, SetupPaths paths, string version, string? screenshotPath = null)
    {
        this.uninstallMode = uninstallMode;
        this.isUpdate = !uninstallMode && Directory.Exists(paths.AppDir);
        this.paths = paths;
        this.version = version;
        this.screenshotPath = screenshotPath;
        statusText = uninstallMode
            ? "Choose what to remove from this PC."
            : (isUpdate ? $"Update YINWYR to {version}" : $"Install YINWYR {version}");
        detailText = paths.AppDir;
        UpdateLayout();
    }

    private void UpdateLayout()
    {
        primaryRect = new Rect(LogicalW - 148, LogicalH - 58, 124, 38);
        cancelRect = new Rect(LogicalW - 256, LogicalH - 58, 96, 38);
        vaultCheckRect = new Rect(28, 208, LogicalW - 56, 28);
        prefsCheckRect = new Rect(28, 242, LogicalW - 56, 28);
        startMenuCheckRect = new Rect(28, 236, LogicalW - 56, 28);
        desktopCheckRect = new Rect(28, 266, LogicalW - 56, 28);
    }

    internal int Run()
    {
        current = this;
        var si = new GdiplusStartupInput { GdiplusVersion = 1 };
        GdiplusStartup(out gdiplusToken, in si, 0);
        LoadImages();

        dpiScale = GetSystemDpi() / 96f;
        int winW = Scale(LogicalW);
        int winH = Scale(LogicalH);

        nint hInst = GetModuleHandleW(0);
        fixed (char* className = "YinwyrSetupWindow")
        {
            var wc = new WndClassW
            {
                Style = 0x0003,
                WndProc = &WndProc,
                Instance = hInst,
                Cursor = LoadCursorW(0, 32512),
                Icon = LoadIconW(hInst, 32512),
                ClassName = className
            };
            RegisterClassW(in wc);

            uint style = WsOverlapped | WsCaption | WsSysMenu | WsMinBox | WsClipChildren;
            var wr = new WinRect { Right = winW, Bottom = winH };
            AdjustWindowRectEx(ref wr, style, 0, 0);
            int fullW = wr.Right - wr.Left;
            int fullH = wr.Bottom - wr.Top;
            int scrW = GetSystemMetrics(0);
            int scrH = GetSystemMetrics(1);
            int posX = Math.Max(0, (scrW - fullW) / 2);
            int posY = Math.Max(0, (scrH - fullH) / 2);

            string title = uninstallMode ? "Uninstall YINWYR" : "YINWYR Setup";
            fixed (char* pTitle = title)
            {
                hwnd = CreateWindowExW(0, className, pTitle, style | WsVisible,
                    posX, posY, fullW, fullH, 0, 0, hInst, 0);
            }
        }

        if (hwnd == 0) return 1;

        int dark = 1;
        DwmSetWindowAttribute(hwnd, 20, in dark, 4);
        int captionColor = 0x00080808;
        DwmSetWindowAttribute(hwnd, 35, in captionColor, 4);
        int textColor = 0x00F5F5F5;
        DwmSetWindowAttribute(hwnd, 36, in textColor, 4);

        ShowWindow(hwnd, 5);
        UpdateWindow(hwnd);

        if (!string.IsNullOrEmpty(screenshotPath))
        {
            SaveScreenshot(screenshotPath);
            DestroyWindow(hwnd);
        }

        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            TranslateMessage(in msg);
            DispatchMessageW(in msg);
        }

        DisposeResources();
        return state == State.Failed ? 1 : 0;
    }

    private void LoadImages()
    {
        (wolfImage, wolfStream) = LoadGdiImage("Yinwyr.Setup.wolf.jpg");
        (wordmarkImage, wordmarkStream) = LoadGdiImage("Yinwyr.Setup.wordmark.png");
    }

    private static (nint Image, nint Stream) LoadGdiImage(string resourceName)
    {
        using var res = typeof(SetupWindow).Assembly.GetManifestResourceStream(resourceName);
        if (res is null) return (0, 0);
        byte[] bytes = new byte[res.Length];
        res.ReadExactly(bytes);

        nint hMem = GlobalAlloc(0x0002, (nuint)bytes.Length);
        if (hMem == 0) return (0, 0);
        nint ptr = GlobalLock(hMem);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        GlobalUnlock(hMem);

        if (CreateStreamOnHGlobal(hMem, 1, out nint stream) < 0)
        {
            GlobalFree(hMem);
            return (0, 0);
        }
        if (GdipLoadImageFromStream(stream, out nint image) != 0)
        {
            ReleaseCom(stream);
            return (0, 0);
        }
        return (image, stream);
    }

    private void StartWork()
    {
        if (state == State.Working) return;
        if (state == State.Done)
        {
            if (!uninstallMode && File.Exists(paths.Executable))
            {
                Process.Start(new ProcessStartInfo(paths.Executable)
                {
                    WorkingDirectory = paths.AppDir,
                    UseShellExecute = true
                });
            }
            DestroyWindow(hwnd);
            return;
        }

        state = State.Working;
        doneCount = 0;
        totalCount = 1;
        statusText = uninstallMode ? "Removing YINWYR..." : "Preparing files...";
        InvalidateRect(hwnd, 0, 0);

        cts = new CancellationTokenSource();
        var token = cts.Token;
        bool vault = removeVault;
        bool prefs = removeSettings;
        bool startMenu = createStartMenu;
        bool desktop = createDesktop;
        var progress = new Progress<InstallProgress>(p =>
        {
            statusText = p.Activity;
            doneCount = p.Done;
            totalCount = Math.Max(1, p.Total);
            PostMessageW(hwnd, WmAppProgress, 0, 0);
        });

        Task.Run(() =>
        {
            string? err = null;
            try
            {
                if (uninstallMode)
                    InstallerCore.Uninstall(paths, vault, prefs, progress);
                else
                    InstallerCore.Install(paths, progress, token, startMenu, desktop);
            }
            catch (OperationCanceledException)
            {
                err = "Cancelled.";
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }
            detailText = err ?? (uninstallMode ? "YINWYR was removed from this PC." : paths.AppDir);
            state = err is null ? State.Done : State.Failed;
            if (err is null) statusText = uninstallMode ? "Uninstall complete." : (isUpdate ? "Updated." : "Installed.");
            else statusText = uninstallMode ? "Uninstall failed." : "Setup failed.";
            PostMessageW(hwnd, WmAppDone, 0, 0);
        });
    }

    private void HandleClick(int id)
    {
        if (id == IdVaultCheck && state != State.Working && uninstallMode)
        {
            removeVault = !removeVault;
            InvalidateRect(hwnd, 0, 0);
        }
        else if (id == IdPrefsCheck && state != State.Working && uninstallMode)
        {
            removeSettings = !removeSettings;
            InvalidateRect(hwnd, 0, 0);
        }
        else if (id == IdStartMenuCheck && state == State.Ready && !uninstallMode)
        {
            createStartMenu = !createStartMenu;
            InvalidateRect(hwnd, 0, 0);
        }
        else if (id == IdDesktopCheck && state == State.Ready && !uninstallMode)
        {
            createDesktop = !createDesktop;
            InvalidateRect(hwnd, 0, 0);
        }
        else if (id == IdPrimary)
        {
            StartWork();
        }
        else if (id == IdCancel)
        {
            if (state == State.Working)
            {
                closeWhenDone = true;
                cts?.Cancel();
            }
            else
            {
                DestroyWindow(hwnd);
            }
        }
    }

    private int HitTest(int lx, int ly)
    {
        if (uninstallMode && state != State.Working && state != State.Done)
        {
            if (vaultCheckRect.Contains(lx, ly)) return IdVaultCheck;
            if (prefsCheckRect.Contains(lx, ly)) return IdPrefsCheck;
        }
        else if (!uninstallMode && state == State.Ready)
        {
            if (startMenuCheckRect.Contains(lx, ly)) return IdStartMenuCheck;
            if (desktopCheckRect.Contains(lx, ly)) return IdDesktopCheck;
        }
        if (state != State.Working && primaryRect.Contains(lx, ly)) return IdPrimary;
        if (state != State.Done && cancelRect.Contains(lx, ly)) return IdCancel;
        return 0;
    }

    private void Paint(nint hdc)
    {
        GetClientRect(hwnd, out var rc);
        int w = rc.Right - rc.Left;
        int h = rc.Bottom - rc.Top;

        nint memDc = CreateCompatibleDC(hdc);
        nint bmp = CreateCompatibleBitmap(hdc, w, h);
        nint oldBmp = SelectObject(memDc, bmp);

        GdipCreateFromHDC(memDc, out nint g);
        GdipSetSmoothingMode(g, 4);
        GdipSetTextRenderingHint(g, 5);
        GdipSetInterpolationMode(g, 7);

        FillRectColor(g, 0xFF080808, 0, 0, w, h);

        int heroH = Scale(162);
        FillRectColor(g, 0xFF0B0B0B, 0, 0, w, heroH);
        if (wolfImage != 0)
        {
            GdipGetImageWidth(wolfImage, out uint iw);
            GdipGetImageHeight(wolfImage, out uint ih);
            float scale = Math.Max((float)Scale(240) / iw, (float)heroH / ih);
            float dw = iw * scale;
            float dh = ih * scale;
            float dx = w - dw + Scale(18);
            float dy = (heroH - dh) * 0.42f;
            GdipSetClipRectI(g, 0, 0, w, heroH, 0);
            GdipDrawImageRectRect(g, wolfImage, dx, dy, dw, dh, 0, 0, iw, ih, 2, 0, 0, 0);
            // WrapModeTileFlipX avoids a 1px seam on the gradient edge.
            int fadeStart = w - Scale(265);
            int fadeWidth = Scale(140);
            var p1 = new PointI(fadeStart, 0);
            var p2 = new PointI(fadeStart + fadeWidth, 0);
            GdipCreateLineBrushI(in p1, in p2, 0xFF0B0B0B, 0x000B0B0B, 1, out nint fade);
            GdipFillRectangle(g, fade, fadeStart, 0, fadeWidth - 1, heroH);
            GdipDeleteBrush(fade);
            FillRectColor(g, 0xFF0B0B0B, 0, 0, fadeStart + 1, heroH);
            GdipResetClip(g);
        }

        if (wordmarkImage != 0)
        {
            GdipGetImageWidth(wordmarkImage, out uint ww);
            GdipGetImageHeight(wordmarkImage, out uint wh);
            float targetH = Scale(28);
            float targetW = ww * (targetH / wh);
            GdipDrawImageRectRect(g, wordmarkImage, Scale(28), Scale(56), targetW, targetH, 0, 0, ww, wh, 2, 0, 0, 0);
        }
        else
        {
            DrawTextLine(g, "YINWYR", 24, true, 0xFFF5F5F5, Scale(28), Scale(54), Scale(220), Scale(36));
        }

        string subtitle = uninstallMode ? "Uninstall from this PC" : $"Windows x64  ·  {version}";
        DrawTextLine(g, subtitle, 12, false, 0xFFAAAAAA, Scale(29), Scale(94), Scale(260), Scale(22));

        FillRectColor(g, 0xFF222222, 0, heroH, w, 1);

        uint statusColor = state == State.Failed ? 0xFFF08B90 : 0xFFF5F5F5;
        DrawTextLine(g, statusText, 15, true, statusColor, Scale(28), Scale(178), w - Scale(56), Scale(26));

        if (uninstallMode && state != State.Working && state != State.Done)
        {
            DrawCheckbox(g, vaultCheckRect, "Delete local vault, messages and files", removeVault, hoverId == IdVaultCheck);
            DrawCheckbox(g, prefsCheckRect, "Remove app settings and caches", removeSettings, hoverId == IdPrefsCheck);
        }
        else if (!uninstallMode && state == State.Ready)
        {
            DrawTextLine(g, detailText, 12, false, 0xFFAAAAAA, Scale(28), Scale(206), w - Scale(56), Scale(24), trimPath: true);
            DrawCheckbox(g, startMenuCheckRect, "Create Start Menu shortcut", createStartMenu, hoverId == IdStartMenuCheck);
            DrawCheckbox(g, desktopCheckRect, "Create Desktop shortcut", createDesktop, hoverId == IdDesktopCheck);
        }
        else
        {
            DrawTextLine(g, detailText, 12, false, 0xFFAAAAAA, Scale(28), Scale(210), w - Scale(56), Scale(42));
            if (state == State.Working || state == State.Done)
            {
                int barX = Scale(28);
                int barY = Scale(258);
                int barW = w - Scale(56);
                int barH = Scale(6);
                FillRoundRect(g, 0xFF1F1F1F, barX, barY, barW, barH, Scale(3));
                float frac = Math.Clamp((float)doneCount / Math.Max(1, totalCount), 0f, 1f);
                if (state == State.Done) frac = 1f;
                int fillW = (int)(barW * frac);
                if (fillW > 0) FillRoundRect(g, 0xFFF5F5F5, barX, barY, fillW, barH, Scale(3));
            }
        }

        FillRectColor(g, 0xFF1E1E1E, 0, h - Scale(76), w, 1);

        if (state != State.Done)
        {
            string cancelLabel = state == State.Working ? "Cancel" : "Close";
            DrawButton(g, cancelRect, cancelLabel, 0xFF141414, 0xFF303030, 0xFFF5F5F5, hoverId == IdCancel, downId == IdCancel);
        }
        if (state != State.Working)
        {
            if (uninstallMode && state != State.Done)
            {
                uint bg = downId == IdPrimary ? 0xFF8C1D24 : hoverId == IdPrimary ? 0xFFC72F38 : 0xFFB3262E;
                DrawButton(g, primaryRect, state == State.Failed ? "Retry" : "Uninstall", bg, bg, 0xFFFFFFFF, false, false);
            }
            else if (state == State.Done)
            {
                string doneLabel = uninstallMode ? "Close" : "Open YINWYR";
                uint bg = downId == IdPrimary ? 0xFFD0D0D0 : hoverId == IdPrimary ? 0xFFFFFFFF : 0xFFF5F5F5;
                DrawButton(g, primaryRect, doneLabel, bg, bg, 0xFF080808, false, false);
            }
            else
            {
                uint bg = downId == IdPrimary ? 0xFFD0D0D0 : hoverId == IdPrimary ? 0xFFFFFFFF : 0xFFF5F5F5;
                string label = isUpdate ? "Update" : "Install";
                DrawButton(g, primaryRect, state == State.Failed ? "Retry" : label, bg, bg, 0xFF080808, false, false);
            }
        }

        GdipDeleteGraphics(g);
        BitBlt(hdc, 0, 0, w, h, memDc, 0, 0, 0x00CC0020);
        SelectObject(memDc, oldBmp);
        DeleteObject(bmp);
        DeleteDC(memDc);
    }

    private void DrawCheckbox(nint g, Rect r, string label, bool isChecked, bool hovered)
    {
        int x = Scale(r.X);
        int y = Scale(r.Y);
        int box = Scale(18);
        int by = y + (Scale(r.H) - box) / 2;

        uint boxFill = isChecked ? 0xFFF5F5F5 : (hovered ? 0xFF242424 : 0xFF141414);
        uint boxBorder = isChecked ? 0xFFF5F5F5 : (hovered ? 0xFF5A5A5A : 0xFF3A3A3A);
        FillRoundRect(g, boxFill, x, by, box, box, Scale(4));
        StrokeRoundRect(g, boxBorder, x, by, box, box, Scale(4), 1f);
        if (isChecked)
        {
            GdipCreatePen1(0xFF080808, Scale(2f), 2, out nint pen);
            GdipDrawLine(g, pen, x + Scale(4.5f), by + Scale(9.2f), x + Scale(7.8f), by + Scale(12.6f));
            GdipDrawLine(g, pen, x + Scale(7.8f), by + Scale(12.6f), x + Scale(13.5f), by + Scale(5.6f));
            GdipDeletePen(pen);
        }
        int labelOffset = box + Scale(10);
        DrawTextLine(g, label, 14, false, 0xFFEAEAEA, x + labelOffset, y, Scale(r.W) - labelOffset, Scale(r.H), centerVertically: true);
    }

    private void DrawButton(nint g, Rect r, string label, uint fill, uint border, uint textColor, bool hovered, bool pressed)
    {
        int x = Scale(r.X);
        int y = Scale(r.Y);
        int w = Scale(r.W);
        int h = Scale(r.H);
        uint actualFill = pressed ? 0xFF242424 : (hovered && fill == 0xFF141414 ? 0xFF1F1F1F : fill);
        FillRoundRect(g, actualFill, x, y, w, h, Scale(7));
        if (border != fill) StrokeRoundRect(g, border, x, y, w, h, Scale(7), 1f);

        GdipCreateStringFormat(0, 0, out nint fmt);
        GdipSetStringFormatAlign(fmt, 1);
        GdipSetStringFormatLineAlign(fmt, 1);
        GdipCreateFontFamilyFromName("Segoe UI", 0, out nint fam);
        GdipCreateFont(fam, Scale(13), 1, 2, out nint font);
        GdipCreateSolidFill(textColor, out nint brush);
        var layout = new RectF(x, y, w, h);
        GdipDrawString(g, label, label.Length, font, in layout, fmt, brush);
        GdipDeleteBrush(brush);
        GdipDeleteFont(font);
        GdipDeleteFontFamily(fam);
        GdipDeleteStringFormat(fmt);
    }

    private void DrawTextLine(nint g, string text, float size, bool bold, uint color, int x, int y, int w, int h,
        bool centerVertically = false, bool trimPath = false)
    {
        const int noWrap = 0x1000;
        const int ellipsisCharacter = 3;
        const int ellipsisPath = 5;
        GdipCreateStringFormat(trimPath ? noWrap : 0, 0, out nint fmt);
        GdipSetStringFormatTrimming(fmt, trimPath ? ellipsisPath : ellipsisCharacter);
        if (centerVertically) GdipSetStringFormatLineAlign(fmt, 1);
        GdipCreateFontFamilyFromName("Segoe UI", 0, out nint fam);
        GdipCreateFont(fam, Scale(size), bold ? 1 : 0, 2, out nint font);
        GdipCreateSolidFill(color, out nint brush);
        var layout = new RectF(x, y, w, h);
        GdipDrawString(g, text, text.Length, font, in layout, fmt, brush);
        GdipDeleteBrush(brush);
        GdipDeleteFont(font);
        GdipDeleteFontFamily(fam);
        GdipDeleteStringFormat(fmt);
    }

    private void SaveScreenshot(string outPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        GetClientRect(hwnd, out var rc);
        int w = rc.Right - rc.Left;
        int h = rc.Bottom - rc.Top;
        nint screenDc = GetDC(hwnd);
        nint memDc = CreateCompatibleDC(screenDc);
        nint hBmp = CreateCompatibleBitmap(screenDc, w, h);
        nint oldBmp = SelectObject(memDc, hBmp);
        Paint(memDc);
        SelectObject(memDc, oldBmp);

        GdipCreateBitmapFromHBITMAP(hBmp, 0, out nint gdipBmp);
        Guid pngClsid = new("557CF406-1A04-11D3-9A73-0000F81EF32E");
        GdipSaveImageToFile(gdipBmp, outPath, in pngClsid, 0);
        GdipDisposeImage(gdipBmp);

        DeleteObject(hBmp);
        DeleteDC(memDc);
        ReleaseDC(hwnd, screenDc);
    }

    private int Scale(int v) => (int)Math.Round(v * dpiScale);
    private float Scale(float v) => v * dpiScale;

    private static void FillRectColor(nint g, uint argb, int x, int y, int w, int h)
    {
        GdipCreateSolidFill(argb, out nint brush);
        GdipFillRectangleI(g, brush, x, y, w, h);
        GdipDeleteBrush(brush);
    }

    private static void FillRoundRect(nint g, uint argb, int x, int y, int w, int h, int r)
    {
        nint path = BuildRoundPath(x, y, w, h, r);
        GdipCreateSolidFill(argb, out nint brush);
        GdipFillPath(g, brush, path);
        GdipDeleteBrush(brush);
        GdipDeletePath(path);
    }

    private static void StrokeRoundRect(nint g, uint argb, int x, int y, int w, int h, int r, float width)
    {
        nint path = BuildRoundPath(x, y, w, h, r);
        GdipCreatePen1(argb, width, 2, out nint pen);
        GdipDrawPath(g, pen, path);
        GdipDeletePen(pen);
        GdipDeletePath(path);
    }

    private static nint BuildRoundPath(int x, int y, int w, int h, int r)
    {
        int d = Math.Min(r * 2, Math.Min(w, h));
        GdipCreatePath(0, out nint path);
        GdipAddPathArcI(path, x, y, d, d, 180, 90);
        GdipAddPathArcI(path, x + w - d, y, d, d, 270, 90);
        GdipAddPathArcI(path, x + w - d, y + h - d, d, d, 0, 90);
        GdipAddPathArcI(path, x, y + h - d, d, d, 90, 90);
        GdipClosePathFigure(path);
        return path;
    }

    private void DisposeResources()
    {
        if (wolfImage != 0) { GdipDisposeImage(wolfImage); wolfImage = 0; }
        if (wordmarkImage != 0) { GdipDisposeImage(wordmarkImage); wordmarkImage = 0; }
        if (wolfStream != 0) { ReleaseCom(wolfStream); wolfStream = 0; }
        if (wordmarkStream != 0) { ReleaseCom(wordmarkStream); wordmarkStream = 0; }
        if (gdiplusToken != 0) { GdiplusShutdown(gdiplusToken); gdiplusToken = 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        var self = current;
        if (self is null) return DefWindowProcW(hwnd, msg, wParam, lParam);

        switch (msg)
        {
            case WmEraseBkgnd:
                return 1;
            case WmPaint:
                nint hdc = BeginPaint(hwnd, out var ps);
                self.Paint(hdc);
                EndPaint(hwnd, in ps);
                return 0;
            case WmMouseMove:
            {
                int lx = (int)((short)(lParam & 0xFFFF) / self.dpiScale);
                int ly = (int)((short)((lParam >> 16) & 0xFFFF) / self.dpiScale);
                int hit = self.HitTest(lx, ly);
                if (hit != self.hoverId)
                {
                    self.hoverId = hit;
                    InvalidateRect(hwnd, 0, 0);
                }
                return 0;
            }
            case WmLButtonDown:
            {
                int lx = (int)((short)(lParam & 0xFFFF) / self.dpiScale);
                int ly = (int)((short)((lParam >> 16) & 0xFFFF) / self.dpiScale);
                self.downId = self.HitTest(lx, ly);
                InvalidateRect(hwnd, 0, 0);
                return 0;
            }
            case WmLButtonUp:
            {
                int lx = (int)((short)(lParam & 0xFFFF) / self.dpiScale);
                int ly = (int)((short)((lParam >> 16) & 0xFFFF) / self.dpiScale);
                int hit = self.HitTest(lx, ly);
                int down = self.downId;
                self.downId = 0;
                if (hit != 0 && hit == down) self.HandleClick(hit);
                else InvalidateRect(hwnd, 0, 0);
                return 0;
            }
            case WmKeyDown:
                if (wParam == VkReturn && self.state != State.Working) self.StartWork();
                else if (wParam == VkEscape) self.HandleClick(IdCancel);
                return 0;
            case WmAppProgress:
                InvalidateRect(hwnd, 0, 0);
                return 0;
            case WmAppDone:
                InvalidateRect(hwnd, 0, 0);
                if (self.closeWhenDone) DestroyWindow(hwnd);
                return 0;
            case WmClose:
                if (self.state == State.Working)
                {
                    self.closeWhenDone = true;
                    self.cts?.Cancel();
                    return 0;
                }
                DestroyWindow(hwnd);
                return 0;
            case WmDestroy:
                PostQuitMessage(0);
                return 0;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static uint GetSystemDpi()
    {
        try { return GetDpiForSystem(); }
        catch (EntryPointNotFoundException) { return 96; }
    }

    private static void ReleaseCom(nint instance)
    {
        if (instance != 0) _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)instance)[2])(instance);
    }

    [StructLayout(LayoutKind.Sequential)] private struct PointI(int x, int y) { public int X = x, Y = y; }
    [StructLayout(LayoutKind.Sequential)] private struct RectF(float x, float y, float w, float h) { public float X = x, Y = y, W = w, H = h; }
    [StructLayout(LayoutKind.Sequential)] private struct WinRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Msg { public nint Hwnd; public uint Message; public nint WParam, LParam; public uint Time; public PointI Pt; }
    [StructLayout(LayoutKind.Sequential)] private struct PaintStruct { public nint Hdc; public int Erase; public WinRect Paint; public int Restore, IncUpdate; public fixed byte Reserved[32]; }
    [StructLayout(LayoutKind.Sequential)] private struct GdiplusStartupInput { public uint GdiplusVersion; public nint DebugEventCallback; public int SuppressBackgroundThread, SuppressExternalCodecs; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WndClassW
    {
        public uint Style;
        public delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint> WndProc;
        public int ClsExtra, WndExtra;
        public nint Instance, Icon, Cursor, Background;
        public char* MenuName, ClassName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(nint name);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint mem);
    [DllImport("kernel32.dll")] private static extern int GlobalUnlock(nint mem);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint mem);
    [DllImport("ole32.dll")] private static extern int CreateStreamOnHGlobal(nint hGlobal, int deleteOnRelease, out nint stream);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attr, in int value, int size);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassW(in WndClassW wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint exStyle, char* cls, char* name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint hwnd, uint msg, nint wp, nint lp);
    [DllImport("user32.dll")] private static extern int GetMessageW(out Msg msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern int TranslateMessage(in Msg msg);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(in Msg msg);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern int PostMessageW(nint hwnd, uint msg, nint wp, nint lp);
    [DllImport("user32.dll")] private static extern int ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern int UpdateWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern int DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint BeginPaint(nint hwnd, out PaintStruct ps);
    [DllImport("user32.dll")] private static extern int EndPaint(nint hwnd, in PaintStruct ps);
    [DllImport("user32.dll")] private static extern int InvalidateRect(nint hwnd, nint rc, int erase);
    [DllImport("user32.dll")] private static extern int GetClientRect(nint hwnd, out WinRect rc);
    [DllImport("user32.dll")] private static extern int AdjustWindowRectEx(ref WinRect rc, uint style, int menu, uint exStyle);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int idx);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern nint LoadCursorW(nint inst, nint name);
    [DllImport("user32.dll")] private static extern nint LoadIconW(nint inst, nint name);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);

    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint obj);
    [DllImport("gdi32.dll")] private static extern int DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern int DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern int BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);

    [DllImport("gdiplus.dll")] private static extern int GdiplusStartup(out nint token, in GdiplusStartupInput input, nint output);
    [DllImport("gdiplus.dll")] private static extern void GdiplusShutdown(nint token);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateFromHDC(nint hdc, out nint graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteGraphics(nint graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipSetSmoothingMode(nint graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipSetTextRenderingHint(nint graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipSetInterpolationMode(nint graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipSetClipRectI(nint graphics, int x, int y, int w, int h, int combine);
    [DllImport("gdiplus.dll")] private static extern int GdipResetClip(nint graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateSolidFill(uint color, out nint brush);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateLineBrushI(in PointI p1, in PointI p2, uint c1, uint c2, int wrap, out nint brush);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteBrush(nint brush);
    [DllImport("gdiplus.dll")] private static extern int GdipFillRectangleI(nint g, nint brush, int x, int y, int w, int h);
    [DllImport("gdiplus.dll")] private static extern int GdipFillRectangle(nint g, nint brush, float x, float y, float w, float h);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePen1(uint color, float width, int unit, out nint pen);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePen(nint pen);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawLine(nint g, nint pen, float x1, float y1, float x2, float y2);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePath(int fillMode, out nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePath(nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathArcI(nint path, int x, int y, int w, int h, float start, float sweep);
    [DllImport("gdiplus.dll")] private static extern int GdipClosePathFigure(nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipFillPath(nint g, nint brush, nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawPath(nint g, nint pen, nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateStringFormat(int attr, ushort lang, out nint fmt);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteStringFormat(nint fmt);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatAlign(nint fmt, int align);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatLineAlign(nint fmt, int align);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatTrimming(nint fmt, int trimming);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipCreateFontFamilyFromName(string name, nint coll, out nint fam);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteFontFamily(nint fam);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateFont(nint fam, float size, int style, int unit, out nint font);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteFont(nint font);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipDrawString(nint g, string text, int len, nint font, in RectF layout, nint fmt, nint brush);
    [DllImport("gdiplus.dll")] private static extern int GdipLoadImageFromStream(nint stream, out nint image);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateBitmapFromHBITMAP(nint hBmp, nint hPal, out nint bmp);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipSaveImageToFile(nint image, string file, in Guid clsid, nint paramsPtr);
    [DllImport("gdiplus.dll")] private static extern int GdipDisposeImage(nint image);
    [DllImport("gdiplus.dll")] private static extern int GdipGetImageWidth(nint image, out uint width);
    [DllImport("gdiplus.dll")] private static extern int GdipGetImageHeight(nint image, out uint height);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawImageRectRect(nint g, nint image, float dx, float dy, float dw, float dh, float sx, float sy, float sw, float sh, int unit, nint attr, nint cb, nint cbData);
}
