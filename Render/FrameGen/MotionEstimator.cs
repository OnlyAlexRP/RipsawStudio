using Vortice.D3DCompiler;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace RipsawStudio.Render.FrameGen;

/// <summary>
/// Dense, sub-pixel motion between two captured frames, on the GPU. Coarse to fine over a luma
/// pyramid that halves each level: a block search at 1/32 size finds fast motion, then from 1/32
/// to 1/4 size (or 1/8, the finest level asked for), overlapping 8 px patches each refine their vector by gradient descent (inverse
/// search, after Kroeger et al., "Fast Optical Flow using Dense Inverse Search", 2016) and every
/// pixel takes the average of the patches over it, weighted by how well each one fits it there.
/// The previous pair's result seeds each level too: motion carries on from frame to frame.
/// Writes, for each pixel of the current frame, where it was in the previous one, in pixels
/// (FSR's convention), and optionally the other way round. Both ways share the pyramids and
/// run side by side between barriers.
/// </summary>
internal sealed class MotionEstimator : IDisposable
{
    private const string Shaders = @"
#define RS ""RootConstants(num32BitConstants=16, b0), DescriptorTable(SRV(t0, numDescriptors=5)), DescriptorTable(UAV(u0)), StaticSampler(s0, filter=FILTER_MIN_MAG_MIP_LINEAR, addressU=TEXTURE_ADDRESS_CLAMP, addressV=TEXTURE_ADDRESS_CLAMP)""
// W, H: the level read. OW, OH: what is written. NX, NY: the patch grid. Mode bit 0: colour
// input (luma computed), bit 1: Hist holds the previous pair's result, bit 2: Pred holds a
// coarser estimate. Pred (PW x PH) covers PredPos pixels of this level per texel, and its
// vectors are PredMul times this level's pixels; HistMul likewise for Hist.
cbuffer C : register(b0)
{
    uint W; uint H; uint OW; uint OH;
    uint NX; uint NY; uint Mode; uint Iterations;
    float PredPos; float PredMul; float HistMul; uint Range;
    uint PW; uint PH; uint P0; uint P1;
};
Texture2D<float4> I1 : register(t0);     // the previous frame: where pixels come from
Texture2D<float4> I0 : register(t1);     // the current frame
Texture2D<float4> Pred : register(t2);
Texture2D<float4> Hist : register(t3);
Texture2D<float4> Patch : register(t4);  // this level's patch vectors
RWTexture2D<float2> Out : register(u0);
SamplerState S : register(s0);

float L0(int2 p) { return I0.Load(int3(clamp(p, int2(0, 0), int2(W - 1, H - 1)), 0)).x; }
float L1(int2 p) { return I1.Load(int3(clamp(p, int2(0, 0), int2(W - 1, H - 1)), 0)).x; }
// The previous frame between pixels; q in pixels, pixel centres at + 0.5.
float S1(float2 q) { return I1.SampleLevel(S, q / float2(W, H), 0).x; }

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void CSDown(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= OW || id.y >= OH) return;
    float s = 0;
    [unroll] for (int j = 0; j < 2; j++)
        [unroll] for (int i = 0; i < 2; i++)
        {
            float4 c = I1.Load(int3(min(int2(id.xy) * 2 + int2(i, j), int2(W - 1, H - 1)), 0));
            s += (Mode & 1) ? dot(c.rgb, float3(0.299, 0.587, 0.114)) : c.x;
        }
    Out[id.xy] = float2(s / 4, 0);
}

// Whole pixel block search around still, for the coarsest level: 4 px blocks, +-Range.
[RootSignature(RS)]
[numthreads(8, 8, 1)]
void CSSearch(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= OW || id.y >= OH) return;
    int2 o = int2(id.xy) * 4;
    float cur[16];
    [unroll] for (int k = 0; k < 16; k++) cur[k] = L0(o + int2(k % 4, k / 4));
    int r = (int)Range;
    float best = 1e9;
    int2 bestD = 0;
    [loop] for (int dy = -r; dy <= r; dy++)
        [loop] for (int dx = -r; dx <= r; dx++)
        {
            float s = 0;
            [unroll] for (int k = 0; k < 16; k++) s += abs(cur[k] - L1(o + int2(k % 4, k / 4) + int2(dx, dy)));
            // Flat areas match everywhere: shorter vectors win ties.
            s += 0.03 * (abs(dx) + abs(dy));
            if (s < best) { best = s; bestD = int2(dx, dy); }
        }
    Out[id.xy] = float2(bestD);
}

