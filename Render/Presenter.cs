using System.Runtime.InteropServices;
using RipsawStudio.Interop;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace RipsawStudio.Render;

/// <summary>An RGB picture at the source's own size, on the presenter's device.</summary>
internal sealed class VideoFrame : IDisposable
{
    public ID3D11Texture2D Texture { get; }
    public ID3D11ShaderResourceView Srv { get; }
    public ID3D11RenderTargetView Rtv { get; }
    public int Width { get; }
    public int Height { get; }

    public const Format PixelFormat = Format.B8G8R8A8_UNorm;
    /// <summary>Frames shared with frame generation: Direct3D 12 shaders cannot write BGRA.</summary>
    public const Format SharedFormat = Format.R8G8B8A8_UNorm;

    public Format Format { get; }

    public VideoFrame(ID3D11Device device, int width, int height, bool shared = false)
    {
        Width = width;
        Height = height;
        Format = shared ? SharedFormat : PixelFormat;
        Texture = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource | (shared ? BindFlags.UnorderedAccess : 0),
            // Frame generation opens these from Direct3D 12 or CUDA.
            MiscFlags = shared ? ResourceOptionFlags.Shared | ResourceOptionFlags.SharedNTHandle : ResourceOptionFlags.None,
        });
        Srv = device.CreateShaderResourceView(Texture);
        Rtv = device.CreateRenderTargetView(Texture);
    }

    public void Dispose()
    {
        Rtv.Dispose();
        Srv.Dispose();
        Texture.Dispose();
    }
}

