using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace RipsawStudio.Render.FrameGen;

/// <summary>
/// AMD FidelityFX FSR 3.1 frame generation (FidelityFX SDK 1.1.4, MIT, AMD's signed
/// amd_fidelityfx_dx12.dll), driven without its swap chain: each pair is one command list on
/// the bridge's Direct3D 12 queue that writes the in-between frame into a shared texture, like
/// RSFG. Works on any DirectX 12 card, 2X only.
///
/// FSR is built for games, which hand it per-pixel motion and depth. A capture card has
/// neither: the motion comes from Ripsaw's own estimate between the two frames
/// (<see cref="MotionEstimator"/>), the depth is flat. FSR's optical flow pass fills in where
/// the estimate is wrong, as it prefers whichever of the two matches the pictures better.
/// </summary>
internal sealed unsafe class FsrGenerator : IFrameGenerator
{
    public const string Library = "amd_fidelityfx_dx12.dll";

    public string Name => "FSR 3.1";

    private readonly D3D12Bridge _bridge;
    private readonly int _width, _height;
    private readonly IntPtr _module;
    private readonly delegate* unmanaged<IntPtr*, Header*, void*, uint> _createContext;
    private readonly delegate* unmanaged<IntPtr*, void*, uint> _destroyContext;
    private readonly delegate* unmanaged<IntPtr*, Header*, uint> _configure;
    private readonly delegate* unmanaged<IntPtr*, Header*, uint> _dispatch;
    private IntPtr _context;

    private readonly ID3D12Resource _depth;
    private readonly MotionEstimator _motion;
    private readonly ID3D12CommandAllocator[] _allocators = new ID3D12CommandAllocator[4];
    private readonly ulong[] _allocatorTicket = new ulong[4];
    private readonly ID3D12GraphicsCommandList _list;
    private int _allocatorIndex;
    private readonly Dictionary<IntPtr, ID3D12Resource> _opened = new();
    private ulong _frameId;
    private IntPtr _lastCurrent;

    public FsrGenerator(D3D12Bridge bridge, string runtimeFolder, int width, int height, int multiplier)
    {
        if (multiplier != 2) throw new ArgumentOutOfRangeException(nameof(multiplier), "FSR 3.1 offers 2X only.");
        // The C layouts of the FidelityFX headers, as MSVC lays them out on x64.
        if (sizeof(Resource) != 48 || sizeof(CreateFrameGeneration) != 40 || sizeof(ConfigureFrameGeneration) != 144
            || sizeof(DispatchPrepare) != 184 || sizeof(DispatchFrameGeneration) != 312)
            throw new InvalidOperationException("FidelityFX structure layout mismatch.");
        _bridge = bridge;
        _width = width;
        _height = height;

        _module = NativeLibrary.Load(Path.Combine(runtimeFolder, Library));
        _createContext = (delegate* unmanaged<IntPtr*, Header*, void*, uint>)NativeLibrary.GetExport(_module, "ffxCreateContext");
        _destroyContext = (delegate* unmanaged<IntPtr*, void*, uint>)NativeLibrary.GetExport(_module, "ffxDestroyContext");
        _configure = (delegate* unmanaged<IntPtr*, Header*, uint>)NativeLibrary.GetExport(_module, "ffxConfigure");
        _dispatch = (delegate* unmanaged<IntPtr*, Header*, uint>)NativeLibrary.GetExport(_module, "ffxDispatch");

        var device = bridge.Device;
        var backend = new CreateBackendDx12 { Header = { Type = TypeBackendDx12 }, Device = (void*)device.NativePointer };
        var create = new CreateFrameGeneration
        {
            Header = { Type = TypeCreateFrameGeneration, Next = &backend.Header },
            // Motion is given at display size: there is no separate render size here.
            Flags = 1u << 1,
            DisplaySize = new Dim { Width = (uint)width, Height = (uint)height },
            MaxRenderSize = new Dim { Width = (uint)width, Height = (uint)height },
            BackBufferFormat = SurfaceR8G8B8A8Unorm,
        };
        IntPtr context;
        Check(_createContext(&context, &create.Header, null), "ffxCreateContext");
        _context = context;

        // Zero-filled (committed resources start cleared): every pixel at one depth.
        _depth = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(Format.R32_Float, (uint)width, (uint)height, 1, 1), ResourceStates.Common);
        _motion = new MotionEstimator(bridge, width, height);