float2 PredAt(float2 c) { return Pred.SampleLevel(S, c / (float2(PW, PH) * PredPos), 0).xy * PredMul; }

// One group per 8 x 8 patch, one thread per pixel: each keeps its pixel and gradients, and the
// sums the patch needs are added up in shared memory.
groupshared float red[16 * 64];   // flat: FXC fails on a 2D shared array here

// Adds up each of the first count rows of 64 in red into its first entry, for every thread to read.
void Sum(uint t, uint count)
{
    GroupMemoryBarrierWithGroupSync();
    [unroll] for (uint s = 32; s > 0; s >>= 1)
    {
        if (t < s)
            [unroll(16)] for (uint v = 0; v < count; v++) red[(v) * 64 + t] += red[(v) * 64 + t + s];
        GroupMemoryBarrierWithGroupSync();
    }
}

[RootSignature(RS)]
[numthreads(64, 1, 1)]
void CSPatch(uint3 g : SV_GroupID, uint t : SV_GroupIndex)
{
    int2 o = min(int2(g.xy) * 4, int2(W, H) - 8);
    int2 p = o + int2(t % 8, t / 8);
    float2 c = float2(o) + 4;
    float i0 = L0(p);
    float gx = (L0(p + int2(1, 0)) - L0(p - int2(1, 0))) * 0.5;
    float gy = (L0(p + int2(0, 1)) - L0(p - int2(0, 1))) * 0.5;

    // Starting points: the coarser estimate here and beside, last pair's, and still. Each is
    // scored by how badly the patch matches, brightness changes aside (means taken out).
    float2 cand[7];
    cand[0] = (Mode & 4) ? PredAt(c) : 0;
    cand[1] = (Mode & 2) ? Hist.SampleLevel(S, c / float2(W, H), 0).xy * HistMul : cand[0];
    cand[2] = (Mode & 4) ? PredAt(c + float2(-8, 0)) : 0;
    cand[3] = (Mode & 4) ? PredAt(c + float2(8, 0)) : 0;
    cand[4] = (Mode & 4) ? PredAt(c + float2(0, -8)) : 0;
    cand[5] = (Mode & 4) ? PredAt(c + float2(0, 8)) : 0;
    cand[6] = 0;
    [unroll] for (int k = 0; k < 7; k++)
    {
        float r = S1(p + 0.5 + cand[k]) - i0;
        red[(2 * k) * 64 + t] = r;
        red[(2 * k + 1) * 64 + t] = r * r;
    }
    red[(14) * 64 + t] = gx * gx;
    red[(15) * 64 + t] = gy * gy;
    Sum(t, 16);
    float2 u = cand[0];
    float best = 1e30;
    [unroll] for (int k2 = 0; k2 < 7; k2++)
    {
        float m = red[(2 * k2 + 1) * 64 + 0] - red[(2 * k2) * 64 + 0] * red[(2 * k2) * 64 + 0] / 64;
        if (m < best) { best = m; u = cand[k2]; }
    }
    float hxx = red[(14) * 64 + 0], hyy = red[(15) * 64 + 0];
    GroupMemoryBarrierWithGroupSync();
    red[(0) * 64 + t] = gx * gy; red[(1) * 64 + t] = gx; red[(2) * 64 + t] = gy;
    Sum(t, 3);
    float hxy = red[(0) * 64 + 0], sx = red[(1) * 64 + 0], sy = red[(2) * 64 + 0];
    GroupMemoryBarrierWithGroupSync();
    float2 start = u;

    // Inverse search: the current frame's gradients stay put, so the 2 x 2 system does too.
    hxx -= sx * sx / 64; hxy -= sx * sy / 64; hyy -= sy * sy / 64;
    hxx += 1e-5; hyy += 1e-5;
    float det = hxx * hyy - hxy * hxy;
    [loop] for (uint it = 0; it < Iterations; it++)
    {
        float r = S1(p + 0.5 + u) - i0;
        red[(0) * 64 + t] = r; red[(1) * 64 + t] = gx * r; red[(2) * 64 + t] = gy * r;
        Sum(t, 3);
        float rs = red[(0) * 64 + 0], bx = red[(1) * 64 + 0] - rs / 64 * sx, by = red[(2) * 64 + 0] - rs / 64 * sy;
        GroupMemoryBarrierWithGroupSync();
        u -= float2(hyy * bx - hxy * by, hxx * by - hxy * bx) / det;
    }
    // A descent that wandered off or made things worse is undone.
    float r2 = S1(p + 0.5 + u) - i0;
    red[(0) * 64 + t] = r2; red[(1) * 64 + t] = r2 * r2;
    Sum(t, 2);
    float end = red[(1) * 64 + 0] - red[(0) * 64 + 0] * red[(0) * 64 + 0] / 64;
    if (t == 0) Out[g.xy] = length(u - start) > 8 || end > best ? start : u;
}