/// <summary>
/// Owns the D3D11 device, the swap chain for the preview window, and the colour pipeline
/// that turns each captured frame into the picture on screen. Callers must serialise their
/// own access: the engine holds one lock around every entry point, because the capture
/// thread (screenshots, resizes) and the render thread (presents) both come here.
/// </summary>
internal sealed class Presenter : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11VideoDevice _videoDevice;
    private readonly ID3D11VideoContext _videoContext;
    private readonly IDXGIFactory2 _factory;
    private readonly bool _tearingSupported;

    /// <summary>
    /// Three, not two. With two buffers in independent flip one is scanning out and one is
    /// the back buffer, so the frame-latency waitable signals immediately (a buffer is free)
    /// while Present blocks waiting for the flip. That inverts which call blocks: the frame
    /// gets chosen before the block instead of after it, and is a whole refresh stale by the
    /// time it reaches the glass. A third buffer gives Present somewhere to queue into, so
    /// MaximumFrameLatency stays the thing that paces us - and it paces us before we choose.
    /// </summary>
    private const uint BufferCountForLatency = 3;

    private SwapChainFlags SwapChainFlags =>
        SwapChainFlags.FrameLatencyWaitableObject |
        (_tearingSupported ? SwapChainFlags.AllowTearing : SwapChainFlags.None);

    private IDXGISwapChain1? _swapChain;
    private IDXGISwapChain2? _swapChain2;
    private IntPtr _frameLatencyWaitable;
    private uint _maxFrameLatency;
    private IntPtr _hwnd;
    private int _backBufferWidth, _backBufferHeight;

    private readonly VideoShaders _shaders;
    private PictureSettings _picture = new();

    /// <summary>The newest frame decoded to RGB; what the window shows.</summary>
    private VideoFrame? _frame;

    /// <summary>
    /// A copy of the card's surface that shaders can read: the source reader's own surfaces
    /// are not guaranteed to carry the shader-resource bind flag, and may be texture arrays.
    /// </summary>
    private ID3D11Texture2D? _inputCopy;
    private ID3D11ShaderResourceView? _inputPlane0, _inputPlane1;
    private ID3D11ShaderResourceView? _uploadSrv;

    // The video processor is only the fallback decoder now, for a surface format the shaders
    // do not read (see VideoShaders for why it left the main path).
    private ID3D11VideoProcessorEnumerator? _vpEnum;
    private ID3D11VideoProcessor? _processor;
    private int _vpInputWidth, _vpInputHeight;
    private readonly Dictionary<(IntPtr Resource, uint Index), ID3D11VideoProcessorInputView> _inputViews = new();
    /// <summary>Reused so the per-frame path allocates nothing the GC has to collect later.</summary>
    private readonly VideoProcessorStream[] _blitStreams = new VideoProcessorStream[1];

    private ID3D11Texture2D? _backBuffer;
    private ID3D11RenderTargetView? _backBufferRtv;
    private DeblockPass? _deblock;
    private ID3D11RenderTargetView? _scratchRtv;

    private ID3D11Texture2D? _uploadStaging;   // software-path scratch
    private ID3D11Texture2D? _uploadTexture;
    private int _uploadWidth, _uploadHeight;

    private readonly object _deviceRcw;

    public IMFDXGIDeviceManager DeviceManager { get; }
    public ID3D11Device Device => _device;
    public ID3D11DeviceContext Context => _context;
    /// <summary>Adapter description, matching the entries from <see cref="ListAdapters"/>.</summary>
    public string AdapterName { get; } = "unknown";
    /// <summary>Adapter name plus feature level, for diagnostics.</summary>
    public string AdapterDetail { get; } = "unknown";
    /// <summary>The adapter's LUID, which is how Direct3D 12 and CUDA find the same GPU.</summary>
    public Vortice.Luid AdapterLuid { get; }
    public uint AdapterVendorId { get; }
    /// <summary>
    /// Refresh rate of the display the window is on. With vsync, this is the hard floor on
    /// how long a frame can wait: a 60 Hz panel means up to 16.7 ms, a 144 Hz panel 6.9 ms.
    /// </summary>
    public double DisplayRefreshHz { get; private set; }
    /// <summary>One refresh of the display, 60 Hz when the rate is unknown.</summary>
    public double RefreshPeriodMs => DisplayRefreshHz > 0 ? 1000 / DisplayRefreshHz : 1000.0 / 60;
    /// <summary>The GPU the window's screen is plugged into, which may not be ours.</summary>
    public string DisplayAdapterName { get; private set; } = "";
    /// <summary>
    /// Drawing on one GPU for a screen plugged into another: every frame is copied between
    /// them, which costs a refresh of delay and makes the pacing irregular.
    /// </summary>
    public bool CrossAdapter =>
        DisplayAdapterName.Length > 0 && !DisplayAdapterName.Equals(AdapterName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Frames handed to DXGI that the display has not shown yet. This is the latency that
    /// hides after Present returns, which no timing around our own calls can see.
    /// </summary>
    public int QueuedFrames { get; private set; }

    /// <summary>How frames are paced, so a trace can state it rather than implying it.</summary>
    public string PacingDescription => _frameLatencyWaitable != IntPtr.Zero
        ? $"waitable swap chain, {BufferCountForLatency} buffers, max frame latency {_maxFrameLatency}"
        : $"NO waitable object, Present will block ({BufferCountForLatency} buffers)";
    public ScalingMode Scaling { get; set; } = ScalingMode.Fit;
    public AspectMode Aspect { get; set; } = AspectMode.Auto;
    /// <summary>Row stride for system-memory frames; negative means bottom-up. 0 = assume packed top-down.</summary>
    public int SoftwareStrideHint { get; set; }
    public bool VSync { get; set; }

    /// <summary>Letterbox colour behind the picture.</summary>
    private static readonly Color4 Background = new(0.05f, 0.05f, 0.06f, 1f);

    /// <summary>Every GPU that could drive the preview, in adapter order.</summary>
    public static List<string> ListAdapters()
    {
        var names = new List<string>();
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
            {
                using (adapter)
                {
                    var description = adapter.Description1;
                    if ((description.Flags & AdapterFlags.Software) != 0) continue;
                    names.Add(description.Description.Trim());
                }
            }
        }
        catch { /* an empty list just means "let Windows choose" */ }
        return names;
    }

    /// <param name="preferredAdapter">Adapter description to use, or null for whatever Windows picks.</param>
    public Presenter(string? preferredAdapter = null)
    {
        var flags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
        var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 };

        _factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();
        // "Automatic" means the GPU the main screen is plugged into. Left to Windows, a desktop
        // with a CPU graphics chip enabled can hand out that chip instead, and then every
        // frame is copied across to the screen's GPU: measured, a dropped frame every few seconds.
        using (var adapter = FindAdapter(preferredAdapter ?? PrimaryDisplayAdapterName()))
        {
            // DriverType must be Unknown whenever an explicit adapter is passed.
            var driverType = adapter is null ? DriverType.Hardware : DriverType.Unknown;
            var hr = D3D11.D3D11CreateDevice(adapter, driverType, flags, levels, out _device!, out _context!);
            if (hr.Failure)
                hr = D3D11.D3D11CreateDevice(adapter, driverType, DeviceCreationFlags.BgraSupport, levels, out _device!, out _context!);
            if (hr.Failure && adapter is not null)
                hr = D3D11.D3D11CreateDevice(null, DriverType.Hardware, flags, levels, out _device!, out _context!);
            hr.CheckError();
        }

        // MF hands samples to us from its own threads, so the device must be thread-safe.
        using (var mt = _device.QueryInterfaceOrNull<ID3D11Multithread>())
            mt?.SetMultithreadProtected(true);

        _videoDevice = _device.QueryInterface<ID3D11VideoDevice>();
        _videoContext = _context.QueryInterface<ID3D11VideoContext>();

        using (var dxgiDevice = _device.QueryInterface<IDXGIDevice1>())
        {
            dxgiDevice.MaximumFrameLatency = 1;   // do not let DXGI buffer ahead
            using var adapter = dxgiDevice.GetAdapter();
            var description = adapter.Description;
            AdapterName = description.Description.Trim();
            AdapterDetail = $"{AdapterName} (feature level {_device.FeatureLevel})";
            AdapterLuid = description.Luid;
            AdapterVendorId = description.VendorId;
        }

        using (var factory5 = _factory.QueryInterfaceOrNull<IDXGIFactory5>())
            _tearingSupported = factory5?.PresentAllowTearing ?? false;

        MfHelpers.Check(Mf.MFCreateDXGIDeviceManager(out uint resetToken, out var manager), "MFCreateDXGIDeviceManager");
        // MF needs the D3D device as a plain COM object, not a Vortice wrapper.
        _deviceRcw = Marshal.GetObjectForIUnknown(_device.NativePointer);
        MfHelpers.Check(manager.ResetDevice(_deviceRcw, resetToken), "IMFDXGIDeviceManager::ResetDevice");
        DeviceManager = manager;

        _shaders = new VideoShaders(_device, _context);
        _deblock = new DeblockPass(_device, _context);
    }

    /// <summary>Applies picture adjustments. Cheap enough to call whenever a slider moves.</summary>
    public void SetPicture(PictureSettings settings)
    {
        _picture = settings.Clone();
        if (_processor is not null) ApplyColorSpace(_processor);
    }

    /// <summary>
    /// Range and matrix for the fallback decoder. Brightness, contrast and saturation are no
    /// longer the video processor's: the display shader applies them on every path.
    /// </summary>
    private void ApplyColorSpace(ID3D11VideoProcessor processor)
    {
        uint limited = (uint)VideoProcessorNominalRange.Range_16_235;
        uint full = (uint)VideoProcessorNominalRange.Range_0_255;
        const uint Bt601 = 0, Bt709 = 1;    // YCbCr_Matrix is a one-bit field, not an enum

        var colour = VideoShaders.Resolve(_picture, _vpInputHeight, rgbSource: false, sourceTaggedFull: false);
        var input = new VideoProcessorColorSpace
        {
            Nominal_Range = _picture.Range == RangeMode.Auto ? (uint)VideoProcessorNominalRange.Undefined
                          : colour.InputFullRange ? full : limited,
            YCbCr_Matrix = colour.Bt709 ? Bt709 : Bt601,
        };
        var output = new VideoProcessorColorSpace { Nominal_Range = full };
        _videoContext.VideoProcessorSetStreamColorSpace(processor, 0, input);
        _videoContext.VideoProcessorSetOutputColorSpace(processor, output);
    }

    /// <summary>
    /// Reads the refresh rate of the monitor the window is on. Asked of the monitor rather
    /// than through the swap chain's output: that only exists when the window's screen is
    /// plugged into the GPU drawing it, and otherwise the rate read as 0 Hz.
    /// </summary>
    private void UpdateDisplayRefresh()
    {
        try
        {
            if (_hwnd == IntPtr.Zero) return;
            var monitor = MonitorFromWindow(_hwnd, MONITOR_DEFAULTTONEAREST);
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (!GetMonitorInfo(monitor, ref info)) return;

            var mode = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettings(info.szDevice, ENUM_CURRENT_SETTINGS, ref mode))
                DisplayRefreshHz = mode.dmDisplayFrequency;

            var device = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            for (uint i = 0; EnumDisplayDevices(null, i, ref device, 0); i++)
            {
                if (string.Equals(device.DeviceName, info.szDevice, StringComparison.OrdinalIgnoreCase))
                {
                    DisplayAdapterName = device.DeviceString.Trim();
                    break;
                }
                device.cb = Marshal.SizeOf<DISPLAY_DEVICE>();
            }
        }
        catch { /* a refresh rate we cannot read is only a missing status line */ }
    }

    private const int ENUM_CURRENT_SETTINGS = -1;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    /// <summary>
    /// Only dmDisplayFrequency is read, but every field has to be declared: the struct is
    /// passed to Win32 by layout, and dropping the unused members would shift that offset.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2;
        public uint dmPanningWidth, dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RawRect rcMonitor, rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DEVMODE devMode);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? device, uint index, ref DISPLAY_DEVICE info, uint flags);

    private static string? PrimaryDisplayAdapterName()
    {
        const uint PrimaryDevice = 4;   // DISPLAY_DEVICE_PRIMARY_DEVICE
        var device = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
        for (uint i = 0; EnumDisplayDevices(null, i, ref device, 0); i++)
        {
            if ((device.StateFlags & PrimaryDevice) != 0) return device.DeviceString.Trim();
            device.cb = Marshal.SizeOf<DISPLAY_DEVICE>();
        }
        return null;
    }

    private IDXGIAdapter1? FindAdapter(string? preferred)
    {
        if (string.IsNullOrWhiteSpace(preferred)) return null;
        using var factory1 = _factory.QueryInterface<IDXGIFactory1>();
        for (uint i = 0; factory1.EnumAdapters1(i, out var adapter).Success; i++)
        {
            if (adapter.Description1.Description.Trim().Equals(preferred, StringComparison.OrdinalIgnoreCase))
                return adapter;
            adapter.Dispose();
        }
        return null;
    }

    public void AttachWindow(IntPtr hwnd, int width, int height)
    {
        if (_hwnd == hwnd && _swapChain is not null) { Resize(width, height); return; }
        DisposeSwapChain();
        _hwnd = hwnd;
        _backBufferWidth = Math.Max(1, width);
        _backBufferHeight = Math.Max(1, height);

        var desc = new SwapChainDescription1
        {
            Width = (uint)_backBufferWidth,
            Height = (uint)_backBufferHeight,
            Format = Format.B8G8R8A8_UNorm,
            BufferCount = BufferCountForLatency,
            BufferUsage = Usage.RenderTargetOutput,
            SampleDescription = new SampleDescription(1, 0),
            Scaling = Vortice.DXGI.Scaling.Stretch,
            SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = Vortice.DXGI.AlphaMode.Ignore,
            Flags = SwapChainFlags,
        };

        ReleaseBackBufferView();
        _swapChain = _factory.CreateSwapChainForHwnd(_device, hwnd, desc);
        _factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAltEnter);

        // A waitable swap chain moves the vsync wait to *before* we fetch and draw a frame,
        // instead of blocking inside Present afterwards. Same tear-free output, but the frame
        // we hand to the display is one refresh fresher, and the capture thread is not stalled
        // holding a frame it has already drawn.
        UpdateDisplayRefresh();
        _swapChain2 = _swapChain.QueryInterfaceOrNull<IDXGISwapChain2>();
        if (_swapChain2 is not null)
        {
            _swapChain2.MaximumFrameLatency = 1;
            _frameLatencyWaitable = _swapChain2.FrameLatencyWaitableObject;
            DisplayWaitVersion++;
            _maxFrameLatency = _swapChain2.MaximumFrameLatency;
        }
    }

    public void Resize(int width, int height)
    {
        if (_swapChain is null) return;
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (width == _backBufferWidth && height == _backBufferHeight) return;

        ReleaseBackBufferView();
        _context.Flush();
        _swapChain.ResizeBuffers(BufferCountForLatency, (uint)width, (uint)height, Format.B8G8R8A8_UNorm, SwapChainFlags).CheckError();
        _backBufferWidth = width;
        _backBufferHeight = height;
        UpdateDisplayRefresh();
    }

    /// <summary>
    /// Blocks until the display is ready for another frame. Call this *before* fetching the
    /// frame to draw: that is what keeps the presented picture as fresh as possible, and it is
    /// the whole point of a waitable swap chain.
    /// </summary>
    public void WaitForDisplay()
    {
        if (_frameLatencyWaitable == IntPtr.Zero) return;
        // A timeout rather than INFINITE so a lost display cannot wedge the capture thread.
        WaitForSingleObject(_frameLatencyWaitable, 100);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    /// <summary>Changes whenever the swap chain's display wait is replaced (handle values get reused).</summary>
    public int DisplayWaitVersion { get; private set; }

    /// <summary>
    /// The display wait as a handle the caller owns, or null when the swap chain has none. Being
    /// a duplicate, it stays valid when the swap chain is rebuilt or the presenter disposed, so
    /// it can be waited on without holding the presenter lock (it then just stops signalling).
    /// </summary>
    public WaitHandle? DuplicateDisplayWait()
    {
        if (_frameLatencyWaitable == IntPtr.Zero) return null;
        IntPtr process = GetCurrentProcess();
        return DuplicateHandle(process, _frameLatencyWaitable, process, out var copy, 0, false, DuplicateSameAccess)
            ? new RipsawStudio.Capture.PreciseWait.KernelHandle(copy) : null;
    }

    private const uint DuplicateSameAccess = 2;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr source, IntPtr targetProcess,
                                               out IntPtr target, uint access, bool inherit, uint options);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private void UpdateQueueDepth()
    {
        try
        {
            if (_swapChain is null) return;
            // Statistics are unavailable for a moment after a mode change; that is not an error.
            if (_swapChain.GetFrameStatistics(out var stats).Failure) return;
            QueuedFrames = (int)unchecked(_swapChain.LastPresentCount - stats.PresentCount);
        }
        catch { /* diagnostics only - never let this disturb presentation */ }
    }

    /// <summary>Decodes one captured frame, draws it to the back buffer and presents it.</summary>
    public void Present(IMFSample sample, int frameWidth, int frameHeight)
    {
        if (_swapChain is null) return;
        var frame = EnsureFrame(ref _frame, frameWidth, frameHeight);
        if (!Decode(sample, frameWidth, frameHeight, frame)) return;
        Show(frame);
    }

    /// <summary>Draws an already-decoded frame to the back buffer and presents it.</summary>
    public void Show(VideoFrame frame)
    {
        if (_swapChain is null) return;
        var dest = ComputeDestRect(frame.Width, frame.Height);
        // At strength 0 the smoothing pass would only copy the scratch over: draw straight to the screen instead.
        bool smooth = _picture.ArtifactSmoothing > 0.0001f;
        _shaders.Display(frame.Srv, frame.Width, frame.Height, smooth ? GetScratchRtv() : GetBackBufferRtv(),
                         _backBufferWidth, _backBufferHeight, dest, Background, _picture);
        if (smooth) _deblock!.Run(GetBackBufferRtv(), _backBufferWidth, _backBufferHeight, _picture.ArtifactSmoothing);

        var presentFlags = (!VSync && _tearingSupported) ? PresentFlags.AllowTearing : PresentFlags.None;
        _swapChain.Present(VSync ? 1u : 0u, presentFlags);
        UpdateQueueDepth();
    }

    /// <summary>A frame-sized RGB texture, reallocated only when the size changes.</summary>
    public VideoFrame EnsureFrame(ref VideoFrame? frame, int width, int height, bool shared = false)
    {
        if (frame is not null && frame.Width == width && frame.Height == height &&
            frame.Format == (shared ? VideoFrame.SharedFormat : VideoFrame.PixelFormat)) return frame;
        frame?.Dispose();
        frame = new VideoFrame(_device, width, height, shared);
        return frame;
    }

    public VideoShaders Shaders => _shaders;

    /// <summary>
    /// An NV12 GPU sample of <paramref name="frame"/> for the encoder, like the card's own
    /// frames. Each call makes a fresh surface: the sink writer keeps samples for a while
    /// after WriteSample returns, and a fresh surface is never overwritten under it.
    /// shortcut: one 3 MB allocation per encoded frame; pool through MFCreateVideoSampleAllocatorEx if traces show it.
    /// </summary>
    public IMFSample CreateNv12Sample(VideoFrame frame, VideoShaders.Colour colour)
    {
        using var texture = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)frame.Width,
            Height = (uint)frame.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });
        // On an NV12 texture the view's format picks the plane: R8 the luma, R8G8 the chroma.
        using (var luma = _device.CreateRenderTargetView(texture, new RenderTargetViewDescription(RenderTargetViewDimension.Texture2D, Format.R8_UNorm)))
        using (var chroma = _device.CreateRenderTargetView(texture, new RenderTargetViewDescription(RenderTargetViewDimension.Texture2D, Format.R8G8_UNorm)))
            _shaders.EncodeNv12(frame.Srv, frame.Width, frame.Height, colour, luma, chroma);

        var iid = Mf.IID_ID3D11Texture2D;
        MfHelpers.Check(Mf.MFCreateDXGISurfaceBuffer(ref iid, texture.NativePointer, 0, false, out var buffer), "MFCreateDXGISurfaceBuffer");
        try
        {
            MfHelpers.Check(buffer.GetMaxLength(out uint length), "GetMaxLength");
            buffer.SetCurrentLength(length);
            MfHelpers.Check(Mf.MFCreateSample(out var sample), "MFCreateSample");
            sample.AddBuffer(buffer);
            return sample;
        }
        finally { MfHelpers.Release(buffer); }
    }

    /// <summary>
    /// Card frame to full-range RGB at native size, in <paramref name="target"/>. Returns false
    /// when the sample carried no usable picture.
    /// </summary>
    public bool Decode(IMFSample sample, int width, int height, VideoFrame target)
    {
        var (texture, subresource, owned) = ResolveTexture(sample, width, height);
        if (texture is null) return false;
        try
        {
            if (ReferenceEquals(texture, _uploadTexture))
            {
                // Software path: the upload texture is already RGB and shader-readable.
                _uploadSrv ??= _device.CreateShaderResourceView(_uploadTexture);
                var rgb = VideoShaders.Resolve(_picture, height, rgbSource: true, sourceTaggedFull: false);
                _shaders.Decode(VideoShaders.InputKind.Rgb, _uploadSrv, null, width, height, rgb, target.Rtv);
                return true;
            }

            var format = texture.Description.Format;
            var kind = format switch
            {
                Format.NV12 or Format.P010 => VideoShaders.InputKind.Nv12,
                Format.YUY2 => VideoShaders.InputKind.Yuy2,
                Format.B8G8R8A8_UNorm or Format.B8G8R8X8_UNorm or Format.R8G8B8A8_UNorm => VideoShaders.InputKind.Rgb,
                _ => (VideoShaders.InputKind?)null,
            };
            if (kind is null || !EnsureInputCopy(format, width, height))
            {
                DecodeWithVideoProcessor(texture, subresource, width, height, target);
                return true;
            }

            _context.CopySubresourceRegion(_inputCopy!, 0, 0, 0, 0, texture, subresource);
            var colour = VideoShaders.Resolve(_picture, height, rgbSource: kind == VideoShaders.InputKind.Rgb, sourceTaggedFull: false);
            _shaders.Decode(kind.Value, _inputPlane0!, _inputPlane1, width, height, colour, target.Rtv);
            return true;
        }
        finally
        {
            if (owned) texture.Dispose();
        }
    }

    /// <summary>
    /// Makes the shader-readable copy of the card's surfaces and its plane views. False when
    /// this GPU cannot read that format from a shader, which sends the frame to the fallback.
    /// </summary>
    private bool EnsureInputCopy(Format format, int width, int height)
    {
        if (_inputCopy is not null)
        {
            var d = _inputCopy.Description;
            if (d.Format == format && d.Width == (uint)width && d.Height == (uint)height) return true;
        }
        ReleaseInputCopy();
        try
        {
            _inputCopy = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource,
            });
            ShaderResourceViewDescription View(Format viewFormat) =>
                new(_inputCopy, ShaderResourceViewDimension.Texture2D, viewFormat);
            switch (format)
            {
                case Format.NV12:
                    _inputPlane0 = _device.CreateShaderResourceView(_inputCopy, View(Format.R8_UNorm));
                    _inputPlane1 = _device.CreateShaderResourceView(_inputCopy, View(Format.R8G8_UNorm));
                    break;
                case Format.P010:
                    _inputPlane0 = _device.CreateShaderResourceView(_inputCopy, View(Format.R16_UNorm));
                    _inputPlane1 = _device.CreateShaderResourceView(_inputCopy, View(Format.R16G16_UNorm));
                    break;
                case Format.YUY2:
                    _inputPlane0 = _device.CreateShaderResourceView(_inputCopy, View(Format.R8G8B8A8_UNorm));
                    break;
                default:
                    _inputPlane0 = _device.CreateShaderResourceView(_inputCopy);
                    break;
            }
            return true;
        }
        catch
        {
            ReleaseInputCopy();
            return false;
        }
    }

    private void ReleaseInputCopy()
    {
        _inputPlane0?.Dispose();
        _inputPlane1?.Dispose();
        _inputCopy?.Dispose();
        _inputPlane0 = _inputPlane1 = null;
        _inputCopy = null;
    }

    private void DecodeWithVideoProcessor(ID3D11Texture2D texture, uint subresource, int width, int height, VideoFrame target)
    {
        EnsureProcessor(width, height);
        // Made per call: this path is rare, and a cached view would outlive a resized frame.
        using var outputView = _videoDevice.CreateVideoProcessorOutputView(target.Texture, _vpEnum!,
                new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });
        _blitStreams[0] = new VideoProcessorStream { Enable = true, InputSurface = GetInputView(texture, subresource) };
        _videoContext.VideoProcessorBlt(_processor!, outputView, 0, 1, _blitStreams);
    }

    /// <summary>Renders the frame at native resolution into a CPU-readable BGRA buffer.</summary>
    public (byte[] Pixels, int Stride) ReadFrameBgra(IMFSample sample, int frameWidth, int frameHeight)
    {
        VideoFrame? target = null;
        try
        {
            var frame = EnsureFrame(ref target, frameWidth, frameHeight);
            if (!Decode(sample, frameWidth, frameHeight, frame))
                throw new InvalidOperationException("Frame carried no usable surface.");
            return ReadBack(frame);
        }
        finally { target?.Dispose(); }
    }

    /// <summary>Copies a decoded frame back to system memory, as tightly packed BGRA rows.</summary>
    public (byte[] Pixels, int Stride) ReadBack(VideoFrame frame)
    {
        using var staging = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)frame.Width,
            Height = (uint)frame.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = frame.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
        });
        _context.CopyResource(staging, frame.Texture);

        var map = _context.Map(staging, 0, Vortice.Direct3D11.MapMode.Read);
        try
        {
            int stride = frame.Width * 4;
            var pixels = new byte[stride * frame.Height];
            for (int y = 0; y < frame.Height; y++)
                Marshal.Copy(map.DataPointer + y * (int)map.RowPitch, pixels, y * stride, stride);
            if (frame.Format == VideoFrame.SharedFormat)
                for (int i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
            return (pixels, stride);
        }
        finally { _context.Unmap(staging, 0); }
    }

    private RawRect ComputeDestRect(int frameWidth, int frameHeight)
    {
        int bw = _backBufferWidth, bh = _backBufferHeight;
        if (Scaling == ScalingMode.Stretch) return new RawRect(0, 0, bw, bh);

        // The picture is laid out at the display aspect, which is the source's own unless
        // the user has forced one because the card reports it wrongly.
        double displayAspect = Aspect switch
        {
            AspectMode.Wide16x9 => 16.0 / 9.0,
            AspectMode.Standard4x3 => 4.0 / 3.0,
            AspectMode.Wide16x10 => 16.0 / 10.0,
            _ => (double)frameWidth / frameHeight,
        };

        int targetW, targetH;
        if (Scaling == ScalingMode.OneToOne)
        {
            targetH = Math.Min(frameHeight, bh);
            targetW = (int)Math.Round(targetH * displayAspect);
            if (targetW > bw)
            {
                targetW = bw;
                targetH = (int)Math.Round(targetW / displayAspect);
            }
        }
        else
        {
            double scale = Math.Min(bw / displayAspect, (double)bh) / frameHeight;
            targetH = Math.Max(1, (int)Math.Round(frameHeight * scale));
            targetW = Math.Max(1, (int)Math.Round(targetH * displayAspect));
        }

        int x = (bw - targetW) / 2, y = (bh - targetH) / 2;
        return new RawRect(x, y, x + targetW, y + targetH);
    }

    private void EnsureProcessor(int width, int height)
    {
        if (_processor is not null && _vpInputWidth == width && _vpInputHeight == height) return;
        _processor?.Dispose();
        _vpEnum?.Dispose();
        ClearInputViews();

        var content = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = (uint)width,
            InputHeight = (uint)height,
            OutputWidth = (uint)width,
            OutputHeight = (uint)height,
            Usage = VideoUsage.PlaybackNormal,
        };
        _vpEnum = _videoDevice.CreateVideoProcessorEnumerator(content);
        _processor = _videoDevice.CreateVideoProcessor(_vpEnum, 0);
        _vpInputWidth = width;
        _vpInputHeight = height;

        // Skip driver "enhancements"; they cost latency and change the picture.
        _videoContext.VideoProcessorSetStreamAutoProcessingMode(_processor, 0, false);
        _videoContext.VideoProcessorSetStreamOutputRate(_processor, 0, VideoProcessorOutputRate.Normal, false, null);
        _videoContext.VideoProcessorSetStreamFrameFormat(_processor, 0, VideoFrameFormat.Progressive);
        var full = new RawRect(0, 0, width, height);
        _videoContext.VideoProcessorSetStreamSourceRect(_processor, 0, true, full);
        _videoContext.VideoProcessorSetStreamDestRect(_processor, 0, true, full);
        _videoContext.VideoProcessorSetOutputTargetRect(_processor, true, full);
        ApplyColorSpace(_processor);
    }

    private ID3D11VideoProcessorInputView GetInputView(ID3D11Texture2D texture, uint subresource)
    {
        var key = (texture.NativePointer, subresource);
        if (_inputViews.TryGetValue(key, out var cached)) return cached;

        var view = _videoDevice.CreateVideoProcessorInputView(texture, _vpEnum!, new VideoProcessorInputViewDescription
        {
            FourCC = 0,
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = subresource },
        });
        // MF recycles a small pool of surfaces, so this cache stays tiny in practice.
        if (_inputViews.Count > 64) ClearInputViews();
        _inputViews[key] = view;
        return view;
    }

    /// <summary>
    /// The display pass draws into <see cref="DeblockPass"/>'s scratch texture, and the
    /// deblock shader reads that and writes the real back buffer as a second, cheap pass.
    /// Both are the size of the window, so both are rebuilt together on resize.
    /// </summary>
    private ID3D11RenderTargetView GetScratchRtv()
    {
        if (_scratchRtv is not null) return _scratchRtv;
        var scratchTexture = _deblock!.GetSourceTarget(_backBufferWidth, _backBufferHeight);
        _scratchRtv = _device.CreateRenderTargetView(scratchTexture);
        return _scratchRtv;
    }

    private ID3D11RenderTargetView GetBackBufferRtv()
    {
        if (_backBufferRtv is not null) return _backBufferRtv;
        _backBuffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
        _backBufferRtv = _device.CreateRenderTargetView(_backBuffer);
        return _backBufferRtv;
    }

    private void ReleaseBackBufferView()
    {
        _scratchRtv?.Dispose();
        _scratchRtv = null;
        _backBufferRtv?.Dispose();
        _backBufferRtv = null;
        _backBuffer?.Dispose();
        _backBuffer = null;
    }

    /// <summary>
    /// Drops the cached views onto the capture card's surfaces. Each view holds its surface
    /// alive, so after the preview stops they would keep a whole pool of frames in video
    /// memory until the cache next filled up.
    /// </summary>
    public void ReleaseSurfaces() => ClearInputViews();

    private void ClearInputViews()
    {
        foreach (var v in _inputViews.Values) v.Dispose();
        _inputViews.Clear();
    }

    /// <summary>
    /// Gets a D3D texture for the sample. GPU samples are used directly; system-memory
    /// samples (RGB32, when the D3D path is unavailable) are uploaded once per frame.
    /// </summary>
    private (ID3D11Texture2D? Texture, uint Subresource, bool Owned) ResolveTexture(IMFSample sample, int width, int height)
    {
        if (sample.GetBufferByIndex(0, out var buffer) < 0 || buffer is null) return (null, 0, false);
        try
        {
            if (buffer is IMFDXGIBuffer dxgi)
            {
                var iid = Mf.IID_ID3D11Texture2D;
                if (dxgi.GetResource(ref iid, out IntPtr pTexture) >= 0 && pTexture != IntPtr.Zero)
                {
                    dxgi.GetSubresourceIndex(out uint index);
                    return (new ID3D11Texture2D(pTexture), index, true);
                }
            }
            return (UploadSoftwareFrame(buffer, width, height), 0, false);
        }
        finally { MfHelpers.Release(buffer); }
    }

    private ID3D11Texture2D? UploadSoftwareFrame(IMFMediaBuffer buffer, int width, int height)
    {
        EnsureUploadTextures(width, height);

        IntPtr scan0;
        int pitch;
        IMF2DBuffer? locked2D = null;
        if (buffer is IMF2DBuffer buffer2D && buffer2D.Lock2D(out scan0, out pitch) >= 0)
        {
            locked2D = buffer2D;
        }
        else
        {
            if (buffer.Lock(out scan0, out _, out _) < 0) return null;
            pitch = SoftwareStrideHint != 0 ? SoftwareStrideHint : width * 4;
            if (pitch < 0)
            {
                // Bottom-up: the buffer starts at the last display row.
                scan0 += -pitch * (height - 1);
            }
        }

        try
        {
            var map = _context.Map(_uploadStaging!, 0, Vortice.Direct3D11.MapMode.Write, Vortice.Direct3D11.MapFlags.None);
            try
            {
                int rowBytes = width * 4;
                for (int y = 0; y < height; y++)
                {
                    unsafe
                    {
                        Buffer.MemoryCopy((void*)(scan0 + y * pitch),
                                          (void*)(map.DataPointer + y * (int)map.RowPitch),
                                          rowBytes, rowBytes);
                    }
                }
            }
            finally { _context.Unmap(_uploadStaging!, 0); }
        }
        finally
        {
            if (locked2D is not null) locked2D.Unlock2D();
            else buffer.Unlock();
        }

        _context.CopyResource(_uploadTexture!, _uploadStaging!);
        return _uploadTexture;
    }

    private void EnsureUploadTextures(int width, int height)
    {
        if (_uploadTexture is not null && _uploadWidth == width && _uploadHeight == height) return;
        _uploadSrv?.Dispose();
        _uploadSrv = null;
        _uploadTexture?.Dispose();
        _uploadStaging?.Dispose();
        ClearInputViews();

        var common = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
        };
        _uploadStaging = _device.CreateTexture2D(common with
        {
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Write,
        });
        _uploadTexture = _device.CreateTexture2D(common with
        {
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
        });
        _uploadWidth = width;
        _uploadHeight = height;
    }

    private void DisposeSwapChain()
    {
        ReleaseBackBufferView();
        // GetFrameLatencyWaitableObject hands out a handle the caller must close itself;
        // the swap chain does not take it with it.
        if (_frameLatencyWaitable != IntPtr.Zero) CloseHandle(_frameLatencyWaitable);
        _frameLatencyWaitable = IntPtr.Zero;
        _swapChain2?.Dispose();
        _swapChain2 = null;
        if (_swapChain is null) return;
        _context.ClearState();
        _context.Flush();
        _swapChain.Dispose();
        _swapChain = null;
    }

    public void Dispose()
    {
        ClearInputViews();
        ReleaseInputCopy();
        _frame?.Dispose();
        _deblock?.Dispose();
        _shaders.Dispose();
        _processor?.Dispose();
        _vpEnum?.Dispose();
        _uploadSrv?.Dispose();
        _uploadTexture?.Dispose();
        _uploadStaging?.Dispose();
        ReleaseBackBufferView();
        DisposeSwapChain();
        MfHelpers.Release(DeviceManager);
        MfHelpers.Release(_deviceRcw);
        _videoContext.Dispose();
        _videoDevice.Dispose();
        _factory.Dispose();
        _context.Dispose();
        _device.Dispose();
    }
}
