using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace RipsawStudio.Render.FrameGen;

/// <summary>
/// NVIDIA Video Frame Generation, through the Video Effects SDK's C API (NVVideoEffects.dll)
/// and NVIDIA's own runtime (<see cref="VfgRuntime"/>). RTX 40 and 50 only, 2X to 8X.
///
/// The frames stay on the GPU. CUDA cannot open the pipeline's NT-shared textures, so the pair
/// is copied into two plain textures CUDA has registered, carried into the effect's RGBA
/// buffers, and each generated frame comes back the same way. Mapping and unmapping order the
/// CUDA work between the preview's Direct3D 11 copies; a Direct3D 11 fence after the last copy
/// says when the pair is done.
/// </summary>
internal sealed unsafe class VfgGenerator : IFrameGenerator
{
    // nvCVImage.h
    private const int PixelRgba = 6, ComponentU8 = 1, Chunky = 0, MemoryCuda = 1;
    // A C NvCVImage is 64 bytes on x64; room to spare costs nothing.
    private const int ImageBytes = 128;

    public string Name => "NVIDIA VFG";

    private readonly delegate* unmanaged<byte*, IntPtr*, int> _createEffect;
    private readonly delegate* unmanaged<IntPtr, void> _destroyEffect;
    private readonly delegate* unmanaged<IntPtr, byte*, uint, int> _setU32;
    private readonly delegate* unmanaged<IntPtr, byte*, IntPtr, int> _setImage;
    private readonly delegate* unmanaged<IntPtr, byte*, IntPtr, int> _setStream;
    private readonly delegate* unmanaged<IntPtr, int> _load;
    private readonly delegate* unmanaged<IntPtr, int, int> _run;
    private readonly delegate* unmanaged<IntPtr*, int> _streamCreate;
    private readonly delegate* unmanaged<IntPtr, void> _streamDestroy;
    private readonly delegate* unmanaged<uint, uint, int, int, uint, uint, uint, IntPtr*, int> _imageCreate;
    private readonly delegate* unmanaged<IntPtr, void> _imageDestroy;
    private readonly delegate* unmanaged<IntPtr, void> _imageDealloc;
    private readonly delegate* unmanaged<IntPtr, IntPtr, int> _initFromD3D11;
    private readonly delegate* unmanaged<IntPtr, IntPtr, int> _map;
    private readonly delegate* unmanaged<IntPtr, IntPtr, int> _unmap;
    private readonly delegate* unmanaged<IntPtr, IntPtr, float, IntPtr, IntPtr, int> _transfer;
    private readonly delegate* unmanaged<IntPtr, int> _streamSynchronize;

    private readonly int _width, _height, _multiplier;
    private readonly ID3D11DeviceContext4 _context;
    private readonly ID3D11Fence _fence;
    private ulong _ticket;
    private readonly IntPtr _stream;
    // Mixed qualities run two effects: the first for the frames nearest the middle.
    private IntPtr _effect;
    // The effect's own buffers (CUDA memory), and the plain textures CUDA has registered.
    private IntPtr _previous, _current, _output;
    private readonly List<(ID3D11Texture2D Texture, IntPtr Image)> _textures = new();

    // Only its Direct3D 11 side is used. Released with the generator once it is built; a
    // constructor that fails leaves it to the caller, which falls back to another method.
    private D3D12Bridge? _bridge;

