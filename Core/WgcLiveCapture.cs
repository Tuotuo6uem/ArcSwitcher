using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace ArcSwitcher.Core;

/// <summary>
/// Manages a shared D3D11 device and creates per-window Windows.Graphics.Capture (WGC) real-time streams
/// that push frames into WPF WriteableBitmaps with automatic high-resolution downsampling for 4K sources.
/// </summary>
public sealed class WgcCaptureManager : IDisposable
{
    private readonly object _d3dLock = new();
    private IntPtr _d3dDevice = IntPtr.Zero;
    private IntPtr _d3dContext = IntPtr.Zero;
    private IDirect3DDevice? _winrtDevice;
    private bool _initAttempted;
    private bool _isSupported;
    private int _initializing;
    public string? LastInitError { get; private set; }

    /// <summary>
    /// Non-blocking readiness check: returns true only when D3D11 + WinRT GraphicsDevice are already initialized.
    /// Never stalls the WPF UI thread on dual-GPU laptops.
    /// </summary>
    public bool IsReady => _initAttempted && _isSupported && _winrtDevice != null;

    /// <summary>
    /// Returns true if initialization already completed and confirmed WGC is unsupported on this OS.
    /// </summary>
    public bool IsConfirmedUnsupported => _initAttempted && !_isSupported && Volatile.Read(ref _initializing) == 0;

    public bool IsAvailable
    {
        get
        {
            EnsureInitialized();
            return _isSupported && _winrtDevice != null;
        }
    }

    /// <summary>
    /// Asynchronously initializes the shared D3D11 device on a background thread so opening Alt+Tab
    /// after an idle memory trim never blocks the UI thread for 300-500ms on Optimus/dual-GPU laptops.
    /// </summary>
    public void WarmupAsync(Action? onReady = null)
    {
        if (IsReady)
        {
            onReady?.Invoke();
            return;
        }
        if (IsConfirmedUnsupported) return;
        if (Interlocked.CompareExchange(ref _initializing, 1, 0) != 0) return;

        _ = Task.Run(() =>
        {
            try
            {
                EnsureInitialized();
            }
            finally
            {
                Interlocked.Exchange(ref _initializing, 0);
            }

            if (IsReady)
            {
                onReady?.Invoke();
            }
        });
    }

