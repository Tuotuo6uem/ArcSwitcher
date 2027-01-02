using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ArcSwitcher.Native;
using Microsoft.Win32;
using Screen = System.Windows.Forms.Screen;

namespace ArcSwitcher.Core;

public sealed class VirtualDesktopInfo
{
    public Guid Id { get; init; }
    public int Index { get; init; }
    public string Name { get; init; } = string.Empty;
    public bool IsCurrent { get; init; }
    public bool IsNewDesktopAction { get; init; }
    public string? WallpaperPath { get; init; }
    public ImageSource? PreviewImage { get; set; }
    public int WindowCount { get; set; }
    public List<ImageSource> WindowIcons { get; } = new();
}

/// <summary>
/// Wraps the official Windows 10/11 IVirtualDesktopManager COM interface plus safe Registry
/// enumeration and SendInput switching so ArcSwitcher works reliably across all virtual desktops
/// (Windows 10, Windows 11, 24H2 / 26H2+) without relying on undocumented internal COM layouts.
/// </summary>
public static class VirtualDesktopHelper
{
    private static readonly Guid ClsidVirtualDesktopManager = new("AA509086-5CA9-4C25-8F95-589D3C07B48A");
    private const string VirtualDesktopsRegPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops";
    private const int DesktopSnapshotMaxWidth = 480;
    private const long DesktopSnapshotJpegQuality = 80L;

    // Compact ~20-35KB JPEG snapshots per virtual desktop GUID (total < 150KB RAM).
    private static readonly ConcurrentDictionary<Guid, byte[]> DesktopSnapshotCache = new();
    private static readonly ConcurrentDictionary<Guid, long> DesktopSnapshotTicks = new();
    private static readonly ConcurrentDictionary<string, byte[]> WallpaperThumbCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ImageCodecInfo? JpegEncoder = ImageCodecInfo
        .GetImageEncoders()
        .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B")]
    private interface IVirtualDesktopManager
    {
        [PreserveSig]
        int IsWindowOnCurrentVirtualDesktop(IntPtr topLevelWindow, [MarshalAs(UnmanagedType.Bool)] out bool onCurrentDesktop);

        [PreserveSig]
        int GetWindowDesktopId(IntPtr topLevelWindow, out Guid desktopId);

        [PreserveSig]
        int MoveWindowToDesktop(IntPtr topLevelWindow, ref Guid desktopId);
    }

    private static IVirtualDesktopManager? _manager;
    private static bool _initAttempted;

    private static IVirtualDesktopManager? GetManager()
    {
        if (!_initAttempted)
        {
            _initAttempted = true;
            try
            {
                var type = Type.GetTypeFromCLSID(ClsidVirtualDesktopManager);
                if (type != null)
                {
                    _manager = Activator.CreateInstance(type) as IVirtualDesktopManager;
                }
            }
            catch
            {
                _manager = null;
            }
        }
        return _manager;
    }