    public VfgGenerator(D3D12Bridge bridge, int width, int height, int multiplier)
    {
        if (multiplier is < 2 or > 8) throw new ArgumentOutOfRangeException(nameof(multiplier), "VFG offers 2X to 8X.");
        string folder = VfgRuntime.Folder ?? throw new InvalidOperationException("NVIDIA's Video Effects runtime is not installed.");
        _width = width;
        _height = height;
        _multiplier = multiplier;
        _context = bridge.Context11;
        _fence = bridge.Device11.CreateFence<ID3D11Fence>(0, Vortice.Direct3D11.FenceFlags.None);

        // The effects core finds its feature DLL among the modules already loaded.
        var modules = VfgRuntime.Files.Select(f => NativeLibrary.Load(Path.Combine(folder, f))).ToArray();
        IntPtr cudart = modules[0], image = modules[1], fx = modules[2];
        _createEffect = (delegate* unmanaged<byte*, IntPtr*, int>)NativeLibrary.GetExport(fx, "NvVFX_CreateEffect");
        _destroyEffect = (delegate* unmanaged<IntPtr, void>)NativeLibrary.GetExport(fx, "NvVFX_DestroyEffect");
        _setU32 = (delegate* unmanaged<IntPtr, byte*, uint, int>)NativeLibrary.GetExport(fx, "NvVFX_SetU32");
        _setImage = (delegate* unmanaged<IntPtr, byte*, IntPtr, int>)NativeLibrary.GetExport(fx, "NvVFX_SetImage");
        _setStream = (delegate* unmanaged<IntPtr, byte*, IntPtr, int>)NativeLibrary.GetExport(fx, "NvVFX_SetCudaStream");
        _load = (delegate* unmanaged<IntPtr, int>)NativeLibrary.GetExport(fx, "NvVFX_Load");
        _run = (delegate* unmanaged<IntPtr, int, int>)NativeLibrary.GetExport(fx, "NvVFX_Run");
        _streamCreate = (delegate* unmanaged<IntPtr*, int>)NativeLibrary.GetExport(fx, "NvVFX_CudaStreamCreate");
        _streamDestroy = (delegate* unmanaged<IntPtr, void>)NativeLibrary.GetExport(fx, "NvVFX_CudaStreamDestroy");
        _imageCreate = (delegate* unmanaged<uint, uint, int, int, uint, uint, uint, IntPtr*, int>)NativeLibrary.GetExport(image, "NvCVImage_Create");
        _imageDestroy = (delegate* unmanaged<IntPtr, void>)NativeLibrary.GetExport(image, "NvCVImage_Destroy");
        _imageDealloc = (delegate* unmanaged<IntPtr, void>)NativeLibrary.GetExport(image, "NvCVImage_Dealloc");
        _initFromD3D11 = (delegate* unmanaged<IntPtr, IntPtr, int>)NativeLibrary.GetExport(image, "NvCVImage_InitFromD3D11Texture");
        _map = (delegate* unmanaged<IntPtr, IntPtr, int>)NativeLibrary.GetExport(image, "NvCVImage_MapResource");
        _unmap = (delegate* unmanaged<IntPtr, IntPtr, int>)NativeLibrary.GetExport(image, "NvCVImage_UnmapResource");
        _transfer = (delegate* unmanaged<IntPtr, IntPtr, float, IntPtr, IntPtr, int>)NativeLibrary.GetExport(image, "NvCVImage_Transfer");
        _streamSynchronize = (delegate* unmanaged<IntPtr, int>)NativeLibrary.GetExport(cudart, "cudaStreamSynchronize");

        try
        {
            IntPtr stream;
            Check(_streamCreate(&stream), "creating the CUDA stream");
            _stream = stream;
            _previous = Buffer();
            _current = Buffer();
            _output = Buffer();
            // Two inputs, then one per generated frame.
            for (int i = 0; i < multiplier + 1; i++) _textures.Add(Plain(bridge.Device11));
            _effect = CreateEffect(2);   // high quality (0 low, 1 medium)
        }
        catch
        {
            Dispose();
            throw;
        }
        _bridge = bridge;
    }

    private IntPtr Buffer()
    {
        IntPtr image;
        Check(_imageCreate((uint)_width, (uint)_height, PixelRgba, ComponentU8, Chunky, MemoryCuda, 0, &image), "allocating frames");
        return image;
    }