        for (int i = 0; i < _allocators.Length; i++)
            _allocators[i] = device.CreateCommandAllocator(CommandListType.Direct);
        _list = device.CreateCommandList<ID3D12GraphicsCommandList>(0, CommandListType.Direct, _allocators[0]);
        _list.Close();
    }

    public bool IsDone(ulong ticket) => _bridge.IsDone(ticket);
    public void BeforeRead(ulong ticket) => _bridge.ContextWaitFor(ticket);
    public void SignalWhenDone(ulong ticket, EventWaitHandle done) => _bridge.SignalWhenDone(ticket, done);

    private ID3D12Resource Open(VideoFrame frame)
    {
        if (_opened.TryGetValue(frame.Texture.NativePointer, out var known)) return known;
        var resource = _bridge.Open(frame.Texture);
        _opened[frame.Texture.NativePointer] = resource;
        return resource;
    }

    public ulong Generate(VideoFrame previous, VideoFrame current, IReadOnlyList<VideoFrame> outputs)
    {
        if (outputs.Count != 1 || current.Width != _width || current.Height != _height) return 0;
        var cur = Open(current);
        var output = Open(outputs[0]);
        // FSR keeps the previous picture itself: when the pair does not follow on from the last
        // one (a pair skipped, a still stretch), its history is the wrong frame and is reset.
        bool reset = previous.Texture.NativePointer != _lastCurrent;
        _lastCurrent = current.Texture.NativePointer;
        _frameId++;

        _bridge.QueueWaitsFor11();

        _allocatorIndex = (_allocatorIndex + 1) % _allocators.Length;
        ulong pending = _allocatorTicket[_allocatorIndex];
        if (pending != 0 && !_bridge.IsDone(pending))
        {
            using var done = new ManualResetEvent(false);
            _bridge.SignalWhenDone(pending, done);
            done.WaitOne(1000);
        }
        _allocators[_allocatorIndex].Reset();
        _list.Reset(_allocators[_allocatorIndex]);
        _motion.Record(_list, Open(previous), cur);
        _list.ResourceBarrierTransition(cur, ResourceStates.Common, ResourceStates.NonPixelShaderResource);
        _list.ResourceBarrierTransition(output, ResourceStates.Common, ResourceStates.UnorderedAccess);

        var rect = new Rect { Width = _width, Height = _height };
        var configure = new ConfigureFrameGeneration
        {
            Header = { Type = TypeConfigureFrameGeneration },
            FrameGenerationEnabled = 1,
            Flags = FlagNoSwapChainContextNotify,
            GenerationRect = rect,
            FrameId = _frameId,
        };
        IntPtr context = _context;
        uint code = _configure(&context, &configure.Header);

        var prepare = new DispatchPrepare
        {
            Header = { Type = TypeDispatchPrepare },
            FrameId = _frameId,
            Flags = FlagNoSwapChainContextNotify,
            CommandList = (void*)_list.NativePointer,
            RenderSize = new Dim { Width = (uint)_width, Height = (uint)_height },
            MotionVectorScale = new Float2 { X = 1, Y = 1 },
            FrameTimeDelta = 16.7f,
            CameraNear = 0.1f,
            CameraFar = 100f,
            CameraFovAngleVertical = 1f,
            ViewSpaceToMetersFactor = 1f,
            Depth = Texture(_depth, SurfaceR32Float, StateCommon, 0),
            MotionVectors = Texture(_motion.Motion, SurfaceR16G16Float, StateCommon, 0),
        };
        if (code == 0) code = _dispatch(&context, &prepare.Header);

        var generate = new DispatchFrameGeneration
        {
            Header = { Type = TypeDispatchFrameGeneration },
            CommandList = (void*)_list.NativePointer,
            PresentColor = Texture(cur, SurfaceR8G8B8A8Unorm, StateComputeRead, 0),
            Output0 = Texture(output, SurfaceR8G8B8A8Unorm, StateUnorderedAccess, UsageUav),
            NumGeneratedFrames = 1,
            Reset = (byte)(reset ? 1 : 0),
            BackbufferTransferFunction = 0,   // sRGB
            GenerationRect = rect,
            FrameId = _frameId,
        };
        if (code == 0) code = _dispatch(&context, &generate.Header);

        _list.ResourceBarrierTransition(cur, ResourceStates.NonPixelShaderResource, ResourceStates.Common);
        _list.ResourceBarrierTransition(output, ResourceStates.UnorderedAccess, ResourceStates.Common);
        _list.Close();
        if (code != 0) return 0;   // nothing recorded worth running; the pair shows real frames only
        _bridge.Queue.ExecuteCommandList(_list);
        ulong ticket = _bridge.Signal12();
        _allocatorTicket[_allocatorIndex] = ticket;
        return ticket;
    }

    private static Resource Texture(ID3D12Resource resource, uint format, uint state, uint usage)
    {
        var desc = resource.Description;
        return new Resource
        {
            Pointer = (void*)resource.NativePointer,
            Description = new ResourceDescriptionFfx
            {
                Type = ResourceTypeTexture2D,
                Format = format,
                Width = (uint)desc.Width,
                Height = desc.Height,
                Depth = 1,
                MipCount = 1,
                Usage = usage,
            },
            State = state,
        };
    }

    private static void Check(uint code, string call)
    {
        if (code != 0) throw new InvalidOperationException($"{call} failed with FidelityFX code {code}.");
    }

    public void Dispose()
    {
        try { _bridge.Drain(); } catch { }
        if (_context != IntPtr.Zero)
        {
            IntPtr context = _context;
            _destroyContext(&context, null);
            _context = IntPtr.Zero;
        }
        foreach (var resource in _opened.Values) resource.Dispose();
        _list.Dispose();
        foreach (var a in _allocators) a.Dispose();
        _motion.Dispose();
        _depth.Dispose();
        _bridge.Dispose();   // the generator owns its bridge
        // The module stays loaded: unloading a D3D12 effect library while the driver may still
        // hold its shaders is not worth the few megabytes.
    }

    // The FidelityFX API (ffx_api.h, ffx_api_types.h, ffx_framegeneration.h, dx12/ffx_api_dx12.h).
    private const ulong TypeBackendDx12 = 0x2, TypeCreateFrameGeneration = 0x20001,
        TypeConfigureFrameGeneration = 0x20002, TypeDispatchFrameGeneration = 0x20003, TypeDispatchPrepare = 0x20004;
    private const uint SurfaceR8G8B8A8Unorm = 10, SurfaceR16G16Float = 18, SurfaceR32Float = 28;
    private const uint ResourceTypeTexture2D = 2, UsageUav = 1 << 1;
    private const uint StateCommon = 1 << 0, StateUnorderedAccess = 1 << 1, StateComputeRead = 1 << 2;
    private const uint FlagNoSwapChainContextNotify = 1 << 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct Header { public ulong Type; public Header* Next; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Dim { public uint Width, Height; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Float2 { public float X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Width, Height; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ResourceDescriptionFfx { public uint Type, Format, Width, Height, Depth, MipCount, Flags, Usage; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Resource { public void* Pointer; public ResourceDescriptionFfx Description; public uint State; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CreateBackendDx12 { public Header Header; public void* Device; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CreateFrameGeneration
    {
        public Header Header;
        public uint Flags;
        public Dim DisplaySize, MaxRenderSize;
        public uint BackBufferFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ConfigureFrameGeneration
    {
        public Header Header;
        public void* SwapChain, PresentCallback, PresentCallbackContext, FrameGenerationCallback, FrameGenerationCallbackContext;
        public byte FrameGenerationEnabled, AllowAsyncWorkloads;
        public Resource HudLessColor;
        public uint Flags;
        public byte OnlyPresentGenerated;
        public Rect GenerationRect;
        public ulong FrameId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatchPrepare
    {
        public Header Header;
        public ulong FrameId;
        public uint Flags;
        public void* CommandList;
        public Dim RenderSize;
        public Float2 JitterOffset, MotionVectorScale;
        public float FrameTimeDelta;
        public byte UnusedReset;
        public float CameraNear, CameraFar, CameraFovAngleVertical, ViewSpaceToMetersFactor;
        public Resource Depth, MotionVectors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatchFrameGeneration
    {
        public Header Header;
        public void* CommandList;
        public Resource PresentColor;
        public Resource Output0, Output1, Output2, Output3;
        public uint NumGeneratedFrames;
        public byte Reset;
        public uint BackbufferTransferFunction;
        public float MinLuminance, MaxLuminance;
        public Rect GenerationRect;
        public ulong FrameId;
    }
}
