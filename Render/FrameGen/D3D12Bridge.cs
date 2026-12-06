using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace RipsawStudio.Render.FrameGen;

/// <summary>
/// A Direct3D 12 device on the same GPU as the preview's Direct3D 11 device, with shared
/// fences between the two. Frame generators that only exist for Direct3D 12 (RSFG, FSR)
/// work on the preview's own textures through it, with no copy through system memory and no
/// CPU wait: each side waits for the other on the GPU.
/// </summary>
internal sealed class D3D12Bridge : IDisposable
{
    private readonly ID3D11Device5 _device11;
    private readonly ID3D11DeviceContext4 _context11;
    private readonly ID3D11Fence _fence11;
    private ulong _fenceValue;
    // The other direction (11 signals, 12 waits) has its own fence: on one shared fence the 11
    // side would push the value past a ticket the 12 queue has not reached yet, and that
    // generation would read as finished before it is.
    private readonly ID3D12Fence _uploadFence;
    private readonly ID3D11Fence _uploadFence11;
    private ulong _uploadValue;

    public ID3D12Device Device { get; }
    public ID3D12CommandQueue Queue { get; }
    public ID3D12Fence Fence { get; }
    /// <summary>The preview's Direct3D 11 device and context, for generators that work from them (VFG).</summary>
    public ID3D11Device5 Device11 => _device11;
    public ID3D11DeviceContext4 Context11 => _context11;

    public D3D12Bridge(ID3D11Device device11, ID3D11DeviceContext context11, Vortice.Luid adapterLuid)
    {
        _device11 = device11.QueryInterface<ID3D11Device5>();
        _context11 = context11.QueryInterface<ID3D11DeviceContext4>();

        using (var factory = DXGI.CreateDXGIFactory2<IDXGIFactory4>(false))
        using (var adapter = factory.EnumAdapterByLuid<IDXGIAdapter1>(adapterLuid))
            Device = D3D12.D3D12CreateDevice<ID3D12Device>(adapter, FeatureLevel.Level_11_0);

        // High: generated frames are on a deadline, the encoder and the preview can wait a little.
        Queue = Device.CreateCommandQueue(new CommandQueueDescription(CommandListType.Direct, CommandQueuePriority.High));
        Fence = Device.CreateFence(0, Vortice.Direct3D12.FenceFlags.Shared);
        IntPtr handle = Device.CreateSharedHandle(Fence, null, null!);
        try { _fence11 = _device11.OpenSharedFence<ID3D11Fence>(handle); }
        finally { CloseHandle(handle); }
        _uploadFence = Device.CreateFence(0, Vortice.Direct3D12.FenceFlags.Shared);
        handle = Device.CreateSharedHandle(_uploadFence, null, null!);
        try { _uploadFence11 = _device11.OpenSharedFence<ID3D11Fence>(handle); }
        finally { CloseHandle(handle); }
    }

    /// <summary>Opens a shared Direct3D 11 texture on the Direct3D 12 device.</summary>
    public ID3D12Resource Open(ID3D11Texture2D texture)
    {
        using var resource = texture.QueryInterface<IDXGIResource1>();
        IntPtr handle = resource.CreateSharedHandle(null, Vortice.DXGI.SharedResourceFlags.Read | Vortice.DXGI.SharedResourceFlags.Write, null);
        try { return Device.OpenSharedHandle<ID3D12Resource>(handle); }
        finally { CloseHandle(handle); }
    }

    /// <summary>
    /// Makes the Direct3D 12 queue wait until everything already submitted on the Direct3D 11
    /// side has run. Call before reading textures the 11 side just wrote.
    /// </summary>
    public void QueueWaitsFor11()
    {
        ulong value = ++_uploadValue;
        _context11.Signal(_uploadFence11, value);
        _context11.Flush();
        Queue.Wait(_uploadFence, value);
    }

    /// <summary>
    /// A ticket for everything submitted on the 12 queue so far. The work is done once
    /// <see cref="IsDone"/> says so; the 11 side then calls <see cref="ContextWaitFor"/>
    /// before reading what it wrote. Never wait on the 11 context for unfinished 12 work:
    /// everything drawn after the wait (the preview itself) would queue behind it.
    /// </summary>
    public ulong Signal12()
    {
        ulong value = ++_fenceValue;
        Queue.Signal(Fence, value);
        return value;
    }

    public bool IsDone(ulong ticket) => Fence.CompletedValue >= ticket;

    public void SignalWhenDone(ulong ticket, EventWaitHandle done) =>
        Fence.SetEventOnCompletion(ticket, done.SafeWaitHandle.DangerousGetHandle());

    public void ContextWaitFor(ulong ticket) => _context11.Wait(_fence11, ticket);

    /// <summary>Blocks the CPU until the 12 queue is idle. Teardown only.</summary>
    public void Drain()
    {
        ulong value = ++_fenceValue;
        Queue.Signal(Fence, value);
        if (Fence.CompletedValue >= value) return;
        using var done = new ManualResetEvent(false);
        Fence.SetEventOnCompletion(value, done.SafeWaitHandle.DangerousGetHandle());
        done.WaitOne(2000);
    }

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    public void Dispose()
    {
        try { Drain(); } catch { }
        _fence11.Dispose();
        _uploadFence11.Dispose();
        _uploadFence.Dispose();
        Fence.Dispose();
        Queue.Dispose();
        Device.Dispose();
        _context11.Dispose();
        _device11.Dispose();
    }

    /// <summary>
    /// Root signature of a compute shader that declares its own (the RootSignature attribute):
    /// the compiled blob doubles as the serialized root signature.
    /// </summary>
    internal static unsafe ID3D12RootSignature RootSignatureFrom(ID3D12Device device, ReadOnlySpan<byte> shader)
    {
        Vortice.D3DCompiler.Compiler.CreateBlob((nuint)shader.Length, out Blob blob).CheckError();
        using (blob)
        {
            shader.CopyTo(new Span<byte>((void*)blob.BufferPointer, shader.Length));
            return device.CreateRootSignature(0, blob);
        }
    }
}
