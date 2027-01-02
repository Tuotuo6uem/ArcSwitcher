using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ArcSwitcher.Native;

namespace ArcSwitcher.Core;

public sealed class WindowEnumerator
{
    private const int MaxCachedPreviews = 20;
    private const int FallbackJpegMaxWidth = 760;
    private const long FallbackJpegQuality = 84L;

    // Store compressed ~50-80KB JPEGs instead of 4-8MB uncompressed WIC bitmaps so
    // keeping minimized fallback previews for every open window uses < 1.5MB total RAM.
    private readonly ConcurrentDictionary<IntPtr, byte[]> _jpegCache = new();
    private readonly ConcurrentDictionary<IntPtr, long> _lastCacheTicks = new();
    private readonly ConcurrentDictionary<IntPtr, ImageSource> _iconCache = new();
    private readonly ConcurrentDictionary<IntPtr, string> _processNameCache = new();
    private static readonly ImageCodecInfo? JpegEncoder = ImageCodecInfo
        .GetImageEncoders()
        .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private static readonly HashSet<string> NonGameProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "msedge", "chrome", "firefox", "brave", "opera", "vivaldi", "arc",
        "code", "devenv", "rider64", "idea64", "antigravity", "windowsterminal", "powershell",
        "pwsh", "cmd", "weixin", "qq", "wechat", "dingtalk", "feishu", "slack", "discord",
        "wps", "winword", "excel", "powerpnt", "notion", "obsidian", "notepad", "notepad++"
    };

    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow",
        "TaskListThumbnailWnd",
        "MultitaskingViewFrame"
    };

    public List<WindowItem> GetSwitchableWindows(IntPtr ownWindowHandle)
    {
        var results = new List<WindowItem>();
        IntPtr shellWindow = Win32.GetShellWindow();
        var aliveHandles = new HashSet<IntPtr>();

        Win32.EnumWindows((hwnd, _) =>
        {
            if (hwnd == ownWindowHandle || hwnd == shellWindow)
                return true;

            if (!IsAltTabWindow(hwnd))
                return true;

            string title = GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title))
                return true;

            aliveHandles.Add(hwnd);

            bool isMinimized = Win32.IsIconic(hwnd);
            string procName = GetCachedProcessName(hwnd);

            var item = new WindowItem
            {
                Handle = hwnd,
                Title = title,
                ProcessName = procName,
                IsMinimized = isMinimized,
                Icon = GetCachedIcon(hwnd),
                Preview = GetDecodedCachedPreview(hwnd)
            };

            results.Add(item);
            return true;
        }, IntPtr.Zero);

        // Clean up caches for closed windows (keep windows on other virtual desktops alive).
        foreach (var key in _jpegCache.Keys)
        {
            if (!aliveHandles.Contains(key) && !Win32.IsWindow(key))
            {
                _jpegCache.TryRemove(key, out _);
                _lastCacheTicks.TryRemove(key, out _);
                _iconCache.TryRemove(key, out _);
                _processNameCache.TryRemove(key, out _);
            }
        }
        foreach (var key in _processNameCache.Keys)
        {
            if (!aliveHandles.Contains(key) && !Win32.IsWindow(key))
            {
                _processNameCache.TryRemove(key, out _);
                _iconCache.TryRemove(key, out _);
            }
        }

        return results;
    }

    public ImageSource? GetCachedIcon(IntPtr hwnd) =>
        _iconCache.TryGetValue(hwnd, out var cached) ? cached : null;

    public ImageSource? FetchAndCacheIcon(IntPtr hwnd) =>
        GetOrFetchIcon(hwnd);

    public string GetCachedProcessName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return string.Empty;
        if (_processNameCache.TryGetValue(hwnd, out var cached)) return cached;
        string name = GetProcessName(hwnd);
        if (!string.IsNullOrEmpty(name))
        {
            _processNameCache[hwnd] = name;
        }
        return name;
    }

    /// <summary>
    /// Detects fullscreen or borderless 3D game windows (including WS_POPUP | WS_MAXIMIZE variants
    /// and DPI-scaled borderless games) so both Game Performance Mode and background WinEvent capture skip them.
    /// </summary>
    public bool IsFullscreenGameWindow(IntPtr hwnd, Rectangle? monitorBounds = null)
    {
        if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd) || Win32.IsIconic(hwnd)) return false;

        string procName = GetCachedProcessName(hwnd);
        if (!string.IsNullOrEmpty(procName) && NonGameProcessNames.Contains(procName))
            return false;

        if (!Win32.GetWindowRect(hwnd, out var rect)) return false;
        if (rect.Width < 1024 || rect.Height < 600) return false;

        Rectangle bounds = monitorBounds ??
                           System.Windows.Forms.Screen.FromRectangle(
                               new Rectangle(rect.Left, rect.Top, rect.Width, rect.Height)).Bounds;

        const long WS_POPUP = 0x80000000L;
        const long WS_MAXIMIZE = 0x01000000L;
        long style = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE).ToInt64();
        bool hasCaption = (style & Win32.WS_CAPTION) == Win32.WS_CAPTION;
        bool hasThickFrame = (style & Win32.WS_THICKFRAME) != 0;
        bool isPopup = (style & WS_POPUP) != 0;
        bool isMaximized = (style & WS_MAXIMIZE) != 0;

        bool coversMonitor = rect.Width >= bounds.Width - 2 &&
                             rect.Height >= bounds.Height - 2;
        bool isBorderlessFullscreen = coversMonitor && !hasCaption && !hasThickFrame;
        bool isBorderlessPopup = isPopup && !hasCaption &&
                                 rect.Left <= bounds.Left + 4 && rect.Top <= bounds.Top + 4 &&
                                 (coversMonitor || !isMaximized || (rect.Width >= 1024 && rect.Height >= 600));

        return isBorderlessFullscreen || isBorderlessPopup;
    }

    /// <summary>
    /// Populates each VirtualDesktopInfo with its open window count, app icons, and fallback cached window preview.
    /// </summary>
    public void PopulateDesktopSummaries(IntPtr ownWindowHandle, List<VirtualDesktopInfo> desktops)
    {
        var map = new Dictionary<Guid, VirtualDesktopInfo>();
        foreach (var d in desktops)
        {
            if (d.Id != Guid.Empty && !d.IsNewDesktopAction)
            {
                map[d.Id] = d;
            }
        }
        if (map.Count == 0) return;

        IntPtr shellWindow = Win32.GetShellWindow();
        Win32.EnumWindows((hwnd, _) =>
        {
            if (hwnd == ownWindowHandle || hwnd == shellWindow)
                return true;

            if (!IsAltTabWindowCore(hwnd, requireCurrentDesktop: false))
                return true;

            string title = GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title))
                return true;

            if (!VirtualDesktopHelper.TryGetWindowDesktopId(hwnd, out Guid desktopId))
                return true;

            if (!map.TryGetValue(desktopId, out var info))
                return true;

            info.WindowCount++;
            if (info.WindowIcons.Count < 4)
            {
                var icon = GetCachedIcon(hwnd);
                if (icon != null)
                {
                    info.WindowIcons.Add(icon);
                }
            }

            return true;
        }, IntPtr.Zero);
    }

    public void UpdateCachedPreview(IntPtr hwnd, BitmapSource? preview)
    {
        if (hwnd == IntPtr.Zero || preview == null) return;
        byte[]? jpeg = EncodeBitmapSourceToJpeg(preview, FallbackJpegMaxWidth);
        if (jpeg != null)
        {
            _jpegCache[hwnd] = jpeg;
            _lastCacheTicks[hwnd] = Stopwatch.GetTimestamp();
            TrimPreviewCacheIfNeeded();
        }
    }

    public bool CaptureFallbackCacheIfStale(IntPtr hwnd, int minIntervalSeconds = 30)
    {
        if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd) || Win32.IsIconic(hwnd)) return false;

        long now = Stopwatch.GetTimestamp();
        if (_lastCacheTicks.TryGetValue(hwnd, out long lastTick))
        {
            double elapsedSec = (now - lastTick) / (double)Stopwatch.Frequency;
            if (elapsedSec < minIntervalSeconds) return false;
        }

        // Only cache real Alt+Tab switchable windows and NEVER PrintWindow fullscreen 3D games in the background.
        if (!IsAltTabWindow(hwnd) || IsFullscreenGameWindow(hwnd)) return false;

        _ = CaptureWindowPreview(hwnd, FallbackJpegMaxWidth, returnBitmapSource: false);
        return true;
    }

    public bool HasCachedPreview(IntPtr hwnd) => _jpegCache.ContainsKey(hwnd);

    private BitmapSource? GetDecodedCachedPreview(IntPtr hwnd)
    {
        if (!_jpegCache.TryGetValue(hwnd, out var bytes) || bytes.Length == 0)
            return null;

        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = ms;
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch
        {
            return null;
        }
    }

    private void TrimPreviewCacheIfNeeded()
    {
        if (_jpegCache.Count <= MaxCachedPreviews) return;
        foreach (var key in _jpegCache.Keys)
        {
            if (!Win32.IsWindow(key))
            {
                _jpegCache.TryRemove(key, out _);
                _lastCacheTicks.TryRemove(key, out _);
            }
        }
    }

    public BitmapSource? CaptureWindowPreview(IntPtr hwnd, int maxWidth = 1024, bool returnBitmapSource = true)
    {
        if (!Win32.IsWindow(hwnd))
        {
            return returnBitmapSource ? GetDecodedCachedPreview(hwnd) : null;
        }

        bool isMinimized = Win32.IsIconic(hwnd);
        int srcWidth;
        int srcHeight;

        if (isMinimized)
        {
            // Reuse the crisp JPEG cached before minimization immediately.
            if (_jpegCache.ContainsKey(hwnd))
                return returnBitmapSource ? GetDecodedCachedPreview(hwnd) : null;

            // Otherwise try normal placement size; some DWM-composed windows still render via PW_RENDERFULLCONTENT.
            var placement = new Win32.WINDOWPLACEMENT { length = Marshal.SizeOf<Win32.WINDOWPLACEMENT>() };
            if (!Win32.GetWindowPlacement(hwnd, ref placement))
                return null;

            srcWidth = placement.rcNormalPosition.Width;
            srcHeight = placement.rcNormalPosition.Height;
        }
        else
        {
            if (!Win32.GetWindowRect(hwnd, out var rect))
                return null;

            srcWidth = rect.Width;
            srcHeight = rect.Height;
        }

        if (srcWidth <= 20 || srcHeight <= 20 || srcWidth > 8192 || srcHeight > 8192)
            return returnBitmapSource ? GetDecodedCachedPreview(hwnd) : null;

        try
        {
            using var fullBmp = new Bitmap(srcWidth, srcHeight, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(fullBmp))
            {
                IntPtr hdc = g.GetHdc();
                bool ok = Win32.PrintWindow(hwnd, hdc, Win32.PW_RENDERFULLCONTENT);
                if (!ok)
                {
                    ok = Win32.PrintWindow(hwnd, hdc, 0);
                }
                g.ReleaseHdc(hdc);

                if (!ok)
                    return returnBitmapSource ? GetDecodedCachedPreview(hwnd) : null;
            }

            double scale = srcWidth > maxWidth ? (double)maxWidth / srcWidth : 1.0;
            int dstWidth = Math.Max(1, (int)Math.Round(srcWidth * scale));
            int dstHeight = Math.Max(1, (int)Math.Round(srcHeight * scale));

            using var resized = new Bitmap(dstWidth, dstHeight, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(resized))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.DrawImage(fullBmp, 0, 0, dstWidth, dstHeight);
            }

            // Reject completely blank/black captures (common when a window was already minimized before launch).
            if (isMinimized && IsMostlyBlankOrBlack(resized))
            {
                return returnBitmapSource ? GetDecodedCachedPreview(hwnd) : null;
            }

            // Store compact JPEG (~60KB) in fallback cache for instant minimized preview later.
            byte[]? jpeg = EncodeGdiBitmapToJpeg(resized, FallbackJpegMaxWidth);
            if (jpeg != null)
            {
                _jpegCache[hwnd] = jpeg;
                _lastCacheTicks[hwnd] = Stopwatch.GetTimestamp();
                TrimPreviewCacheIfNeeded();
            }

            return returnBitmapSource ? ConvertToBitmapSource(resized) : null;
        }
        catch
        {
            return returnBitmapSource ? GetDecodedCachedPreview(hwnd) : null;
        }
    }

    public void WarmupVisiblePreviews(IntPtr ownWindowHandle)
    {
        // Sequential warmup avoids spiking 3-4 parallel 4K GDI bitmaps on LOH at startup,
        // and pre-populates icon & process-name caches off the UI thread.
        var windows = GetSwitchableWindows(ownWindowHandle);
        int count = 0;
        foreach (var w in windows)
        {
            _ = GetOrFetchIcon(w.Handle);
            if (w.IsMinimized || IsFullscreenGameWindow(w.Handle)) continue;
            CaptureWindowPreview(w.Handle, FallbackJpegMaxWidth, returnBitmapSource: false);
            if (++count >= 10) break;
        }
    }

    private static byte[]? EncodeGdiBitmapToJpeg(Bitmap bmp, int maxWidth)
    {
        try
        {
            Bitmap target = bmp;
            Bitmap? scaled = null;
            try
            {
                if (bmp.Width > maxWidth)
                {
                    double s = (double)maxWidth / bmp.Width;
                    int nw = Math.Max(1, (int)Math.Round(bmp.Width * s));
                    int nh = Math.Max(1, (int)Math.Round(bmp.Height * s));
                    scaled = new Bitmap(nw, nh, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    using var g = Graphics.FromImage(scaled);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(bmp, 0, 0, nw, nh);
                    target = scaled;
                }

                using var ms = new MemoryStream();
                if (JpegEncoder != null)
                {
                    using var encParams = new EncoderParameters(1);
                    encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, FallbackJpegQuality);
                    target.Save(ms, JpegEncoder, encParams);
                }
                else
                {
                    target.Save(ms, ImageFormat.Jpeg);
                }
                return ms.ToArray();
            }
            finally
            {
                scaled?.Dispose();
            }
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? EncodeBitmapSourceToJpeg(BitmapSource source, int maxWidth)
    {
        try
        {
            BitmapSource target = source;
            if (source.PixelWidth > maxWidth)
            {
                double s = (double)maxWidth / source.PixelWidth;
                var transformed = new TransformedBitmap(source, new ScaleTransform(s, s));
                transformed.Freeze();
                target = transformed;
            }

            var encoder = new JpegBitmapEncoder { QualityLevel = (int)FallbackJpegQuality };
            encoder.Frames.Add(BitmapFrame.Create(target));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsMostlyBlankOrBlack(Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        int nonBlackSamples = 0;
        const int grid = 6;

        for (int gx = 1; gx < grid; gx++)
        {
            for (int gy = 1; gy < grid; gy++)
            {
                var px = bmp.GetPixel(w * gx / grid, h * gy / grid);
                if (px.A > 16 && (px.R > 12 || px.G > 12 || px.B > 12))
                {
                    nonBlackSamples++;
                    if (nonBlackSamples >= 3) return false;
                }
            }
        }
        return true;
    }

    public static void ActivateWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd))
            return;

        if (Win32.IsIconic(hwnd))
        {
            Win32.ShowWindow(hwnd, Win32.SW_RESTORE);
        }

        IntPtr foreground = Win32.GetForegroundWindow();
        uint currentThread = Win32.GetCurrentThreadId();
        uint fgThread = foreground != IntPtr.Zero ? Win32.GetWindowThreadProcessId(foreground, out _) : 0;
        uint targetThread = Win32.GetWindowThreadProcessId(hwnd, out _);

        bool attachedFg = false;
        bool attachedTarget = false;

        try
        {
            if (fgThread != 0 && fgThread != currentThread)
            {
                attachedFg = Win32.AttachThreadInput(currentThread, fgThread, true);
            }
            if (targetThread != 0 && targetThread != currentThread && targetThread != fgThread)
            {
                attachedTarget = Win32.AttachThreadInput(currentThread, targetThread, true);
            }

            Win32.BringWindowToTop(hwnd);
            Win32.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachedTarget) Win32.AttachThreadInput(currentThread, targetThread, false);
            if (attachedFg) Win32.AttachThreadInput(currentThread, fgThread, false);
        }
    }

    private static bool IsAltTabWindow(IntPtr hwnd) =>
        IsAltTabWindowCore(hwnd, requireCurrentDesktop: true);

    private static bool IsAltTabWindowCore(IntPtr hwnd, bool requireCurrentDesktop)
    {
        if (!Win32.IsWindowVisible(hwnd))
            return false;

        long exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
        if ((exStyle & Win32.WS_EX_TOOLWINDOW) != 0 && (exStyle & Win32.WS_EX_APPWINDOW) == 0)
            return false;

        if ((exStyle & Win32.WS_EX_NOACTIVATE) != 0 && (exStyle & Win32.WS_EX_APPWINDOW) == 0)
            return false;

        if (requireCurrentDesktop)
        {
            // Filter cloaked UWP / virtual desktop windows.
            if (Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return false;

            // Also filter windows belonging to other virtual desktops (including minimized ones on other desktops).
            if (!VirtualDesktopHelper.IsWindowOnCurrentVirtualDesktop(hwnd))
                return false;
        }
        else
        {
            // When inspecting windows across all virtual desktops, allow DWM_CLOAKED_SHELL (2)
            // which Windows uses to hide windows on inactive virtual desktops, while skipping
            // DWM_CLOAKED_APP (1) suspended UWP shells.
            if (Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 &&
                (cloaked & 1) != 0)
                return false;
        }

        // Filter system shell classes.
        var classSb = new StringBuilder(128);
        if (Win32.GetClassName(hwnd, classSb, classSb.Capacity) > 0)
        {
            if (IgnoredClasses.Contains(classSb.ToString()))
                return false;
        }

        // Standard Alt+Tab root owner check.
        IntPtr rootOwner = Win32.GetAncestor(hwnd, Win32.GA_ROOTOWNER);
        IntPtr lastVisible = rootOwner;
        while (true)
        {
            IntPtr popup = Win32.GetLastActivePopup(lastVisible);
            if (popup == lastVisible || popup == IntPtr.Zero)
                break;
            if (Win32.IsWindowVisible(popup))
            {
                lastVisible = popup;
                break;
            }
            lastVisible = popup;
        }

        if (lastVisible != hwnd && (exStyle & Win32.WS_EX_APPWINDOW) == 0)
            return false;

        if (!Win32.IsIconic(hwnd) && Win32.GetWindowRect(hwnd, out var rect))
        {
            if (rect.Width < 40 || rect.Height < 40)
                return false;
        }

        return true;
    }

    private static string GetWindowTitle(IntPtr hwnd)
    {
        int len = Win32.GetWindowTextLength(hwnd);
        if (len <= 0) return string.Empty;

        var sb = new StringBuilder(len + 1);
        Win32.GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString().Trim();
    }

    private static string GetProcessName(IntPtr hwnd)
    {
        try
        {
            Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return string.Empty;
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }

    private ImageSource? GetOrFetchIcon(IntPtr hwnd)
    {
        if (_iconCache.TryGetValue(hwnd, out var cached))
            return cached;

        IntPtr hIcon = IntPtr.Zero;

        Win32.SendMessageTimeout(hwnd, Win32.WM_GETICON, Win32.ICON_BIG, IntPtr.Zero, Win32.SMTO_ABORTIFHUNG, 60, out hIcon);
        if (hIcon == IntPtr.Zero)
            Win32.SendMessageTimeout(hwnd, Win32.WM_GETICON, Win32.ICON_SMALL2, IntPtr.Zero, Win32.SMTO_ABORTIFHUNG, 60, out hIcon);
        if (hIcon == IntPtr.Zero)
            hIcon = Win32.GetClassLongPtr(hwnd, Win32.GCL_HICON);
        if (hIcon == IntPtr.Zero)
            hIcon = Win32.GetClassLongPtr(hwnd, Win32.GCL_HICONSM);

        BitmapSource? result = null;

        if (hIcon != IntPtr.Zero)
        {
            try
            {
                result = Imaging.CreateBitmapSourceFromHIcon(
                    hIcon,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(32, 32));
                result.Freeze();
            }
            catch
            {
                result = null;
            }
        }

        if (result == null)
        {
            try
            {
                Win32.GetWindowThreadProcessId(hwnd, out uint pid);
                using var proc = Process.GetProcessById((int)pid);
                string? exePath = proc.MainModule?.FileName;
                if (!string.IsNullOrEmpty(exePath))
                {
                    using var icon = Icon.ExtractAssociatedIcon(exePath);
                    if (icon != null)
                    {
                        result = Imaging.CreateBitmapSourceFromHIcon(
                            icon.Handle,
                            Int32Rect.Empty,
                            BitmapSizeOptions.FromWidthAndHeight(32, 32));
                        result.Freeze();
                    }
                }
            }
            catch
            {
                result = null;
            }
        }

        if (result != null)
        {
            _iconCache[hwnd] = result;
        }

        return result;
    }

    public static BitmapSource? ConvertToBitmapSource(Bitmap bitmap)
    {
        IntPtr hBitmap = bitmap.GetHbitmap();
        try
        {
            var src = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        finally
        {
            Win32.DeleteObject(hBitmap);
        }
    }
}