    private void EnsureInitialized()
    {
        if (_initAttempted) return;
        lock (_d3dLock)
        {
            if (_initAttempted) return;
            _initAttempted = true;

            try
            {
                if (!GraphicsCaptureSession.IsSupported())
                {
                    _isSupported = false;
                    return;
                }

                // D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20
                int hr = D3D11Interop.D3D11CreateDevice(
                    IntPtr.Zero,
                    D3D11Interop.D3D_DRIVER_TYPE_HARDWARE,
                    IntPtr.Zero,
                    0x20,
                    IntPtr.Zero,
                    0,
                    D3D11Interop.D3D11_SDK_VERSION,
                    out _d3dDevice,
                    out _,
                    out _d3dContext);

                if (hr < 0 || _d3dDevice == IntPtr.Zero)
                {
                    hr = D3D11Interop.D3D11CreateDevice(
                        IntPtr.Zero,
                        D3D11Interop.D3D_DRIVER_TYPE_WARP,
                        IntPtr.Zero,
                        0x20,
                        IntPtr.Zero,
                        0,
                        D3D11Interop.D3D11_SDK_VERSION,
                        out _d3dDevice,
                        out _,
                        out _d3dContext);
                }

                if (hr < 0 || _d3dDevice == IntPtr.Zero)
                {
                    _isSupported = false;
                    return;
                }

                Guid dxgiDeviceGuid = D3D11Interop.IID_IDXGIDevice;
                hr = Marshal.QueryInterface(_d3dDevice, in dxgiDeviceGuid, out IntPtr dxgiDevice);
                if (hr < 0 || dxgiDevice == IntPtr.Zero)
                {
                    _isSupported = false;
                    return;
                }

                try
                {
                    hr = D3D11Interop.CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out IntPtr inspectableDevice);
                    if (hr < 0 || inspectableDevice == IntPtr.Zero)
                    {
                        LastInitError = $"CreateDirect3D11DeviceFromDXGIDevice hr=0x{hr:X8}";
                        _isSupported = false;
                        return;
                    }

                    try
                    {
                        _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectableDevice);
                        _isSupported = _winrtDevice != null;
                    }
                    finally
                    {
                        Marshal.Release(inspectableDevice);
                    }
                }
                finally
                {
                    Marshal.Release(dxgiDevice);
                }
            }
            catch (Exception ex)
            {
                LastInitError = ex.Message;
                _isSupported = false;
            }
        }
    }

    public WgcWindowStream? TryStartWindowStream(
        IntPtr hwnd,
        int maxOutputWidth,
        int minFrameIntervalMs,
        Dispatcher uiDispatcher,
        Action<WriteableBitmap> onFrameReady,
        Func<bool>? shouldPauseUpload = null)
    {
        if (!IsReady || hwnd == IntPtr.Zero || _winrtDevice == null)
            return null;

        try
        {
            var item = D3D11Interop.CreateCaptureItemForWindow(hwnd);
            if (item == null || item.Size.Width <= 16 || item.Size.Height <= 16)
                return null;

            var stream = new WgcWindowStream(
                _d3dLock,
                _d3dDevice,
                _d3dContext,
                _winrtDevice,
                item,
                maxOutputWidth,
                minFrameIntervalMs,
                uiDispatcher,
                onFrameReady,
                shouldPauseUpload);

            stream.Start();
            return stream;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Releases the shared D3D11 device and WinRT GraphicsDevice while idle to reclaim
    /// ~60-100MB of GPU driver / DXGI working set. Automatically re-initializes on next Alt+Tab.
    /// </summary>
    public void ReleaseIdleDevice()
    {
        lock (_d3dLock)
        {
            _winrtDevice?.Dispose();
            _winrtDevice = null;

            if (_d3dContext != IntPtr.Zero)
            {
                Marshal.Release(_d3dContext);
                _d3dContext = IntPtr.Zero;
            }

            if (_d3dDevice != IntPtr.Zero)
            {
                Marshal.Release(_d3dDevice);
                _d3dDevice = IntPtr.Zero;
            }

            _initAttempted = false;
            _isSupported = false;
        }
    }

    public void Dispose()
    {
        ReleaseIdleDevice();
    }
}

public sealed class WgcWindowStream : IDisposable
{
    private readonly object _d3dLock;
    private readonly IntPtr _d3dDevice;
    private readonly IntPtr _d3dContext;
    private readonly IDirect3DDevice _winrtDevice;
    private readonly GraphicsCaptureItem _item;
    private readonly int _maxOutputWidth;
    private readonly long _baseFrameIntervalTicks;
    private long _dynamicFrameIntervalTicks;
    private readonly Dispatcher _uiDispatcher;
    private readonly Action<WriteableBitmap> _onFrameReady;
    private readonly Func<bool>? _shouldPauseUpload;

    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
    private IntPtr _stagingTexture = IntPtr.Zero;
    private uint _stagingW;
    private uint _stagingH;

    private byte[]? _pixelBuffer;
    private WriteableBitmap? _writeableBitmap;
    private SizeInt32 _lastPoolSize;
    private long _lastFrameTick;
    private int _uiUpdatePending;
    private volatile bool _disposed;

    public WriteableBitmap? CurrentBitmap => _writeableBitmap;

    internal WgcWindowStream(
        object d3dLock,
        IntPtr d3dDevice,
        IntPtr d3dContext,
        IDirect3DDevice winrtDevice,
        GraphicsCaptureItem item,
        int maxOutputWidth,
        int minFrameIntervalMs,
        Dispatcher uiDispatcher,
        Action<WriteableBitmap> onFrameReady,
        Func<bool>? shouldPauseUpload = null)
    {
        _d3dLock = d3dLock;
        _d3dDevice = d3dDevice;
        _d3dContext = d3dContext;
        _winrtDevice = winrtDevice;
        _item = item;
        _maxOutputWidth = Math.Clamp(maxOutputWidth, 480, 2560);
        _baseFrameIntervalTicks = (long)(Stopwatch.Frequency * (Math.Max(16, minFrameIntervalMs) / 1000.0));
        _dynamicFrameIntervalTicks = _baseFrameIntervalTicks;
        _uiDispatcher = uiDispatcher;
        _onFrameReady = onFrameReady;
        _shouldPauseUpload = shouldPauseUpload;
    }

    internal void Start()
    {
        _lastPoolSize = _item.Size;
        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            1,
            _lastPoolSize);

        _framePool.FrameArrived += OnFrameArrived;
        _session = _framePool.CreateCaptureSession(_item);

        try
        {
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsCursorCaptureEnabled"))
            {
                _session.IsCursorCaptureEnabled = false;
            }
        }
        catch { }

        try
        {
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
            {
                _session.IsBorderRequired = false;
            }
        }
        catch { }

        _session.StartCapture();
    }

    /// <summary>
    /// Creates a frozen snapshot BitmapSource from the latest rendered WriteableBitmap so
    /// WindowEnumerator's cache retains an ultra-crisp frame when the switcher closes.
    /// Must be called on the UI thread before or after Dispose.
    /// </summary>
    public BitmapSource? CaptureFrozenSnapshot()
    {
        if (_writeableBitmap == null) return null;
        try
        {
            var clone = _writeableBitmap.Clone();
            clone.Freeze();
            return clone;
        }
        catch
        {
            return null;
        }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (_disposed) return;

        using var frame = sender.TryGetNextFrame();
        if (frame == null || _disposed) return;

        var contentSize = frame.ContentSize;
        if (contentSize.Width <= 16 || contentSize.Height <= 16) return;

        if (contentSize.Width != _lastPoolSize.Width || contentSize.Height != _lastPoolSize.Height)
        {
            _lastPoolSize = contentSize;
            try
            {
                sender.Recreate(
                    _winrtDevice,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    1,
                    _lastPoolSize);
            }
            catch { }
        }

        // Pause D3D11 readback & UI bitmap uploads while the wheel is actively gliding so
        // CompositionTarget.Rendering keeps 100% exclusive access for silky 120+ FPS animation.
        if (_shouldPauseUpload?.Invoke() == true) return;

        // Throttle frame extraction if a UI upload is still queued or within adaptive interval.
        long now = Stopwatch.GetTimestamp();
        if (now - _lastFrameTick < Volatile.Read(ref _dynamicFrameIntervalTicks)) return;
        if (Interlocked.CompareExchange(ref _uiUpdatePending, 1, 0) != 0) return;
        _lastFrameTick = now;

        int outW = 0;
        int outH = 0;
        bool copied = false;

        try
        {
            copied = TryExtractFramePixels(frame.Surface, contentSize.Width, contentSize.Height, out outW, out outH);
        }
        catch
        {
            copied = false;
        }

        if (!copied || _disposed || outW <= 0 || outH <= 0)
        {
            Interlocked.Exchange(ref _uiUpdatePending, 0);
            return;
        }

        int capturedW = outW;
        int capturedH = outH;

        // Dispatch at Background priority so CompositionTarget.Rendering (wheel animation) ALWAYS wins over video frame upload.
        _uiDispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            long uiStart = Stopwatch.GetTimestamp();
            try
            {
                if (_disposed || _pixelBuffer == null) return;

                if (_writeableBitmap == null ||
                    _writeableBitmap.PixelWidth != capturedW ||
                    _writeableBitmap.PixelHeight != capturedH)
                {
                    _writeableBitmap = new WriteableBitmap(
                        capturedW,
                        capturedH,
                        96,
                        96,
                        PixelFormats.Bgra32,
                        null);
                }

                int stride = capturedW * 4;
                _writeableBitmap.WritePixels(
                    new Int32Rect(0, 0, capturedW, capturedH),
                    _pixelBuffer,
                    stride,
                    0);

                _onFrameReady(_writeableBitmap);

                // Adaptive GPU load shedding: if WritePixels stalls under heavy 3D game load, back off capture rate cleanly.
                double uploadMs = (Stopwatch.GetTimestamp() - uiStart) * 1000.0 / Stopwatch.Frequency;
                long currentInterval = Volatile.Read(ref _dynamicFrameIntervalTicks);
                if (uploadMs > 9.0)
                {
                    long backedOff = Math.Min(Stopwatch.Frequency / 12, currentInterval + Stopwatch.Frequency / 60);
                    Volatile.Write(ref _dynamicFrameIntervalTicks, backedOff);
                }
                else if (uploadMs < 4.0 && currentInterval > _baseFrameIntervalTicks)
                {
                    long recovered = Math.Max(_baseFrameIntervalTicks, currentInterval - Stopwatch.Frequency / 200);
                    Volatile.Write(ref _dynamicFrameIntervalTicks, recovered);
                }
            }
            catch
            {
                // Ignore transient UI bitmap update errors during shutdown.
            }
            finally
            {
                Interlocked.Exchange(ref _uiUpdatePending, 0);
            }
        });
    }

    private unsafe bool TryExtractFramePixels(IDirect3DSurface surface, int contentW, int contentH, out int outW, out int outH)
    {
        outW = 0;
        outH = 0;

        IntPtr srcTex = D3D11Interop.GetTexture2DFromSurface(surface);
        if (srcTex == IntPtr.Zero) return false;

        try
        {
            lock (_d3dLock)
            {
                if (_disposed || _d3dDevice == IntPtr.Zero || _d3dContext == IntPtr.Zero)
                    return false;

                D3D11Interop.GetTexture2DDesc(srcTex, out var srcDesc);
                if (srcDesc.Width == 0 || srcDesc.Height == 0)
                    return false;

                if (_stagingTexture == IntPtr.Zero || _stagingW != srcDesc.Width || _stagingH != srcDesc.Height)
                {
                    ReleaseStagingTextureNoLock();

                    var stagingDesc = new D3D11Interop.D3D11_TEXTURE2D_DESC
                    {
                        Width = srcDesc.Width,
                        Height = srcDesc.Height,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = srcDesc.Format, // DXGI_FORMAT_B8G8R8A8_UNORM (87)
                        SampleDescCount = 1,
                        SampleDescQuality = 0,
                        Usage = D3D11Interop.D3D11_USAGE_STAGING,
                        BindFlags = 0,
                        CPUAccessFlags = D3D11Interop.D3D11_CPU_ACCESS_READ,
                        MiscFlags = 0
                    };

                    int hrCreate = D3D11Interop.CreateTexture2D(_d3dDevice, ref stagingDesc, out _stagingTexture);
                    if (hrCreate < 0 || _stagingTexture == IntPtr.Zero)
                        return false;

                    _stagingW = srcDesc.Width;
                    _stagingH = srcDesc.Height;
                }

                D3D11Interop.CopyResource(_d3dContext, _stagingTexture, srcTex);

                int hrMap = D3D11Interop.MapRead(_d3dContext, _stagingTexture, out var mapped);
                if (hrMap < 0 || mapped.pData == IntPtr.Zero)
                    return false;

                try
                {
                    int validW = Math.Min(contentW, (int)srcDesc.Width);
                    int validH = Math.Min(contentH, (int)srcDesc.Height);
                    if (validW <= 4 || validH <= 4)
                        return false;

                    // Downsample cleanly by 2x (2x2 box filter) only when source exceeds _maxOutputWidth * 1.45
                    // (e.g. 4K full-screen windows), otherwise copy 1:1 native pixels for razor-sharp text!
                    bool boxDownsample2x = validW > (int)(_maxOutputWidth * 1.45) && validW >= 1600 && validH >= 400;

                    if (boxDownsample2x)
                    {
                        outW = validW / 2;
                        outH = validH / 2;
                        int needed = outW * outH * 4;
                        if (_pixelBuffer == null || _pixelBuffer.Length < needed)
                        {
                            _pixelBuffer = new byte[needed];
                        }

                        byte* basePtr = (byte*)mapped.pData;
                        int rowPitch = (int)mapped.RowPitch;

                        fixed (byte* dstBase = _pixelBuffer)
                        {
                            for (int y = 0; y < outH; y++)
                            {
                                byte* row0 = basePtr + (y * 2) * rowPitch;
                                byte* row1 = row0 + rowPitch;
                                uint* dstRow = (uint*)(dstBase + y * outW * 4);

                                for (int x = 0; x < outW; x++)
                                {
                                    int sx = x * 8;
                                    uint b = ((uint)row0[sx] + row0[sx + 4] + row1[sx] + row1[sx + 4] + 2) >> 2;
                                    uint g = ((uint)row0[sx + 1] + row0[sx + 5] + row1[sx + 1] + row1[sx + 5] + 2) >> 2;
                                    uint r = ((uint)row0[sx + 2] + row0[sx + 6] + row1[sx + 2] + row1[sx + 6] + 2) >> 2;
                                    dstRow[x] = 0xFF000000u | (r << 16) | (g << 8) | b;
                                }
                            }
                        }
                    }
                    else
                    {
                        outW = validW;
                        outH = validH;
                        int dstStride = outW * 4;
                        int needed = dstStride * outH;
                        if (_pixelBuffer == null || _pixelBuffer.Length < needed)
                        {
                            _pixelBuffer = new byte[needed];
                        }

                        byte* basePtr = (byte*)mapped.pData;
                        int rowPitch = (int)mapped.RowPitch;

                        fixed (byte* dstBase = _pixelBuffer)
                        {
                            for (int y = 0; y < outH; y++)
                            {
                                Buffer.MemoryCopy(
                                    basePtr + y * rowPitch,
                                    dstBase + y * dstStride,
                                    dstStride,
                                    dstStride);
                            }
                        }
                    }

                    return true;
                }
                finally
                {
                    D3D11Interop.Unmap(_d3dContext, _stagingTexture);
                }
            }
        }
        finally
        {
            Marshal.Release(srcTex);
        }
    }

    private void ReleaseStagingTextureNoLock()
    {
        if (_stagingTexture != IntPtr.Zero)
        {
            Marshal.Release(_stagingTexture);
            _stagingTexture = IntPtr.Zero;
        }
        _stagingW = 0;
        _stagingH = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_framePool != null)
            {
                _framePool.FrameArrived -= OnFrameArrived;
            }
        }
        catch { }

        try { _session?.Dispose(); } catch { }
        _session = null;

        try { _framePool?.Dispose(); } catch { }
        _framePool = null;

        lock (_d3dLock)
        {
            ReleaseStagingTextureNoLock();
            _pixelBuffer = null;
        }
        _writeableBitmap = null;
    }
}