    private (ID3D11Texture2D, IntPtr) Plain(ID3D11Device device)
    {
        var texture = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = VideoFrame.SharedFormat,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
        });
        var image = (IntPtr)NativeMemory.AllocZeroed(ImageBytes);
        int status = _initFromD3D11(image, texture.NativePointer);
        if (status != 0)
        {
            NativeMemory.Free((void*)image);
            texture.Dispose();
            Check(status, "opening a frame in CUDA");
        }
        return (texture, image);
    }

    private IntPtr CreateEffect(uint mode)
    {
        IntPtr effect;
        Check(_createEffect(Utf8("VideoFrameGeneration"), &effect), "creating the effect");
        try
        {
            Check(_setU32(effect, Utf8("InputWidth"), (uint)_width), "InputWidth");
            Check(_setU32(effect, Utf8("InputHeight"), (uint)_height), "InputHeight");
            Check(_setU32(effect, Utf8("Mode"), mode), "Mode");
            // Scene cuts show the new picture as is instead of morphing into it.
            Check(_setU32(effect, Utf8("AutomaticShotChangeDetectionEnabled"), 1), "shot change detection");
            Check(_setStream(effect, Utf8("CudaStream"), _stream), "CudaStream");
            Check(_load(effect), "loading the model");
            Check(_setImage(effect, Utf8("SrcImage0"), _previous), "SrcImage0");
            Check(_setImage(effect, Utf8("SrcImage1"), _current), "SrcImage1");
            Check(_setImage(effect, Utf8("DstImage0"), _output), "DstImage0");
            return effect;
        }
        catch
        {
            _destroyEffect(effect);
            throw;
        }
    }

    // Parameter names are static C strings; allocated once for the process.
    private static readonly Dictionary<string, IntPtr> _names = new();
    private static byte* Utf8(string s)
    {
        lock (_names)
        {
            if (!_names.TryGetValue(s, out var p)) _names[s] = p = Marshal.StringToCoTaskMemUTF8(s);
            return (byte*)p;
        }
    }

    private static void Check(int status, string what)
    {
        if (status != 0) throw new InvalidOperationException($"NVIDIA VFG failed while {what} (error {status}).");
    }

    public ulong Generate(VideoFrame previous, VideoFrame current, IReadOnlyList<VideoFrame> outputs)
    {
        if (outputs.Count != _multiplier - 1) return 0;
        _context.CopyResource(_textures[0].Texture, previous.Texture);
        _context.CopyResource(_textures[1].Texture, current.Texture);
        int mapped = 0;
        bool ok = false;
        try
        {
            for (; mapped < _textures.Count; mapped++) Check(_map(_textures[mapped].Image, _stream), "mapping a frame");
            Check(_transfer(_textures[0].Image, _previous, 1, _stream, IntPtr.Zero), "copying the previous frame");
            Check(_transfer(_textures[1].Image, _current, 1, _stream, IntPtr.Zero), "copying the current frame");
            for (int k = 1; k < _multiplier; k++)
            {
                // Writing the multiplier resets the index, so it goes first, every time.
                Check(_setU32(_effect, Utf8("FrameMultiplier"), (uint)_multiplier), "FrameMultiplier");
                Check(_setU32(_effect, Utf8("FrameIndex"), (uint)k), "FrameIndex");
                Check(_run(_effect, 1), "generating");
                Check(_transfer(_output, _textures[k + 1].Image, 1, _stream, IntPtr.Zero), "copying a generated frame");
            }
            ok = true;
        }
        catch { }
        finally
        {
            while (mapped > 0) _unmap(_textures[--mapped].Image, _stream);
        }
        if (!ok) return 0;

        for (int k = 0; k < outputs.Count; k++) _context.CopyResource(outputs[k].Texture, _textures[k + 2].Texture);
        _context.Signal(_fence, ++_ticket);
        _context.Flush();
        return _ticket;
    }

    public bool IsDone(ulong ticket) => _fence.CompletedValue >= ticket;

    // The copies out ran on the preview's own context: its later work already comes after them.
    public void BeforeRead(ulong ticket) { }

    public void SignalWhenDone(ulong ticket, EventWaitHandle done) =>
        _fence.SetEventOnCompletion(ticket, done.SafeWaitHandle.DangerousGetHandle());

    public void Dispose()
    {
        if (_ticket > 0 && _fence.CompletedValue < _ticket)
        {
            using var drained = new ManualResetEvent(false);
            _fence.SetEventOnCompletion(_ticket, drained.SafeWaitHandle.DangerousGetHandle());
            drained.WaitOne(2000);
        }
        if (_stream != IntPtr.Zero) _streamSynchronize(_stream);
        if (_effect != IntPtr.Zero) _destroyEffect(_effect);
        foreach (var (texture, image) in _textures)
        {
            _imageDealloc(image);
            NativeMemory.Free((void*)image);
            texture.Dispose();
        }
        _textures.Clear();
        foreach (var image in new[] { _previous, _current, _output }) if (image != IntPtr.Zero) _imageDestroy(image);
        _previous = _current = _output = IntPtr.Zero;
        if (_stream != IntPtr.Zero) _streamDestroy(_stream);
        _fence.Dispose();
        _bridge?.Dispose();
    }
}
