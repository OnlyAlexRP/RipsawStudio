using Vortice.D3DCompiler;
using Vortice.Direct3D12;

namespace RipsawStudio.Render.FrameGen;

/// <summary>
/// RSFG, Ripsaw's own frame generation: no network, a few compute passes, any DirectX 12 GPU.
/// Dense motion is estimated both ways between the two real frames (<see cref="MotionEstimator"/>,
/// to 1/4 size). Each 2 x 2 pixels of an in-between frame then pick, among "still", both fields
/// here and 8 px away, and the vectors found where the best one so far lands, the one along
/// which the two frames agree best around them, with a small cost for straying from the local
/// motion (the two fields where they agree). The still candidate keeps a HUD sharp; the cost
/// keeps repeating textures and thin objects from snapping to the wrong match. Where the motion
/// says something is uncovered or hidden between the frames, the pixel comes from the side that
/// sees it; where nothing fits, the two frames cross-fade along the local motion instead.
/// </summary>
internal sealed class RsfgGenerator : IFrameGenerator
{
    // QUAD: pixels a side that share one choice of motion (2). FIELD: how many times smaller the
    // motion fields are than the picture. LIGHT: fewer candidates, for slow GPUs.
    private const string Source = @"
#define RS ""RootConstants(num32BitConstants=4, b0), DescriptorTable(SRV(t0, numDescriptors=4)), DescriptorTable(UAV(u0)), StaticSampler(s0, filter=FILTER_MIN_MAG_MIP_LINEAR, addressU=TEXTURE_ADDRESS_CLAMP, addressV=TEXTURE_ADDRESS_CLAMP)""
cbuffer C : register(b0) { uint W; uint H; float T; uint P0; };
Texture2D<float4> Prev : register(t0);
Texture2D<float4> Cur : register(t1);
// The motion fields, at a quarter of the size (vectors in their own pixels): read between
// texels, they stay small enough for the cache.
Texture2D<float2> Back : register(t2);   // current frame's pixel -> offset to where it was in Prev
Texture2D<float2> Fwd : register(t3);    // previous frame's pixel -> offset to where it went in Cur
RWTexture2D<float4> Out : register(u0);
SamplerState S : register(s0);

float3 P(float2 p) { return Prev.SampleLevel(S, (p + 0.5) / float2(W, H), 0).rgb; }
float3 Q(float2 p) { return Cur.SampleLevel(S, (p + 0.5) / float2(W, H), 0).rgb; }

// d moves a point from Prev to Cur. At time T the pixel x lies on that path: it came from
// x - T d and goes to x + (1 - T) d. How much the two ends disagree around x.
bool Inside(float2 p) { return all(p >= -0.5) && all(p <= float2(W, H) - 0.5); }

// Taps whose either end falls outside the picture say nothing (what enters at the border
// was not in the previous frame): the others stand for them. With none left, a middling cost.
static float2 local;   // the estimated motion at this pixel

float Cost(float2 x, float2 d)
{
    float2 a = x - T * d, b = x + (1 - T) * d;
    float s = 0, n = 0;
    // The centre and four diagonal taps: a 9 px square at a little over half the cost of 9 taps.
    static const float2 taps[5] = { float2(0, 0), float2(-4, -4), float2(4, -4), float2(-4, 4), float2(4, 4) };
    [unroll] for (int k = 0; k < 5; k++)
        {
            float2 o = taps[k];
            float v = Inside(a + o) && Inside(b + o) ? 1 : 0;
            float3 e = abs(P(a + o) - Q(b + o));
            s += v * (e.r + e.g + e.b);
            n += v;
        }
    s = n > 0 ? s * 9 / n : 0.02 * 27;   // scaled as 9 taps
    // Straying from the estimated motion costs: where a texture repeats along the motion
    // (stairs, fences) standing still matches as well as the truth, and something passing
    // in front would vanish. A still HUD over a pan still wins, by far.
    return s + 0.02 * length(d - local);
}

int2 At(int2 p) { return clamp(p, int2(0, 0), int2(W - 1, H - 1)); }
float2 B(float2 p) { return Back.SampleLevel(S, (p + 0.5) / float2(W, H), 0) * FIELD; }
float2 F(float2 p) { return Fwd.SampleLevel(S, (p + 0.5) / float2(W, H), 0) * FIELD; }

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void CSSynth(uint3 id : SV_DispatchThreadID)
{
    // One thread per QUAD x QUAD pixels: the motion is chosen once at their centre, then each
    // pixel is drawn with it.
    int2 q0 = int2(id.xy) * QUAD;
    if (q0.x >= (int)W || q0.y >= (int)H) return;
    float2 x = float2(q0) + (QUAD - 1) * 0.5;
    static const int2 around[5] = { int2(0, 0), int2(-8, 0), int2(8, 0), int2(0, -8), int2(0, 8) };
    float2 best = 0;
    // The estimated motion here: both fields, unless one of them does not round-trip (what
    // enters at a border has no true match in the other frame, and its vector is a guess).
    float2 fw = F(x), bk = B(x);
    bool fOk = length(B(x + fw) + fw) < 2 + 0.1 * length(fw);
    bool bOk = length(F(x + bk) + bk) < 2 + 0.1 * length(bk);
    local = fOk && !bOk ? fw : bOk && !fOk ? -bk : 0.5 * (fw - bk);
    float bestCost = Cost(x, 0);
    // LIGHT (slow GPUs): only the fields right here, and one step of following below.
    [unroll] for (int k = 0; k < (LIGHT ? 1 : 5); k++)
    {
        float2 f = F(x + around[k]);
        float c = Cost(x, f);
        if (c < bestCost) { bestCost = c; best = f; }
        float2 b = -B(x + around[k]);
        c = Cost(x, b);
        if (c < bestCost) { bestCost = c; best = b; }
    }
    // The fields hold each vector where the thing is in a real frame, not where it is at T:
    // something fast is found by following the best guess to its ends and reading the vector
    // stored there.
    [unroll] for (int it = 0; it < (LIGHT ? 1 : 2); it++)
    {
        float2 vb = -B(x + (1 - T) * best);
        float2 vf = F(x - T * best);
        float cb = Cost(x, vb), cf = Cost(x, vf);
        if (cb < bestCost) { bestCost = cb; best = vb; }
        if (cf < bestCost) { bestCost = cf; best = vf; }
    }
    // 9 taps of 3 channels: up to 0.05 per channel is a match, 0.25 is two different things.
    float occluded = saturate((bestCost / 27 - 0.05) / 0.2);
    // Which frame still shows it: a pixel being covered keeps its vector in the previous
    // frame's field only, one being uncovered in the current frame's only.
    float tol = 1.5 + 0.1 * length(best);
    bool inA = length(F(x - T * best) - best) < tol;
    bool inC = length(-B(x + (1 - T) * best) - best) < tol;
    [unroll] for (int n = 0; n < QUAD * QUAD; n++)
    {
        int2 px = q0 + int2(n % QUAD, n / QUAD);
        if (px.x >= (int)W || px.y >= (int)H) continue;
        float2 xp = float2(px);
        float3 from = P(xp - T * best), to = Q(xp + (1 - T) * best);
        float3 result;
        if (inA != inC)
            result = lerp(lerp(from, to, T), inC ? to : from, occluded);
        else
        {
            // Nothing fits and neither frame owns it (a foot turning over, a flag): pixel by
            // pixel choices there shred the picture. A cross-fade along the local motion
            // holds together.
            float3 fade = lerp(P(xp - T * local), Q(xp + (1 - T) * local), T);
            result = lerp(lerp(from, to, T), fade, occluded);
        }
        // An end outside the picture: only the other frame has this pixel.
        if (!Inside(xp - T * best)) result = to;
        else if (!Inside(xp + (1 - T) * best)) result = from;
        Out[px] = float4(result, 1);
    }
}
";