internal static unsafe class D3D11Interop
{
    public const int D3D_DRIVER_TYPE_HARDWARE = 1;
    public const int D3D_DRIVER_TYPE_WARP = 5;
    public const uint D3D11_SDK_VERSION = 7;

    public const uint D3D11_USAGE_STAGING = 3;
    public const uint D3D11_CPU_ACCESS_READ = 0x20000;
    public const uint D3D11_MAP_READ = 1;

    public static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    public static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    public static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    public static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    public static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_TEXTURE2D_DESC
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public uint SampleDescCount;
        public uint SampleDescQuality;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    public static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        int DriverType,
        IntPtr Software,
        uint Flags,
        IntPtr pFeatureLevels,
        uint FeatureLevels,
        uint SDKVersion,
        out IntPtr ppDevice,
        out uint pFeatureLevel,
        out IntPtr ppImmediateContext);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    public static extern int CreateDirect3D11DeviceFromDXGIDevice(
        IntPtr dxgiDevice,
        out IntPtr graphicsDevice);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string sourceString,
        uint length,
        out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(
        IntPtr activatableClassId,
        ref Guid iid,
        out IntPtr factory);

    public static GraphicsCaptureItem? CreateCaptureItemForWindow(IntPtr hwnd)
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        int hr = WindowsCreateString(className, (uint)className.Length, out IntPtr hClassName);
        if (hr < 0 || hClassName == IntPtr.Zero) return null;

        try
        {
            Guid interopIid = IID_IGraphicsCaptureItemInterop;
            hr = RoGetActivationFactory(hClassName, ref interopIid, out IntPtr interopPtr);
            if (hr < 0 || interopPtr == IntPtr.Zero) return null;

            try
            {
                // IGraphicsCaptureItemInterop::CreateForWindow is slot 3 (right after IUnknown 0..2).
                IntPtr* vtbl = *(IntPtr**)interopPtr;
                var createForWindow = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)vtbl[3];

                Guid itemIid = IID_IGraphicsCaptureItem;
                IntPtr itemPtr = IntPtr.Zero;
                hr = createForWindow(interopPtr, hwnd, &itemIid, &itemPtr);
                if (hr < 0 || itemPtr == IntPtr.Zero) return null;

                try
                {
                    return MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
                }
                finally
                {
                    Marshal.Release(itemPtr);
                }
            }
            finally
            {
                Marshal.Release(interopPtr);
            }
        }
        finally
        {
            WindowsDeleteString(hClassName);
        }
    }

    public static IntPtr GetTexture2DFromSurface(IDirect3DSurface surface)
    {
        var marshaler = MarshalInterface<IDirect3DSurface>.CreateMarshaler2(surface);
        try
        {
            IntPtr surfaceAbi = marshaler.GetAbi();
            if (surfaceAbi == IntPtr.Zero) return IntPtr.Zero;

            Guid accessIid = IID_IDirect3DDxgiInterfaceAccess;
            int hr = Marshal.QueryInterface(surfaceAbi, in accessIid, out IntPtr accessPtr);
            if (hr < 0 || accessPtr == IntPtr.Zero) return IntPtr.Zero;

            try
            {
                // IDirect3DDxgiInterfaceAccess::GetInterface is slot 3.
                IntPtr* vtbl = *(IntPtr**)accessPtr;
                var getInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtbl[3];

                Guid texIid = IID_ID3D11Texture2D;
                IntPtr texPtr = IntPtr.Zero;
                hr = getInterface(accessPtr, &texIid, &texPtr);
                return hr >= 0 ? texPtr : IntPtr.Zero;
            }
            finally
            {
                Marshal.Release(accessPtr);
            }
        }
        finally
        {
            marshaler.Dispose();
        }
    }

    public static void GetTexture2DDesc(IntPtr texture2D, out D3D11_TEXTURE2D_DESC desc)
    {
        // ID3D11Texture2D::GetDesc is slot 10.
        IntPtr* vtbl = *(IntPtr**)texture2D;
        var getDesc = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, void>)vtbl[10];
        fixed (D3D11_TEXTURE2D_DESC* pDesc = &desc)
        {
            getDesc(texture2D, pDesc);
        }
    }

    public static int CreateTexture2D(IntPtr device, ref D3D11_TEXTURE2D_DESC desc, out IntPtr texture2D)
    {
        // ID3D11Device::CreateTexture2D is slot 5.
        IntPtr* vtbl = *(IntPtr**)device;
        var createTex = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, IntPtr, IntPtr*, int>)vtbl[5];
        IntPtr outTex = IntPtr.Zero;
        int hr;
        fixed (D3D11_TEXTURE2D_DESC* pDesc = &desc)
        {
            hr = createTex(device, pDesc, IntPtr.Zero, &outTex);
        }
        texture2D = outTex;
        return hr;
    }

    public static void CopyResource(IntPtr context, IntPtr dstResource, IntPtr srcResource)
    {
        // ID3D11DeviceContext::CopyResource is slot 47.
        IntPtr* vtbl = *(IntPtr**)context;
        var copyRes = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)vtbl[47];
        copyRes(context, dstResource, srcResource);
    }

    public static int MapRead(IntPtr context, IntPtr resource, out D3D11_MAPPED_SUBRESOURCE mapped)
    {
        // ID3D11DeviceContext::Map is slot 14.
        IntPtr* vtbl = *(IntPtr**)context;
        var map = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)vtbl[14];
        D3D11_MAPPED_SUBRESOURCE outMap = default;
        int hr = map(context, resource, 0, D3D11_MAP_READ, 0, &outMap);
        mapped = outMap;
        return hr;
    }

    public static void Unmap(IntPtr context, IntPtr resource)
    {
        // ID3D11DeviceContext::Unmap is slot 15.
        IntPtr* vtbl = *(IntPtr**)context;
        var unmap = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)vtbl[15];
        unmap(context, resource, 0);
    }
}