// Each pixel: the patches over it, weighted by how well each one's vector fits this pixel.
[RootSignature(RS)]
[numthreads(8, 8, 1)]
void CSDensify(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= W || id.y >= H) return;
    int2 x = int2(id.xy);
    float i0 = L0(x);
    float2 sum = 0;
    float ws = 0;
    int2 q = x / 4;
    [loop] for (int py = max(q.y - 2, 0); py <= min(q.y + 1, (int)NY - 1); py++)
        [loop] for (int px = max(q.x - 2, 0); px <= min(q.x + 1, (int)NX - 1); px++)
        {
            int2 o = min(int2(px, py) * 4, int2(W, H) - 8);
            if (any(x < o) || any(x >= o + 8)) continue;
            float2 u = Patch.Load(int3(px, py, 0)).xy;
            float w = 1 / max(abs(S1(x + 0.5 + u) - i0), 1.0 / 255);
            sum += w * u;
            ws += w;
        }
    Out[id.xy] = ws > 0 ? sum / ws : 0;
}

// The finest level's field at full size.
[RootSignature(RS)]
[numthreads(8, 8, 1)]
void CSExpand(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= OW || id.y >= OH) return;
    Out[id.xy] = Pred.SampleLevel(S, (id.xy + 0.5) / float2(OW, OH), 0).xy * PredMul;
}
";

    private const int Slots = 4;            // command lists in flight, each with its own tables
    private const int Levels = 5;           // 1/2 .. 1/32; the patches run from 1/32 to 1/4
    private const int PerPass = 6;
    // The finest level the patches reach (2: 1/4 size, 3: 1/8 for slow GPUs).
    private readonly int _finest;
    private readonly int _passes;

    private readonly D3D12Bridge _bridge;
    private readonly int _w, _h;
    private readonly ID3D12RootSignature _root;
    private readonly ID3D12PipelineState _down, _search, _patch, _densify, _expand;
    private readonly ID3D12DescriptorHeap _tables;
    private readonly uint _descriptorSize;
    // Per level (index 1 = 1/2 .. 5 = 1/32): luma of both frames. All R16G16_Float.
    private readonly (int W, int H)[] _size = new (int, int)[Levels + 1];
    private readonly (int X, int Y)[] _grid = new (int, int)[Levels + 1];
    private readonly ID3D12Resource?[] _prev = new ID3D12Resource?[Levels + 1], _cur = new ID3D12Resource?[Levels + 1];
    private readonly Way[] _ways;
    private bool _history;
    private int _turn;
    private readonly Dictionary<ID3D12Resource, ResourceStates> _states = new();
    private int _pass;
    private int _slot;

    // One direction's working set: patch vectors and dense fields per level, the block search,
    // the finest field (two in turn: the one not written is the previous pair's) and the result.
    private sealed class Way
    {
        public readonly ID3D12Resource?[] Patches = new ID3D12Resource?[Levels + 1], Dense = new ID3D12Resource?[Levels + 1];
        public ID3D12Resource Blocks = null!;
        public ID3D12Resource? Motion;
        public readonly ID3D12Resource[] Finest = new ID3D12Resource[2];
    }

    /// <summary>
    /// For each pixel of the current frame, where it was in the previous one, in the Common state
    /// between calls. At full size, or else at the finest level's (vectors in its own pixels,
    /// <see cref="FieldScale"/> times smaller): the latest call's, so read it after <see cref="Record"/>.
    /// </summary>
    public ID3D12Resource Motion => _ways[0].Motion ?? _ways[0].Finest[_turn];
    /// <summary>For each pixel of the previous frame, where it went in the current one (both ways only).</summary>
    public ID3D12Resource Forward => _ways[^1].Motion ?? _ways[^1].Finest[_turn];
    /// <summary>How many times smaller than the picture <see cref="Motion"/> and <see cref="Forward"/> are.</summary>
    public int FieldScale => _ways[0].Motion is null ? 1 << _finest : 1;

    /// <param name="fullSize">Also write the motion at the picture's size, else only at the finest level's.</param>
    /// <param name="finest">Finest pyramid level refined: 2 (1/4 size), or 3 (1/8) for less GPU work.</param>
    public MotionEstimator(D3D12Bridge bridge, int width, int height, bool bothWays = false, bool fullSize = true, int finest = 2)
    {
        _bridge = bridge;
        _finest = finest;
        _passes = 2 * Levels + 2 * (2 + 2 * (Levels - finest + 1));
        _w = width;
        _h = height;
        var device = bridge.Device;

        var down = Compiler.Compile(Shaders, "CSDown", "MotionEstimator", "cs_5_1");
        _root = D3D12Bridge.RootSignatureFrom(device, down.Span);
        _down = Pipeline(device, down);
        _search = Pipeline(device, Compiler.Compile(Shaders, "CSSearch", "MotionEstimator", "cs_5_1"));
        _patch = Pipeline(device, Compiler.Compile(Shaders, "CSPatch", "MotionEstimator", "cs_5_1"));
        _densify = Pipeline(device, Compiler.Compile(Shaders, "CSDensify", "MotionEstimator", "cs_5_1"));
        _expand = Pipeline(device, Compiler.Compile(Shaders, "CSExpand", "MotionEstimator", "cs_5_1"));

        _tables = device.CreateDescriptorHeap(new DescriptorHeapDescription(
            DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, (uint)(Slots * _passes * PerPass), DescriptorHeapFlags.ShaderVisible));
        _descriptorSize = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);

        _size[0] = (width, height);
        for (int l = 1; l <= Levels; l++)
        {
            // Never under one patch: tiny pictures keep their last levels at 8 px.
            _size[l] = (Math.Max(8, Up(_size[l - 1].W, 2)), Math.Max(8, Up(_size[l - 1].H, 2)));
            _prev[l] = Field(_size[l]);
            _cur[l] = Field(_size[l]);
            if (l >= _finest) _grid[l] = ((_size[l].W - 8 + 3) / 4 + 1, (_size[l].H - 8 + 3) / 4 + 1);
        }
        _ways = new Way[bothWays ? 2 : 1];
        for (int d = 0; d < _ways.Length; d++)
        {
            var way = _ways[d] = new Way();
            for (int l = _finest; l <= Levels; l++)
            {
                way.Patches[l] = Field(_grid[l]);
                if (l > _finest) way.Dense[l] = Field(_size[l]);
            }
            way.Blocks = Field((Up(_size[Levels].W, 4), Up(_size[Levels].H, 4)));
            way.Finest[0] = Field(_size[_finest]);
            way.Finest[1] = Field(_size[_finest]);
            if (fullSize) way.Motion = Field((width, height));
        }
    }

    private static int Up(int value, int by) => (value + by - 1) / by;

    private ID3D12Resource Field((int W, int H) size) =>
        _bridge.Device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(Format.R16G16_Float, (uint)size.W, (uint)size.H, 1, 1, flags: ResourceFlags.AllowUnorderedAccess),
            ResourceStates.Common);

    private ID3D12PipelineState Pipeline(ID3D12Device device, ReadOnlyMemory<byte> code) =>
        device.CreateComputePipelineState<ID3D12PipelineState>(new ComputePipelineStateDescription
        {
            RootSignature = _root,
            ComputeShader = code.ToArray(),
        });

    private sealed record Job(ID3D12PipelineState Pipeline, ID3D12Resource[] Reads, ID3D12Resource Output,
                              (int W, int H) Read, (int W, int H) Write, Constants K);

    /// <summary>
    /// Records the estimate from <paramref name="previous"/> to <paramref name="current"/> (both in
    /// the Common state, left there) into <paramref name="list"/>. One call per command list
    /// in flight at most <see cref="Slots"/> deep, which the caller's allocator ring guarantees.
    /// </summary>
    public void Record(ID3D12GraphicsCommandList list, ID3D12Resource previous, ID3D12Resource current)
    {
        _slot = (_slot + 1) % Slots;
        _pass = 0;
        _states.Clear();
        _turn ^= 1;
        bool history = _history;
        _history = true;
        list.SetComputeRootSignature(_root);
        list.SetDescriptorHeaps(_tables);

        // Luma pyramids, once for both ways.
        for (int l = 1; l <= Levels; l++)
        {
            var k = new Constants { Mode = l == 1 ? 1 : 0 };
            Step(list, new Job(_down, new[] { l == 1 ? previous : _prev[l - 1]! }, _prev[l]!, _size[l - 1], _size[l], k),
                       new Job(_down, new[] { l == 1 ? current : _cur[l - 1]! }, _cur[l]!, _size[l - 1], _size[l], k));
        }

        // Way 0: current -> previous (I0 = current); way 1 the other way round.
        ID3D12Resource[] From(int d, int l) => d == 0 ? new[] { _prev[l]!, _cur[l]! } : new[] { _cur[l]!, _prev[l]! };

        // Block search at 1/32: 8 px there is 256 px of motion, a fast camera turn over two
        // frames of a 30 fps game.
        var top = _size[Levels];
        var blocks = (Up(top.W, 4), Up(top.H, 4));
        Step(list, _ways.Select((w, d) => new Job(_search, From(d, Levels), w.Blocks, top, blocks, new Constants { Range = 8 })).ToArray());

        // Patches, coarse to fine, each level starting from the one below (first, the blocks).
        var pred = _ways.Select(w => w.Blocks).ToArray();
        var k2 = new Constants { Pred = blocks, PredPos = 4, PredMul = 1 };
        for (int l = Levels; l >= _finest; l--)
        {
            k2.Mode = 4 | (history ? 2 : 0);
            k2.Iterations = 4;
            k2.Grid = _grid[l];
            k2.HistMul = 1f / (1 << (l - _finest));
            var k = k2;
            int level = l;
            Step(list, _ways.Select((w, d) =>
            {
                var hist = history ? w.Finest[_turn ^ 1] : pred[d];
                var r = From(d, level);
                return new Job(_patch, new[] { r[0], r[1], pred[d], hist }, w.Patches[level]!, _size[level], _grid[level], k);
            }).ToArray());
            Step(list, _ways.Select((w, d) =>
            {
                var r = From(d, level);
                var dense = level == _finest ? w.Finest[_turn] : w.Dense[level]!;
                return new Job(_densify, new[] { r[0], r[1], pred[d], pred[d], w.Patches[level]! }, dense, _size[level], _size[level], k);
            }).ToArray());
            pred = _ways.Select(w => level == _finest ? w.Finest[_turn] : w.Dense[level]!).ToArray();
            k2.Pred = _size[l];
            k2.PredPos = 2;
            k2.PredMul = 2;
        }
        if (_ways[0].Motion is not null)
            Step(list, _ways.Select(w => new Job(_expand, new[] { w.Finest[_turn] }, w.Motion!, _size[_finest], (_w, _h),
                                                 new Constants { Pred = _size[_finest], PredMul = 1 << _finest })).ToArray());

        foreach (var (resource, state) in _states)
            if (state != ResourceStates.Common) list.ResourceBarrierTransition(resource, state, ResourceStates.Common);
    }

    private struct Constants
    {
        public int Mode, Iterations, Range;
        public (int X, int Y) Grid;
        public (int W, int H) Pred;
        public float PredPos, PredMul, HistMul;
    }

    private void To(ID3D12GraphicsCommandList list, ID3D12Resource resource, ResourceStates state)
    {
        var now = _states.TryGetValue(resource, out var s) ? s : ResourceStates.Common;
        if (now == state) return;
        list.ResourceBarrierTransition(resource, now, state);
        _states[resource] = state;
    }

    // Independent passes: their barriers go before and after all of them, so the GPU runs them
    // side by side instead of draining between each.
    private unsafe void Step(ID3D12GraphicsCommandList list, params Job[] jobs)
    {
        var device = _bridge.Device;
        var cpu = _tables.GetCPUDescriptorHandleForHeapStart();
        var gpu = _tables.GetGPUDescriptorHandleForHeapStart();
        foreach (var job in jobs)
        {
            for (int i = 0; i < 5; i++) To(list, i < job.Reads.Length ? job.Reads[i] : job.Reads[0], ResourceStates.NonPixelShaderResource);
            To(list, job.Output, ResourceStates.UnorderedAccess);
        }
        uint* c = stackalloc uint[16];
        foreach (var job in jobs)
        {
            int first = (_slot * _passes + _pass++) * PerPass;
            for (int i = 0; i < 5; i++)
                device.CreateShaderResourceView(i < job.Reads.Length ? job.Reads[i] : job.Reads[0], null, cpu + (first + i) * (int)_descriptorSize);
            device.CreateUnorderedAccessView(job.Output, null, null, cpu + (first + 5) * (int)_descriptorSize);
            var k = job.K;
            c[0] = (uint)job.Read.W; c[1] = (uint)job.Read.H; c[2] = (uint)job.Write.W; c[3] = (uint)job.Write.H;
            c[4] = (uint)k.Grid.X; c[5] = (uint)k.Grid.Y; c[6] = (uint)k.Mode; c[7] = (uint)k.Iterations;
            c[8] = *(uint*)&k.PredPos; c[9] = *(uint*)&k.PredMul; c[10] = *(uint*)&k.HistMul; c[11] = (uint)k.Range;
            c[12] = (uint)Math.Max(1, k.Pred.W); c[13] = (uint)Math.Max(1, k.Pred.H); c[14] = 0; c[15] = 0;
            list.SetPipelineState(job.Pipeline);
            list.SetComputeRoot32BitConstants(0, 16, c, 0);
            list.SetComputeRootDescriptorTable(1, gpu + first * (int)_descriptorSize);
            list.SetComputeRootDescriptorTable(2, gpu + (first + 5) * (int)_descriptorSize);
            if (job.Pipeline == _patch) list.Dispatch((uint)job.Write.W, (uint)job.Write.H, 1);   // a group per patch
            else list.Dispatch((uint)Up(job.Write.W, 8), (uint)Up(job.Write.H, 8), 1);
        }
        // What was just written is read by the next step.
        foreach (var job in jobs) To(list, job.Output, ResourceStates.NonPixelShaderResource);
    }

    public void Dispose()
    {
        var all = new List<ID3D12Resource?>();
        all.AddRange(_prev); all.AddRange(_cur);
        foreach (var w in _ways)
        {
            all.AddRange(w.Patches); all.AddRange(w.Dense); all.AddRange(w.Finest);
            all.Add(w.Blocks); all.Add(w.Motion);
        }
        foreach (var r in all) r?.Dispose();
        _tables.Dispose();
        _expand.Dispose();
        _densify.Dispose();
        _patch.Dispose();
        _search.Dispose();
        _down.Dispose();
        _root.Dispose();
    }
}