    private const int Slots = 4;            // command lists in flight, as in the motion estimator
    private const int MaxSteps = 7;         // 8X

    private readonly D3D12Bridge _bridge;
    private readonly int _width, _height, _steps;
    // Two settings, both built up front so that switching costs nothing: full, and light for
    // GPUs that cannot keep up (motion to 1/8 size, fewer candidates per pixel). Light takes
    // over for good when the full one needs more than 40 % of the time between pairs.
    private readonly MotionEstimator[] _motion = new MotionEstimator[2];   // both ways each
    private readonly ID3D12PipelineState[] _synth = new ID3D12PipelineState[2];
    private int _tier;
    private readonly ID3D12RootSignature _root = null!;   // set by the first setting built
    private readonly ID3D12DescriptorHeap _tables;
    private readonly uint _descriptorSize;
    private readonly ID3D12CommandAllocator[] _allocators = new ID3D12CommandAllocator[Slots];
    private readonly ulong[] _allocatorTicket = new ulong[Slots];
    private readonly ID3D12GraphicsCommandList _list;
    private int _slot;
    private readonly Dictionary<IntPtr, ID3D12Resource> _opened = new();
    // GPU time per pair, from timestamps at both ends of each command list, and the time
    // between pairs, to pick the setting.
    private readonly ID3D12QueryHeap _timestamps;
    private readonly ID3D12Resource _stamps;
    private readonly double _ticksPerMs;
    private readonly Queue<double> _gpuMs = new(), _intervalMs = new();
    private long _lastCall;