    /// <summary>
    /// Permissive check for enumerating user windows: returns true if COM fails so windows aren't accidentally hidden.
    /// </summary>
    public static bool IsWindowOnCurrentVirtualDesktop(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return true;
        try
        {
            var mgr = GetManager();
            if (mgr == null) return true;
            int hr = mgr.IsWindowOnCurrentVirtualDesktop(hwnd, out bool onCurrent);
            return hr == 0 ? onCurrent : true;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Strict check for our own overlay HWND: returns false if COM returns E_FAIL (common for hidden/tool windows).
    /// </summary>
    public static bool IsWindowOnCurrentVirtualDesktopStrict(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            var mgr = GetManager();
            if (mgr == null) return true;
            int hr = mgr.IsWindowOnCurrentVirtualDesktop(hwnd, out bool onCurrent);
            return hr == 0 && onCurrent;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryGetWindowDesktopId(IntPtr hwnd, out Guid desktopId)
    {
        desktopId = Guid.Empty;
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            var mgr = GetManager();
            if (mgr == null) return false;
            int hr = mgr.GetWindowDesktopId(hwnd, out desktopId);
            return hr == 0 && desktopId != Guid.Empty;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the active virtual desktop GUID directly from Registry (works even on completely empty desktops),
    /// falling back to querying visible windows via IVirtualDesktopManager.
    /// </summary>
    public static Guid GetActiveDesktopId(IntPtr excludeHwnd)
    {
        Guid regCurrent = ReadCurrentDesktopIdFromRegistry();
        if (regCurrent != Guid.Empty)
        {
            return regCurrent;
        }

        var mgr = GetManager();
        if (mgr == null) return Guid.Empty;

        IntPtr fg = Win32.GetForegroundWindow();
        if (fg != IntPtr.Zero && fg != excludeHwnd &&
            TryGetCurrentDesktopIdFromWindow(mgr, fg, out Guid fgDesktop))
        {
            return fgDesktop;
        }

        Guid found = Guid.Empty;
        Win32.EnumWindows((hwnd, _) =>
        {
            if (hwnd == excludeHwnd || !Win32.IsWindowVisible(hwnd)) return true;
            if (TryGetCurrentDesktopIdFromWindow(mgr, hwnd, out Guid id))
            {
                found = id;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        return found;
    }

    /// <summary>
    /// Enumerates all Windows virtual desktops in order from HKCU Registry, attaching cached previews or wallpapers.
    /// </summary>
    public static List<VirtualDesktopInfo> GetAllVirtualDesktops(IntPtr excludeHwnd, bool includeNewDesktopCard = true)
    {
        var result = new List<VirtualDesktopInfo>();
        string? globalWallpaper = ReadGlobalWallpaperPath();
        Guid currentId = GetActiveDesktopId(excludeHwnd);
        var ids = new List<Guid>();

        try
        {
            using var vdKey = Registry.CurrentUser.OpenSubKey(VirtualDesktopsRegPath);
            if (vdKey != null)
            {
                if (vdKey.GetValue("VirtualDesktopIDs") is byte[] rawIds && rawIds.Length >= 16)
                {
                    int count = rawIds.Length / 16;
                    var slice = new byte[16];
                    for (int i = 0; i < count; i++)
                    {
                        Buffer.BlockCopy(rawIds, i * 16, slice, 0, 16);
                        ids.Add(new Guid(slice));
                    }
                }

                if (currentId == Guid.Empty && ids.Count > 0)
                {
                    currentId = ids[0];
                }

                for (int i = 0; i < ids.Count; i++)
                {
                    Guid id = ids[i];
                    string? customName = null;
                    string? wallpaper = null;

                    try
                    {
                        using var sub = vdKey.OpenSubKey($@"Desktops\{id:B}");
                        if (sub != null)
                        {
                            customName = sub.GetValue("Name") as string;
                            wallpaper = sub.GetValue("Wallpaper") as string;
                        }
                    }
                    catch
                    {
                        // Ignore unreadable desktop subkey.
                    }

                    string displayName = string.IsNullOrWhiteSpace(customName) ? $"桌面 {i + 1}" : customName.Trim();
                    string? resolvedWallpaper = !string.IsNullOrWhiteSpace(wallpaper) && File.Exists(wallpaper)
                        ? wallpaper
                        : globalWallpaper;

                    result.Add(new VirtualDesktopInfo
                    {
                        Id = id,
                        Index = i,
                        Name = displayName,
                        IsCurrent = id == currentId || (currentId == Guid.Empty && i == 0),
                        WallpaperPath = resolvedWallpaper,
                        PreviewImage = GetDesktopPreviewImage(id, resolvedWallpaper)
                    });
                }
            }
        }
        catch
        {
            // Fall through to single default desktop below.
        }

        if (result.Count == 0)
        {
            result.Add(new VirtualDesktopInfo
            {
                Id = currentId,
                Index = 0,
                Name = "桌面 1",
                IsCurrent = true,
                WallpaperPath = globalWallpaper,
                PreviewImage = GetDesktopPreviewImage(currentId, globalWallpaper)
            });
        }
        else if (!result.Any(d => d.IsCurrent))
        {
            // Ensure at least one desktop is marked current if registry CurrentVirtualDesktop lagged behind.
            var first = result[0];
            result[0] = new VirtualDesktopInfo
            {
                Id = first.Id,
                Index = first.Index,
                Name = first.Name,
                IsCurrent = true,
                WallpaperPath = first.WallpaperPath,
                PreviewImage = first.PreviewImage
            };
        }

        // Prune snapshots of deleted desktops.
        var activeSet = new HashSet<Guid>(ids);
        if (activeSet.Count > 0)
        {
            foreach (var key in DesktopSnapshotCache.Keys)
            {
                if (!activeSet.Contains(key))
                {
                    DesktopSnapshotCache.TryRemove(key, out _);
                    DesktopSnapshotTicks.TryRemove(key, out _);
                }
            }
        }

        if (includeNewDesktopCard)
        {
            result.Add(new VirtualDesktopInfo
            {
                Id = Guid.Empty,
                Index = result.Count,
                Name = "新建桌面",
                IsCurrent = false,
                IsNewDesktopAction = true
            });
        }

        return result;
    }

    /// <summary>
    /// Captures a compact ~25KB JPEG snapshot of the primary/active screen for the active virtual desktop.
    /// Must only be called when the switcher overlay is hidden!
    /// </summary>
    public static bool CaptureCurrentDesktopSnapshotIfStale(Guid desktopId, Rectangle? monitorBounds = null, int minIntervalSeconds = 12)
    {
        if (desktopId == Guid.Empty) return false;

        long now = Stopwatch.GetTimestamp();
        if (DesktopSnapshotTicks.TryGetValue(desktopId, out long lastTick))
        {
            double elapsed = (now - lastTick) / (double)Stopwatch.Frequency;
            if (elapsed < minIntervalSeconds) return false;
        }

        try
        {
            Rectangle bounds = monitorBounds ?? Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
            if (bounds.Width < 100 || bounds.Height < 100) return false;

            using var screenBmp = new Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(screenBmp))
            {
                g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
            }

            double scale = bounds.Width > DesktopSnapshotMaxWidth
                ? (double)DesktopSnapshotMaxWidth / bounds.Width
                : 1.0;
            int dstW = Math.Max(1, (int)Math.Round(bounds.Width * scale));
            int dstH = Math.Max(1, (int)Math.Round(bounds.Height * scale));

            using var resized = new Bitmap(dstW, dstH, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(resized))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(screenBmp, 0, 0, dstW, dstH);
            }

            byte[]? jpeg = EncodeJpeg(resized, DesktopSnapshotJpegQuality);
            if (jpeg != null && jpeg.Length > 0)
            {
                DesktopSnapshotCache[desktopId] = jpeg;
                DesktopSnapshotTicks[desktopId] = now;
                return true;
            }
        }
        catch
        {
            // Ignore secure desktop / UAC / headless errors.
        }

        return false;
    }

    public static bool HasDesktopSnapshot(Guid desktopId) =>
        desktopId != Guid.Empty && DesktopSnapshotCache.ContainsKey(desktopId);

    /// <summary>
    /// Switches virtual desktops safely via SendInput (Win + Ctrl + Left / Right),
    /// releasing any currently held Alt/Shift modifiers first so Explorer always honors the shortcut.
    /// </summary>
    public static void SwitchToDesktopByIndex(int currentIndex, int targetIndex)
    {
        int delta = targetIndex - currentIndex;
        if (delta == 0) return;

        ushort arrowKey = delta > 0 ? (ushort)Win32.VK_RIGHT : (ushort)Win32.VK_LEFT;
        int steps = Math.Abs(delta);

        _ = Task.Run(async () =>
        {
            ReleaseConflictingModifiers();
            await Task.Delay(25);

            for (int i = 0; i < steps; i++)
            {
                SendWinCtrlCombo(arrowKey, isExtendedKey: true);
                if (i < steps - 1)
                {
                    await Task.Delay(55);
                }
            }
        });
    }

    /// <summary>
    /// Creates and switches to a new virtual desktop via Win + Ctrl + D.
    /// </summary>
    public static void CreateNewVirtualDesktop()
    {
        _ = Task.Run(async () =>
        {
            ReleaseConflictingModifiers();
            await Task.Delay(25);
            SendWinCtrlCombo((ushort)Win32.VK_D, isExtendedKey: false);
        });
    }

    private static void ReleaseConflictingModifiers()
    {
        var inputs = new List<Win32.INPUT>(4);
        AddKeyUpIfPressed(inputs, (ushort)Win32.VK_LMENU);
        AddKeyUpIfPressed(inputs, (ushort)Win32.VK_RMENU);
        AddKeyUpIfPressed(inputs, (ushort)Win32.VK_LSHIFT);
        AddKeyUpIfPressed(inputs, (ushort)Win32.VK_RSHIFT);

        if (inputs.Count > 0)
        {
            Win32.SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<Win32.INPUT>());
        }
    }

    private static void AddKeyUpIfPressed(List<Win32.INPUT> list, ushort vk)
    {
        if ((Win32.GetAsyncKeyState(vk) & 0x8000) != 0)
        {
            list.Add(MakeKeyInput(vk, keyUp: true, extended: vk == Win32.VK_RMENU));
        }
    }

    private static void SendWinCtrlCombo(ushort keyVk, bool isExtendedKey)
    {
        var inputs = new[]
        {
            MakeKeyInput((ushort)Win32.VK_LWIN, keyUp: false, extended: true),
            MakeKeyInput((ushort)Win32.VK_LCONTROL, keyUp: false, extended: false),
            MakeKeyInput(keyVk, keyUp: false, extended: isExtendedKey),
            MakeKeyInput(keyVk, keyUp: true, extended: isExtendedKey),
            MakeKeyInput((ushort)Win32.VK_LCONTROL, keyUp: true, extended: false),
            MakeKeyInput((ushort)Win32.VK_LWIN, keyUp: true, extended: true)
        };
        Win32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Win32.INPUT>());
    }

    private static Win32.INPUT MakeKeyInput(ushort vk, bool keyUp, bool extended)
    {
        uint flags = 0;
        if (extended) flags |= Win32.KEYEVENTF_EXTENDEDKEY;
        if (keyUp) flags |= Win32.KEYEVENTF_KEYUP;

        return new Win32.INPUT
        {
            type = Win32.INPUT_KEYBOARD,
            u = new Win32.InputUnion
            {
                ki = new Win32.KEYBDINPUT
                {
                    wVk = vk,
                    wScan = 0,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    private static ImageSource? GetDesktopPreviewImage(Guid desktopId, string? wallpaperPath)
    {
        if (desktopId != Guid.Empty && DesktopSnapshotCache.TryGetValue(desktopId, out var snapBytes))
        {
            var img = DecodeJpegBytes(snapBytes);
            if (img != null) return img;
        }

        if (!string.IsNullOrWhiteSpace(wallpaperPath) && File.Exists(wallpaperPath))
        {
            byte[]? cachedThumb = WallpaperThumbCache.GetOrAdd(wallpaperPath, LoadWallpaperThumbnailBytes);
            if (cachedThumb != null && cachedThumb.Length > 0)
            {
                return DecodeJpegBytes(cachedThumb);
            }
        }

        return null;
    }

    private static byte[] LoadWallpaperThumbnailBytes(string path)
    {
        try
        {
            using var img = Image.FromFile(path);
            double scale = img.Width > DesktopSnapshotMaxWidth
                ? (double)DesktopSnapshotMaxWidth / img.Width
                : 1.0;
            int dstW = Math.Max(1, (int)Math.Round(img.Width * scale));
            int dstH = Math.Max(1, (int)Math.Round(img.Height * scale));

            using var resized = new Bitmap(dstW, dstH, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(resized))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(img, 0, 0, dstW, dstH);
            }
            return EncodeJpeg(resized, 78L) ?? Array.Empty<byte>();
        }
        catch
        {
            return Array.Empty<byte>();
        }
    }

    private static BitmapSource? DecodeJpegBytes(byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? EncodeJpeg(Bitmap bmp, long quality)
    {
        try
        {
            using var ms = new MemoryStream();
            if (JpegEncoder != null)
            {
                using var encParams = new EncoderParameters(1);
                encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                bmp.Save(ms, JpegEncoder, encParams);
            }
            else
            {
                bmp.Save(ms, ImageFormat.Jpeg);
            }
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static Guid ReadCurrentDesktopIdFromRegistry()
    {
        try
        {
            using var vdKey = Registry.CurrentUser.OpenSubKey(VirtualDesktopsRegPath);
            if (vdKey?.GetValue("CurrentVirtualDesktop") is byte[] bytes && bytes.Length == 16)
            {
                return new Guid(bytes);
            }
        }
        catch
        {
            // Ignore registry errors.
        }
        return Guid.Empty;
    }

    private static string? ReadGlobalWallpaperPath()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            string? path = key?.GetValue("WallPaper") as string;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                return path;
            }
        }
        catch
        {
            // Ignore registry errors.
        }
        return null;
    }

    private static bool TryGetCurrentDesktopIdFromWindow(IVirtualDesktopManager mgr, IntPtr hwnd, out Guid desktopId)
    {
        desktopId = Guid.Empty;
        try
        {
            if (mgr.IsWindowOnCurrentVirtualDesktop(hwnd, out bool onCurrent) == 0 &&
                onCurrent &&
                mgr.GetWindowDesktopId(hwnd, out desktopId) == 0 &&
                desktopId != Guid.Empty)
            {
                return true;
            }
        }
        catch
        {
            // Ignore windows whose desktop cannot be queried.
        }
        return false;
    }
}
