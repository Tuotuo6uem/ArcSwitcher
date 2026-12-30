using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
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
    private const int MaxCachedPreviews = 12;
    private readonly ConcurrentDictionary<IntPtr, BitmapSource> _previewCache = new();
    private readonly ConcurrentDictionary<IntPtr, ImageSource> _iconCache = new();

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
            string procName = GetProcessName(hwnd);

            var item = new WindowItem
            {
                Handle = hwnd,
                Title = title,
                ProcessName = procName,
                IsMinimized = isMinimized,
                Icon = GetOrFetchIcon(hwnd),
                Preview = _previewCache.TryGetValue(hwnd, out var cached) ? cached : null
            };

            results.Add(item);
            return true;
        }, IntPtr.Zero);

        // Clean up caches for closed windows.
        foreach (var key in _previewCache.Keys)
        {
            if (!aliveHandles.Contains(key))
            {
                _previewCache.TryRemove(key, out _);
                _iconCache.TryRemove(key, out _);
            }
        }

        return results;
    }

    public void UpdateCachedPreview(IntPtr hwnd, BitmapSource? preview)
    {
        if (hwnd == IntPtr.Zero || preview == null) return;
        _previewCache[hwnd] = preview;
        TrimPreviewCacheIfNeeded();
    }

    public void PruneNonMinimizedPreviews()
    {
        // Keep cached previews only for minimized or dead-cleaned windows when idle to keep RAM tiny.
        foreach (var key in _previewCache.Keys)
        {
            if (!Win32.IsWindow(key) || !Win32.IsIconic(key))
            {
                _previewCache.TryRemove(key, out _);
            }
        }
    }

    private void TrimPreviewCacheIfNeeded()
    {
        if (_previewCache.Count <= MaxCachedPreviews) return;
        foreach (var key in _previewCache.Keys)
        {
            if (!Win32.IsWindow(key) || !Win32.IsIconic(key))
            {
                _previewCache.TryRemove(key, out _);
                if (_previewCache.Count <= MaxCachedPreviews) break;
            }
        }
    }

    public BitmapSource? CaptureWindowPreview(IntPtr hwnd, int maxWidth = 1024)
    {
        if (!Win32.IsWindow(hwnd))
        {
            return _previewCache.TryGetValue(hwnd, out var cached) ? cached : null;
        }

        bool isMinimized = Win32.IsIconic(hwnd);
        int srcWidth;
        int srcHeight;

        if (isMinimized)
        {
            // If we already have a cached preview captured before minimization, reuse it immediately.
            if (_previewCache.TryGetValue(hwnd, out var cachedMin))
                return cachedMin;

            // Otherwise try normal placement size; many DWM-composed windows still render via PW_RENDERFULLCONTENT.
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
            return _previewCache.TryGetValue(hwnd, out var cachedFallback) ? cachedFallback : null;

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
                    return _previewCache.TryGetValue(hwnd, out var cached) ? cached : null;
            }

            // Downscale for crisp, fast GPU card rendering.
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
                return _previewCache.TryGetValue(hwnd, out var cached) ? cached : null;
            }

            var bmpSource = ConvertToBitmapSource(resized);
            if (bmpSource != null)
            {
                _previewCache[hwnd] = bmpSource;
                TrimPreviewCacheIfNeeded();
            }
            return bmpSource;
        }
        catch
        {
            return _previewCache.TryGetValue(hwnd, out var cached) ? cached : null;
        }
    }

    public void WarmupVisiblePreviews(IntPtr ownWindowHandle)
    {
        var windows = GetSwitchableWindows(ownWindowHandle);
        Parallel.ForEach(
            windows.Where(w => !w.IsMinimized),
            new ParallelOptions { MaxDegreeOfParallelism = 3 },
            w => CaptureWindowPreview(w.Handle));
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

    private static bool IsAltTabWindow(IntPtr hwnd)
    {
        if (!Win32.IsWindowVisible(hwnd))
            return false;

        long exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
        if ((exStyle & Win32.WS_EX_TOOLWINDOW) != 0 && (exStyle & Win32.WS_EX_APPWINDOW) == 0)
            return false;

        if ((exStyle & Win32.WS_EX_NOACTIVATE) != 0 && (exStyle & Win32.WS_EX_APPWINDOW) == 0)
            return false;

        // Filter cloaked UWP / virtual desktop windows.
        if (Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;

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