    public string Name => _tier == 1 ? "RSFG light" : "RSFG";

    public RsfgGenerator(D3D12Bridge bridge, int width, int height, int multiplier)
    {
        if (multiplier is < 2 or > MaxSteps + 1) throw new ArgumentOutOfRangeException(nameof(multiplier));
        _bridge = bridge;
        _width = width;
        _height = height;
        _steps = multiplier - 1;
        var device = bridge.Device;

        for (int tier = 0; tier < 2; tier++)
        {
            _motion[tier] = new MotionEstimator(bridge, width, height, bothWays: true, fullSize: false, finest: 2 + tier);
            string Shader = $"#define QUAD 2\n#define FIELD {_motion[tier].FieldScale}\n#define LIGHT {tier}\n" + Source;
            var code = Compiler.Compile(Shader, "CSSynth", "RSFG", "cs_5_1");
            _root ??= D3D12Bridge.RootSignatureFrom(device, code.Span);
            _synth[tier] = device.CreateComputePipelineState<ID3D12PipelineState>(new ComputePipelineStateDescription
            {
                RootSignature = _root,
                ComputeShader = code.ToArray(),
            });
        }
        _tables = device.CreateDescriptorHeap(new DescriptorHeapDescription(
            DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, Slots * MaxSteps * 5, DescriptorHeapFlags.ShaderVisible));
        _descriptorSize = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        for (int i = 0; i < Slots; i++)
            _allocators[i] = device.CreateCommandAllocator(CommandListType.Direct);
        _list = device.CreateCommandList<ID3D12GraphicsCommandList>(0, CommandListType.Direct, _allocators[0]);
        _list.Close();
        _timestamps = device.CreateQueryHeap<ID3D12QueryHeap>(new QueryHeapDescription(QueryHeapType.Timestamp, 2 * Slots));
        _stamps = device.CreateCommittedResource(new HeapProperties(HeapType.Readback), HeapFlags.None,
            ResourceDescription.Buffer(16 * Slots), ResourceStates.CopyDest);
        bridge.Queue.GetTimestampFrequency(out ulong frequency);
        _ticksPerMs = frequency / 1000.0;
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

    private static double Median(Queue<double> q) => q.Order().ElementAt(q.Count / 2);

    private static void Add(Queue<double> q, double value)
    {
        q.Enqueue(value);
        if (q.Count > 16) q.Dequeue();
    }

    // Reads back the GPU time of the pair that last used this slot (finished: its allocator
    // was waited for) and settles the setting.
    private unsafe void Measure()
    {
        if (_tier == 1) return;
        ulong* stamps;
        _stamps.Map(0, null, &stamps);
        ulong start = stamps[2 * _slot], end = stamps[2 * _slot + 1];
        _stamps.Unmap(0);
        if (end > start) Add(_gpuMs, (end - start) / _ticksPerMs);
        // Gaps over 200 ms are pauses (no new frames, or generation paused), not the source's rate.
        if (_gpuMs.Count >= 8 && _intervalMs.Count >= 8 && Median(_gpuMs) > 0.4 * Median(_intervalMs))
        {
            _tier = 1;
        }
    }

    public unsafe ulong Generate(VideoFrame previous, VideoFrame current, IReadOnlyList<VideoFrame> outputs)
    {
        if (outputs.Count != _steps || current.Width != _width || current.Height != _height) return 0;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double interval = (now - _lastCall) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (_lastCall != 0 && interval < 200) Add(_intervalMs, interval);
        _lastCall = now;
        var prev = Open(previous);
        var cur = Open(current);

        // The real frames were just drawn on the 11 side.
        _bridge.QueueWaitsFor11();

        _slot = (_slot + 1) % Slots;
        ulong pending = _allocatorTicket[_slot];
        if (pending != 0)
        {
            if (!_bridge.IsDone(pending))
            {
                using var done = new ManualResetEvent(false);
                _bridge.SignalWhenDone(pending, done);
                done.WaitOne(1000);
            }
            Measure();
        }
        _allocators[_slot].Reset();
        _list.Reset(_allocators[_slot]);
        _list.EndQuery(_timestamps, QueryType.Timestamp, (uint)(2 * _slot));
        var motion = _motion[_tier];
        motion.Record(_list, prev, cur);

        var reads = new[] { prev, cur, motion.Motion, motion.Forward };
        foreach (var r in reads) _list.ResourceBarrierTransition(r, ResourceStates.Common, ResourceStates.NonPixelShaderResource);
        _list.SetComputeRootSignature(_root);
        _list.SetDescriptorHeaps(_tables);
        _list.SetPipelineState(_synth[_tier]);
        var device = _bridge.Device;
        var cpu = _tables.GetCPUDescriptorHandleForHeapStart();
        uint* c = stackalloc uint[4];
        var gpu = _tables.GetGPUDescriptorHandleForHeapStart();
        for (int s = 0; s < _steps; s++)
        {
            var output = Open(outputs[s]);
            int first = (_slot * MaxSteps + s) * 5;
            for (int i = 0; i < 4; i++)
                device.CreateShaderResourceView(reads[i], null, cpu + (first + i) * (int)_descriptorSize);
            device.CreateUnorderedAccessView(output, null, null, cpu + (first + 4) * (int)_descriptorSize);
            _list.ResourceBarrierTransition(output, ResourceStates.Common, ResourceStates.UnorderedAccess);

            float t = (s + 1f) / (_steps + 1);
            c[0] = (uint)_width; c[1] = (uint)_height; c[2] = *(uint*)&t; c[3] = 0;
            _list.SetComputeRoot32BitConstants(0, 4, c, 0);
            _list.SetComputeRootDescriptorTable(1, gpu + first * (int)_descriptorSize);
            _list.SetComputeRootDescriptorTable(2, gpu + (first + 4) * (int)_descriptorSize);
            // A thread per 2 x 2 pixels.
            _list.Dispatch((uint)((_width + 15) / 16), (uint)((_height + 15) / 16), 1);
            _list.ResourceBarrierTransition(output, ResourceStates.UnorderedAccess, ResourceStates.Common);
        }
        foreach (var r in reads) _list.ResourceBarrierTransition(r, ResourceStates.NonPixelShaderResource, ResourceStates.Common);
        _list.EndQuery(_timestamps, QueryType.Timestamp, (uint)(2 * _slot + 1));
        _list.ResolveQueryData(_timestamps, QueryType.Timestamp, (uint)(2 * _slot), 2, _stamps, (ulong)(16 * _slot));
        _list.Close();

        _bridge.Queue.ExecuteCommandList(_list);
        ulong ticket = _bridge.Signal12();
        _allocatorTicket[_slot] = ticket;
        return ticket;
    }

    public void Dispose()
    {
        try { _bridge.Drain(); } catch { }
        foreach (var resource in _opened.Values) resource.Dispose();
        _list.Dispose();
        foreach (var a in _allocators) a.Dispose();
        _tables.Dispose();
        _timestamps.Dispose();
        _stamps.Dispose();
        foreach (var p in _synth) p.Dispose();
        _root.Dispose();
        foreach (var m in _motion) m.Dispose();
        _bridge.Dispose();
    }
}
