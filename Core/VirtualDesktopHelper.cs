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
    private static readonly Guid ClsidImmersiveShell = new("C2F03A33-21F5-47FA-B4BB-156362A2F239");
    private static readonly Guid SidVirtualDesktopManagerInternal = new("C5E0CDCA-7B6E-41B2-9FC4-D93975CC467B");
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

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
    private interface IServiceProvider10
    {
        [PreserveSig]
        int QueryService(ref Guid guidService, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppvObject);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9")]
    private interface IObjectArray
    {
        void GetCount(out int count);
        void GetAt(int index, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object item);
    }

    // Win11 22H2 / 23H2 / 24H2 / 25H2 / 26H2+ IVirtualDesktop
    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("3F07F4BE-B107-441A-AF0F-39D82529072C")]
    private interface IVirtualDesktopWin11
    {
        bool IsViewVisible(IntPtr view);
        Guid GetId();
    }

    // Win11 24H2 / 25H2 / 26H2+ (Build 26100–26300+)
    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("53F5CA0B-158F-4124-900C-057158060B27")]
    private interface IVirtualDesktopManagerInternal24H2
    {
        int GetCount();
        void MoveViewToDesktop(IntPtr view, IVirtualDesktopWin11 desktop);
        bool CanViewMoveDesktops(IntPtr view);
        IVirtualDesktopWin11 GetCurrentDesktop();
        void GetDesktops(out IObjectArray desktops);
        [PreserveSig] int GetAdjacentDesktop(IVirtualDesktopWin11 from, int direction, out IVirtualDesktopWin11 desktop);
        void SwitchDesktop(IVirtualDesktopWin11 desktop);
        void SwitchDesktopAndMoveForegroundView(IVirtualDesktopWin11 desktop);
        IVirtualDesktopWin11 CreateDesktop();
        void MoveDesktop(IVirtualDesktopWin11 desktop, int nIndex);
        void RemoveDesktop(IVirtualDesktopWin11 desktop, IVirtualDesktopWin11 fallback);
        IVirtualDesktopWin11 FindDesktop(ref Guid desktopid);
        void GetDesktopSwitchIncludeExcludeViews(IVirtualDesktopWin11 desktop, out IObjectArray unknown1, out IObjectArray unknown2);
        void SetDesktopName(IVirtualDesktopWin11 desktop, [MarshalAs(UnmanagedType.HString)] string name);
        void SetDesktopWallpaper(IVirtualDesktopWin11 desktop, [MarshalAs(UnmanagedType.HString)] string path);
        void UpdateWallpaperPathForAllDesktops([MarshalAs(UnmanagedType.HString)] string path);
        void CopyDesktopState(IntPtr pView0, IntPtr pView1);
        void CreateRemoteDesktop([MarshalAs(UnmanagedType.HString)] string path, out IVirtualDesktopWin11 desktop);
        void SwitchRemoteDesktop(IVirtualDesktopWin11 desktop, IntPtr switchtype);
        void SwitchDesktopWithAnimation(IVirtualDesktopWin11 desktop);
        void GetLastActiveDesktop(out IVirtualDesktopWin11 desktop);
        void WaitForAnimationToComplete();
    }

    // Win11 22H2 / 23H2 (Build 22621.2215+ / 22631)
    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("A3175A2D-EDAF-4EBD-BE29-2395CA6771FA")]
    private interface IVirtualDesktopManagerInternal23H2
    {
        int GetCount();
        void MoveViewToDesktop(IntPtr view, IVirtualDesktopWin11 desktop);
        bool CanViewMoveDesktops(IntPtr view);
        IVirtualDesktopWin11 GetCurrentDesktop();
        void GetDesktops(out IObjectArray desktops);
        [PreserveSig] int GetAdjacentDesktop(IVirtualDesktopWin11 from, int direction, out IVirtualDesktopWin11 desktop);
        void SwitchDesktop(IVirtualDesktopWin11 desktop);
        IVirtualDesktopWin11 CreateDesktop();
        void MoveDesktop(IVirtualDesktopWin11 desktop, int nIndex);
        void RemoveDesktop(IVirtualDesktopWin11 desktop, IVirtualDesktopWin11 fallback);
        IVirtualDesktopWin11 FindDesktop(ref Guid desktopid);
    }

    // Win10 1903–22H2 (Build 18362–19045)
    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("FF72FFDD-BE7E-43FC-9C03-AD81681E88E4")]
    private interface IVirtualDesktopWin10
    {
        bool IsViewVisible(IntPtr view);
        Guid GetId();
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("F31574D6-B682-4CDC-BD56-1827860ABEC6")]
    private interface IVirtualDesktopManagerInternalWin10
    {
        int GetCount();
        void MoveViewToDesktop(IntPtr view, IVirtualDesktopWin10 desktop);
        bool CanViewMoveDesktops(IntPtr view);
        IVirtualDesktopWin10 GetCurrentDesktop();
        void GetDesktops(out IObjectArray desktops);
        [PreserveSig] int GetAdjacentDesktop(IVirtualDesktopWin10 from, int direction, out IVirtualDesktopWin10 desktop);
        void SwitchDesktop(IVirtualDesktopWin10 desktop);
        IVirtualDesktopWin10 CreateDesktop();
        void RemoveDesktop(IVirtualDesktopWin10 desktop, IVirtualDesktopWin10 fallback);
        IVirtualDesktopWin10 FindDesktop(ref Guid desktopid);
    }

    private enum DirectComBackend
    {
        None,
        Win11_24H2,
        Win11_23H2,
        Win10
    }

    private static IVirtualDesktopManager? _manager;
    private static bool _initAttempted;

    private static readonly object DirectComLock = new();
    private static DirectComBackend _directBackend = DirectComBackend.None;
    private static object? _directManager;
    private static bool _directInitAttempted;

    private static bool EnsureDirectComBackend()
    {
        if (_directInitAttempted) return _directBackend != DirectComBackend.None && _directManager != null;

        lock (DirectComLock)
        {
            if (_directInitAttempted) return _directBackend != DirectComBackend.None && _directManager != null;
            _directInitAttempted = true;

            try
            {
                var shellType = Type.GetTypeFromCLSID(ClsidImmersiveShell);
                if (shellType == null) return false;
                if (Activator.CreateInstance(shellType) is not IServiceProvider10 sp) return false;

                // Try Win11 24H2 / 25H2 / 26H2+ first, self-validating FindDesktop(curId) == curId.
                if (TryBindAndValidate24H2(sp)) return true;
                if (TryBindAndValidate23H2(sp)) return true;
                if (TryBindAndValidateWin10(sp)) return true;
            }
            catch
            {
                ResetDirectComBackendNoLock();
            }

            return false;
        }
    }

    private static bool TryBindAndValidate24H2(IServiceProvider10 sp)
    {
        try
        {
            Guid sid = SidVirtualDesktopManagerInternal;
            Guid iid = typeof(IVirtualDesktopManagerInternal24H2).GUID;
            if (sp.QueryService(ref sid, ref iid, out object? obj) == 0 &&
                obj is IVirtualDesktopManagerInternal24H2 mgr)
            {
                Guid curId = mgr.GetCurrentDesktop().GetId();
                if (curId != Guid.Empty && mgr.FindDesktop(ref curId).GetId() == curId)
                {
                    _directManager = mgr;
                    _directBackend = DirectComBackend.Win11_24H2;
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static bool TryBindAndValidate23H2(IServiceProvider10 sp)
    {
        try
        {
            Guid sid = SidVirtualDesktopManagerInternal;
            Guid iid = typeof(IVirtualDesktopManagerInternal23H2).GUID;
            if (sp.QueryService(ref sid, ref iid, out object? obj) == 0 &&
                obj is IVirtualDesktopManagerInternal23H2 mgr)
            {
                Guid curId = mgr.GetCurrentDesktop().GetId();
                if (curId != Guid.Empty && mgr.FindDesktop(ref curId).GetId() == curId)
                {
                    _directManager = mgr;
                    _directBackend = DirectComBackend.Win11_23H2;
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static bool TryBindAndValidateWin10(IServiceProvider10 sp)
    {
        try
        {
            Guid sid = SidVirtualDesktopManagerInternal;
            Guid iid = typeof(IVirtualDesktopManagerInternalWin10).GUID;
            if (sp.QueryService(ref sid, ref iid, out object? obj) == 0 &&
                obj is IVirtualDesktopManagerInternalWin10 mgr)
            {
                Guid curId = mgr.GetCurrentDesktop().GetId();
                if (curId != Guid.Empty && mgr.FindDesktop(ref curId).GetId() == curId)
                {
                    _directManager = mgr;
                    _directBackend = DirectComBackend.Win10;
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static void ResetDirectComBackend()
    {
        lock (DirectComLock)
        {
            ResetDirectComBackendNoLock();
        }
    }

    private static void ResetDirectComBackendNoLock()
    {
        _directManager = null;
        _directBackend = DirectComBackend.None;
        _directInitAttempted = false;
    }

    private static Guid TryGetCurrentDesktopIdDirect()
    {
        if (!EnsureDirectComBackend()) return Guid.Empty;
        try
        {
            lock (DirectComLock)
            {
                return _directBackend switch
                {
                    DirectComBackend.Win11_24H2 when _directManager is IVirtualDesktopManagerInternal24H2 m => m.GetCurrentDesktop().GetId(),
                    DirectComBackend.Win11_23H2 when _directManager is IVirtualDesktopManagerInternal23H2 m => m.GetCurrentDesktop().GetId(),
                    DirectComBackend.Win10 when _directManager is IVirtualDesktopManagerInternalWin10 m => m.GetCurrentDesktop().GetId(),
                    _ => Guid.Empty
                };
            }
        }
        catch
        {
            ResetDirectComBackend();
            return Guid.Empty;
        }
    }

    private static List<Guid>? TryGetDesktopIdsDirect()
    {
        if (!EnsureDirectComBackend()) return null;
        try
        {
            lock (DirectComLock)
            {
                IObjectArray? arr = null;
                Guid vdIid;
                switch (_directBackend)
                {
                    case DirectComBackend.Win11_24H2 when _directManager is IVirtualDesktopManagerInternal24H2 m24:
                        m24.GetDesktops(out arr);
                        vdIid = typeof(IVirtualDesktopWin11).GUID;
                        break;
                    case DirectComBackend.Win11_23H2 when _directManager is IVirtualDesktopManagerInternal23H2 m23:
                        m23.GetDesktops(out arr);
                        vdIid = typeof(IVirtualDesktopWin11).GUID;
                        break;
                    case DirectComBackend.Win10 when _directManager is IVirtualDesktopManagerInternalWin10 m10:
                        m10.GetDesktops(out arr);
                        vdIid = typeof(IVirtualDesktopWin10).GUID;
                        break;
                    default:
                        return null;
                }

                if (arr == null) return null;
                arr.GetCount(out int count);
                var list = new List<Guid>(count);
                for (int i = 0; i < count; i++)
                {
                    Guid itemIid = vdIid;
                    arr.GetAt(i, ref itemIid, out object item);
                    Guid id = item switch
                    {
                        IVirtualDesktopWin11 v11 => v11.GetId(),
                        IVirtualDesktopWin10 v10 => v10.GetId(),
                        _ => Guid.Empty
                    };
                    if (id != Guid.Empty) list.Add(id);
                }
                return list;
            }
        }
        catch
        {
            ResetDirectComBackend();
            return null;
        }
    }

    /// <summary>
    /// Switches directly to any virtual desktop in a single instant jump via Direct COM (no stepping through 2, 3, 4),
    /// handing off foreground focus via Shell_TrayWnd after overlay Hide() settles so Windows never snaps back,
    /// and automatically verifying + falling back to SendInput if Direct COM did not switch.
    /// </summary>
    public static void SwitchToDesktop(Guid targetDesktopId, int currentIndex, int targetIndex)
    {
        if (targetDesktopId == Guid.Empty)
        {
            SwitchToDesktopByIndex(currentIndex, targetIndex);
            return;
        }

        _ = Task.Run(async () =>
        {
            // Let WPF finish processing Hide() & MouseLeftButtonDown before switching desktops.
            await Task.Delay(35);

            bool switched = TryDirectSwitchDesktop(targetDesktopId, useAnimation: false);
            if (switched)
            {
                await Task.Delay(40);
                if (TryGetCurrentDesktopIdDirect() == targetDesktopId)
                {
                    return;
                }
            }

            // Second attempt with SwitchDesktopWithAnimation on Win11 24H2+.
            if (TryDirectSwitchDesktop(targetDesktopId, useAnimation: true))
            {
                await Task.Delay(60);
                if (TryGetCurrentDesktopIdDirect() == targetDesktopId)
                {
                    return;
                }
            }

            // Ultimate safety fallback: step via Win + Ctrl + Left/Right.
            SwitchToDesktopByIndex(currentIndex, targetIndex);
        });
    }

    private static bool TryDirectSwitchDesktop(Guid targetDesktopId, bool useAnimation)
    {
        if (!EnsureDirectComBackend()) return false;
        try
        {
            // Hand foreground focus cleanly to taskbar so the old desktop's foreground app
            // never re-activates and snaps Windows back to Desktop 1.
            IntPtr trayHwnd = ActivateShellTrayForSwitch();

            lock (DirectComLock)
            {
                Guid id = targetDesktopId;
                switch (_directBackend)
                {
                    case DirectComBackend.Win11_24H2 when _directManager is IVirtualDesktopManagerInternal24H2 m24:
                        var d24 = m24.FindDesktop(ref id);
                        try { m24.WaitForAnimationToComplete(); } catch { }
                        if (useAnimation)
                        {
                            m24.SwitchDesktopWithAnimation(d24);
                            try { m24.WaitForAnimationToComplete(); } catch { }
                        }
                        else
                        {
                            m24.SwitchDesktop(d24);
                        }
                        break;
                    case DirectComBackend.Win11_23H2 when _directManager is IVirtualDesktopManagerInternal23H2 m23:
                        m23.SwitchDesktop(m23.FindDesktop(ref id));
                        break;
                    case DirectComBackend.Win10 when _directManager is IVirtualDesktopManagerInternalWin10 m10:
                        m10.SwitchDesktop(m10.FindDesktop(ref id));
                        break;
                    default:
                        return false;
                }
            }

            if (trayHwnd != IntPtr.Zero)
            {
                Win32.ShowWindow(trayHwnd, Win32.SW_MINIMIZE);
            }
            return true;
        }
        catch
        {
            ResetDirectComBackend();
        }
        return false;
    }

    private static IntPtr ActivateShellTrayForSwitch()
    {
        IntPtr trayHwnd = Win32.FindWindow("Shell_TrayWnd", null);
        if (trayHwnd == IntPtr.Zero) return IntPtr.Zero;

        uint trayTid = Win32.GetWindowThreadProcessId(trayHwnd, out _);
        IntPtr fgHwnd = Win32.GetForegroundWindow();
        uint fgTid = fgHwnd != IntPtr.Zero ? Win32.GetWindowThreadProcessId(fgHwnd, out _) : 0;
        uint curTid = Win32.GetCurrentThreadId();

        bool attachTray = false;
        bool attachFg = false;
        try
        {
            if (trayTid != 0 && trayTid != curTid)
                attachTray = Win32.AttachThreadInput(trayTid, curTid, true);
            if (fgTid != 0 && fgTid != curTid && fgTid != trayTid)
                attachFg = Win32.AttachThreadInput(fgTid, curTid, true);

            Win32.SetForegroundWindow(trayHwnd);
        }
        finally
        {
            if (attachFg) Win32.AttachThreadInput(fgTid, curTid, false);
            if (attachTray) Win32.AttachThreadInput(trayTid, curTid, false);
        }

        return trayHwnd;
    }

    /// <summary>
    /// Silently removes a target virtual desktop via Direct COM without switching away from the current desktop.
    /// Returns true if removed silently via Direct COM; returns false so the caller can fall back to Win+Ctrl+F4.
    /// </summary>
    public static bool TryDirectRemoveDesktop(Guid targetDesktopId, Guid preferredFallbackId)
    {
        if (targetDesktopId == Guid.Empty || !EnsureDirectComBackend()) return false;

        try
        {
            var ids = TryGetDesktopIdsDirect();
            if (ids == null || ids.Count <= 1) return false;

            int targetIdx = ids.IndexOf(targetDesktopId);
            if (targetIdx < 0) return false;

            Guid fallbackId = preferredFallbackId;
            if (fallbackId == Guid.Empty || fallbackId == targetDesktopId || !ids.Contains(fallbackId))
            {
                int fallbackIdx = targetIdx > 0 ? targetIdx - 1 : 1;
                fallbackId = ids[fallbackIdx];
            }

            lock (DirectComLock)
            {
                Guid tId = targetDesktopId;
                Guid fId = fallbackId;
                switch (_directBackend)
                {
                    case DirectComBackend.Win11_24H2 when _directManager is IVirtualDesktopManagerInternal24H2 m24:
                        m24.RemoveDesktop(m24.FindDesktop(ref tId), m24.FindDesktop(ref fId));
                        break;
                    case DirectComBackend.Win11_23H2 when _directManager is IVirtualDesktopManagerInternal23H2 m23:
                        m23.RemoveDesktop(m23.FindDesktop(ref tId), m23.FindDesktop(ref fId));
                        break;
                    case DirectComBackend.Win10 when _directManager is IVirtualDesktopManagerInternalWin10 m10:
                        m10.RemoveDesktop(m10.FindDesktop(ref tId), m10.FindDesktop(ref fId));
                        break;
                    default:
                        return false;
                }
            }

            DesktopSnapshotCache.TryRemove(targetDesktopId, out _);
            DesktopSnapshotTicks.TryRemove(targetDesktopId, out _);
            return true;
        }
        catch
        {
            ResetDirectComBackend();
            return false;
        }
    }

    private static bool TryDirectCreateAndSwitchDesktop()
    {
        if (!EnsureDirectComBackend()) return false;
        try
        {
            IntPtr trayHwnd = ActivateShellTrayForSwitch();
            lock (DirectComLock)
            {
                switch (_directBackend)
                {
                    case DirectComBackend.Win11_24H2 when _directManager is IVirtualDesktopManagerInternal24H2 m24:
                        var d24 = m24.CreateDesktop();
                        m24.SwitchDesktop(d24);
                        break;
                    case DirectComBackend.Win11_23H2 when _directManager is IVirtualDesktopManagerInternal23H2 m23:
                        var d23 = m23.CreateDesktop();
                        m23.SwitchDesktop(d23);
                        break;
                    case DirectComBackend.Win10 when _directManager is IVirtualDesktopManagerInternalWin10 m10:
                        var d10 = m10.CreateDesktop();
                        m10.SwitchDesktop(d10);
                        break;
                    default:
                        return false;
                }
            }
            if (trayHwnd != IntPtr.Zero)
            {
                Win32.ShowWindow(trayHwnd, Win32.SW_MINIMIZE);
            }
            return true;
        }
        catch
        {
            ResetDirectComBackend();
        }
        return false;
    }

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
        Guid directCurrent = TryGetCurrentDesktopIdDirect();
        if (directCurrent != Guid.Empty)
        {
            return directCurrent;
        }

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
        var ids = TryGetDesktopIdsDirect() ?? new List<Guid>();

        try
        {
            using var vdKey = Registry.CurrentUser.OpenSubKey(VirtualDesktopsRegPath);
            if (vdKey != null)
            {
                if (ids.Count == 0 && vdKey.GetValue("VirtualDesktopIDs") is byte[] rawIds && rawIds.Length >= 16)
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
    /// Creates and switches to a new virtual desktop instantly via Direct COM, falling back to Win + Ctrl + D.
    /// </summary>
    public static void CreateNewVirtualDesktop()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(35);
            if (TryDirectCreateAndSwitchDesktop())
            {
                return;
            }

            ReleaseConflictingModifiers();
            await Task.Delay(25);
            SendWinCtrlCombo((ushort)Win32.VK_D, isExtendedKey: false);
        });
    }

    /// <summary>
    /// Safely deletes a virtual desktop using native Win + Ctrl + F4 with Registry GUID verification
    /// (works across Win10 / Win11 22H2~26H2+ without undocumented internal COM).
    /// When deleting a non-current desktop, automatically returns to the user's original desktop afterwards.
    /// </summary>
    public static void DeleteDesktop(Guid originalDesktopId, Guid targetDesktopId)
    {
        if (targetDesktopId == Guid.Empty) return;

        _ = Task.Run(async () =>
        {
            var initialIds = ReadDesktopIdsFromRegistry();
            if (initialIds.Count <= 1) return; // Windows requires at least one virtual desktop.

            ReleaseConflictingModifiers();
            await Task.Delay(30);

            bool deletingCurrent = originalDesktopId == targetDesktopId;

            if (!deletingCurrent)
            {
                bool reachedTarget = await NavigateToDesktopIdAsync(targetDesktopId);
                if (!reachedTarget) return; // Safety guard: never delete if we didn't confirm landing on target!
            }
            else
            {
                Guid cur = ReadCurrentDesktopIdFromRegistry();
                if (cur != Guid.Empty && cur != targetDesktopId) return;
            }

            // Close the verified active target desktop natively (open windows are moved safely by Windows).
            SendWinCtrlCombo((ushort)Win32.VK_F4, isExtendedKey: false);
            DesktopSnapshotCache.TryRemove(targetDesktopId, out _);
            DesktopSnapshotTicks.TryRemove(targetDesktopId, out _);

            // Wait briefly for Explorer to finish removing the desktop and updating the Registry.
            for (int wait = 0; wait < 12; wait++)
            {
                await Task.Delay(35);
                var updatedIds = ReadDesktopIdsFromRegistry();
                if (!updatedIds.Contains(targetDesktopId)) break;
            }

            if (!deletingCurrent && originalDesktopId != Guid.Empty)
            {
                await NavigateToDesktopIdAsync(originalDesktopId);
            }
        });
    }

    private static async Task<bool> NavigateToDesktopIdAsync(Guid destinationId)
    {
        if (destinationId == Guid.Empty) return false;

        for (int attempt = 0; attempt < 12; attempt++)
        {
            var ids = ReadDesktopIdsFromRegistry();
            Guid currentId = ReadCurrentDesktopIdFromRegistry();
            if (currentId == destinationId) return true;

            int curIdx = ids.IndexOf(currentId);
            int dstIdx = ids.IndexOf(destinationId);
            if (curIdx < 0 || dstIdx < 0) return false;

            ushort arrowKey = dstIdx > curIdx ? (ushort)Win32.VK_RIGHT : (ushort)Win32.VK_LEFT;
            SendWinCtrlCombo(arrowKey, isExtendedKey: true);

            // Wait until Registry reflects the step change (usually ~30-60ms).
            for (int poll = 0; poll < 8; poll++)
            {
                await Task.Delay(25);
                Guid nowId = ReadCurrentDesktopIdFromRegistry();
                if (nowId == destinationId) return true;
                if (nowId != currentId) break;
            }
        }

        return ReadCurrentDesktopIdFromRegistry() == destinationId;
    }

    private static List<Guid> ReadDesktopIdsFromRegistry()
    {
        var ids = new List<Guid>();
        try
        {
            using var vdKey = Registry.CurrentUser.OpenSubKey(VirtualDesktopsRegPath);
            if (vdKey?.GetValue("VirtualDesktopIDs") is byte[] rawIds && rawIds.Length >= 16)
            {
                int count = rawIds.Length / 16;
                var slice = new byte[16];
                for (int i = 0; i < count; i++)
                {
                    Buffer.BlockCopy(rawIds, i * 16, slice, 0, 16);
                    ids.Add(new Guid(slice));
                }
            }
        }
        catch
        {
            // Ignore registry errors.
        }
        return ids;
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
