using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace RipsawStudio.Render;

/// <summary>
/// The colour pipeline, as pixel shaders on the 3D engine. It replaced the D3D11 video
/// processor for the preview: on Intel the video processor's Blt blocks the calling thread
/// for up to 15 ms now and then (measured on a UHD 770), long enough to miss the next
/// refresh - one dropped and one repeated frame every few seconds. Shaders never block the
/// CPU, and they give the same picture on every GPU, where the video processor's
/// brightness/contrast ranges were whatever each driver chose.
///
/// Three stages, each a full-screen triangle:
///   decode  - the card's YUV (or RGB) frame to a full-range RGB frame at native size, using
///             only the range and matrix settings. This is the "real" picture: frame
///             generation and screenshots work on it.
///   display - that frame scaled into the window, letterboxed, with brightness, contrast,
///             saturation and output range applied. Display-only, like before.
///   encode  - an RGB frame back to NV12 for the encoder (frame generation only), with the
///             same matrix and range as the decode, so a real frame survives the round trip.
/// </summary>
internal sealed class VideoShaders : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _decodeNv12, _decodeYuy2, _decodeRgb, _display, _encodeY, _encodeUV, _diff;
    private readonly ID3D11SamplerState _linear, _point;
    private readonly ID3D11Buffer _constants;

    [StructLayout(LayoutKind.Sequential)]
    private struct Constants
    {
        public float DestL, DestT, DestR, DestB;      // picture rectangle in target pixels
        public float BgR, BgG, BgB, BgA;
        public float SrcW, SrcH, TargetW, TargetH;
        public float Brightness, Contrast, Saturation, OutLimited;
        public float InFull, Bt709, ChromaShift, Pad;
    }

    private const string Source = @"
struct VSOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
VSOut VSMain(uint id : SV_VertexID)
{
    VSOut o;
    o.uv = float2((id << 1) & 2, id & 2);
    o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

cbuffer Params : register(b0)
{
    float4 Dest; float4 Background; float4 Sizes;
    float Brightness; float Contrast; float Saturation; float OutLimited;
    float InFull; float Bt709; float ChromaShift; float Pad;
};
Texture2D T0 : register(t0);
Texture2D T1 : register(t1);
SamplerState Linear : register(s0);
SamplerState Point : register(s1);

float3 YuvToRgb(float y, float2 c)
{
    if (InFull < 0.5) { y = (y - 16.0 / 255.0) * (255.0 / 219.0); c = (c - 128.0 / 255.0) * (255.0 / 224.0); }
    else c = c - 128.0 / 255.0;
    float3 rgb = Bt709 > 0.5
        ? float3(y + 1.5748 * c.y, y - 0.187324 * c.x - 0.468124 * c.y, y + 1.8556 * c.x)
        : float3(y + 1.402 * c.y, y - 0.344136 * c.x - 0.714136 * c.y, y + 1.772 * c.x);
    return saturate(rgb);
}

// NV12 / P010: luma plane in T0, interleaved chroma in T1 at half size. MPEG-2 chroma sits on
// the even luma columns, which is half a luma pixel left of where plain bilinear would read.
float4 PSDecodeNv12(VSOut i) : SV_TARGET
{
    float y = T0.SampleLevel(Point, i.uv, 0).r;
    float2 c = T1.SampleLevel(Linear, i.uv + float2(ChromaShift, 0), 0).rg;
    return float4(YuvToRgb(y, c), 1);
}

// YUY2 viewed as RGBA8 at half width: each texel is Y0 U Y1 V, chroma sited on Y0.
float4 PSDecodeYuy2(VSOut i) : SV_TARGET
{
    int x = (int)i.pos.x, row = (int)i.pos.y;
    int pair = x >> 1;
    float4 t = T0.Load(int3(pair, row, 0));
    float y = (x & 1) ? t.b : t.r;
    float2 c = t.ga;
    if (x & 1)
    {
        int next = min(pair + 1, (int)(Sizes.x * 0.5) - 1);
        c = (c + T0.Load(int3(next, row, 0)).ga) * 0.5;
    }
    return float4(YuvToRgb(y, c), 1);
}

float4 PSDecodeRgb(VSOut i) : SV_TARGET
{
    float3 rgb = T0.SampleLevel(Point, i.uv, 0).rgb;
    if (InFull < 0.5) rgb = saturate((rgb - 16.0 / 255.0) * (255.0 / 219.0));
    return float4(rgb, 1);
}

// Catmull-Rom in 9 bilinear taps: sharp like the video processor's scaler, no ringing halo
// worth worrying about at the factors a window uses.
float3 SampleBicubic(float2 uv, float2 size)
{
    float2 p = uv * size;
    float2 c = floor(p - 0.5) + 0.5;
    float2 f = p - c;
    float2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
    float2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
    float2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
    float2 w3 = f * f * (-0.5 + 0.5 * f);
    float2 w12 = w1 + w2;
    float2 o12 = w2 / w12;
    float2 t0 = (c - 1.0) / size, t3 = (c + 2.0) / size, t12 = (c + o12) / size;
    float3 r = 0;
    r += T0.SampleLevel(Linear, float2(t0.x,  t0.y),  0).rgb * w0.x  * w0.y;
    r += T0.SampleLevel(Linear, float2(t12.x, t0.y),  0).rgb * w12.x * w0.y;
    r += T0.SampleLevel(Linear, float2(t3.x,  t0.y),  0).rgb * w3.x  * w0.y;
    r += T0.SampleLevel(Linear, float2(t0.x,  t12.y), 0).rgb * w0.x  * w12.y;
    r += T0.SampleLevel(Linear, float2(t12.x, t12.y), 0).rgb * w12.x * w12.y;
    r += T0.SampleLevel(Linear, float2(t3.x,  t12.y), 0).rgb * w3.x  * w12.y;
    r += T0.SampleLevel(Linear, float2(t0.x,  t3.y),  0).rgb * w0.x  * w3.y;
    r += T0.SampleLevel(Linear, float2(t12.x, t3.y),  0).rgb * w12.x * w3.y;
    r += T0.SampleLevel(Linear, float2(t3.x,  t3.y),  0).rgb * w3.x  * w3.y;
    return saturate(r);
}

float4 PSDisplay(VSOut i) : SV_TARGET
{
    float2 p = i.pos.xy;
    if (p.x < Dest.x || p.y < Dest.y || p.x >= Dest.z || p.y >= Dest.w) return Background;
    float2 uv = (p - Dest.xy) / (Dest.zw - Dest.xy);
    float2 src = Sizes.xy;
    float2 scale = src / (Dest.zw - Dest.xy);
    float3 rgb;
    if (scale.x > 1.25 || scale.y > 1.25)
    {
        // Shrinking: average a 2x2 grid of bilinear taps across the pixel's footprint, so
        // fine detail does not alias into shimmer.
        float2 d = scale * 0.25 / src;
        rgb = (T0.SampleLevel(Linear, uv + float2(-d.x, -d.y), 0).rgb + T0.SampleLevel(Linear, uv + float2(d.x, -d.y), 0).rgb +
               T0.SampleLevel(Linear, uv + float2(-d.x,  d.y), 0).rgb + T0.SampleLevel(Linear, uv + float2(d.x,  d.y), 0).rgb) * 0.25;
    }
    else if (abs(scale.x - 1.0) < 0.001 && abs(scale.y - 1.0) < 0.001)
        rgb = T0.SampleLevel(Point, uv, 0).rgb;
    else
        rgb = SampleBicubic(uv, src);

    float luma = dot(rgb, float3(0.2126, 0.7152, 0.0722));
    rgb = luma + (rgb - luma) * Saturation;
    rgb = (rgb - 0.5) * Contrast + 0.5 + Brightness;
    rgb = saturate(rgb);
    if (OutLimited > 0.5) rgb = rgb * (219.0 / 255.0) + 16.0 / 255.0;
    return float4(rgb, 1);
}

float3 RgbToYuv(float3 rgb)
{
    float y, cb, cr;
    if (Bt709 > 0.5) { y = dot(rgb, float3(0.2126, 0.7152, 0.0722)); cb = (rgb.b - y) / 1.8556; cr = (rgb.r - y) / 1.5748; }
    else             { y = dot(rgb, float3(0.299, 0.587, 0.114));   cb = (rgb.b - y) / 1.772;  cr = (rgb.r - y) / 1.402; }
    if (InFull < 0.5) return float3(y * (219.0 / 255.0) + 16.0 / 255.0, float2(cb, cr) * (224.0 / 255.0) + 128.0 / 255.0);
    return float3(y, float2(cb, cr) + 128.0 / 255.0);
}

float PSEncodeY(VSOut i) : SV_TARGET { return RgbToYuv(T0.SampleLevel(Point, i.uv, 0).rgb).x; }

// One chroma sample per 2x2 block, sited on the even column and between the two rows.
float2 PSEncodeUV(VSOut i) : SV_TARGET
{
    float2 uv = float2((i.pos.x * 2.0 - 0.5) / Sizes.x, (i.pos.y * 2.0) / Sizes.y);
    return RgbToYuv(T0.SampleLevel(Linear, uv, 0).rgb).yz;
}

// Largest colour difference between two frames over each 8x8 block: zero when the source
// repeated a frame (a 30 fps game in a 60 Hz signal), so frame generation can skip it.
float PSDiff(VSOut i) : SV_TARGET
{
    int2 o = int2(i.pos.xy) * 8;
    float d = 0;
    [unroll] for (int y = 0; y < 8; y++)
        [unroll] for (int x = 0; x < 8; x++)
        {
            int3 p = int3(min(o + int2(x, y), int2(Sizes.xy) - 1), 0);
            float3 e = abs(T0.Load(p).rgb - T1.Load(p).rgb);
            d = max(d, max(e.r, max(e.g, e.b)));
        }
    return d;
}
";

    public VideoShaders(ID3D11Device device, ID3D11DeviceContext context)
    {
        _device = device;
        _context = context;
        _vs = device.CreateVertexShader(Compiler.Compile(Source, "VSMain", "VideoShaders", "vs_4_0").Span);
        ID3D11PixelShader Ps(string entry) => device.CreatePixelShader(Compiler.Compile(Source, entry, "VideoShaders", "ps_4_0").Span);
        _decodeNv12 = Ps("PSDecodeNv12");
        _decodeYuy2 = Ps("PSDecodeYuy2");
        _decodeRgb = Ps("PSDecodeRgb");
        _display = Ps("PSDisplay");
        _encodeY = Ps("PSEncodeY");
        _encodeUV = Ps("PSEncodeUV");
        _diff = Ps("PSDiff");

        SamplerDescription Sampler(Filter filter) => new()
        {
            Filter = filter,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunction.Never,
            MaxLOD = float.MaxValue,
        };
        _linear = device.CreateSamplerState(Sampler(Filter.MinMagMipLinear));
        _point = device.CreateSamplerState(Sampler(Filter.MinMagMipPoint));
        _constants = device.CreateBuffer(new BufferDescription
        {
            ByteWidth = (uint)Marshal.SizeOf<Constants>(),
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ConstantBuffer,
            CPUAccessFlags = CpuAccessFlags.Write,
        });
    }

    /// <summary>The colour interpretation the decode and encode share.</summary>
    public readonly record struct Colour(bool InputFullRange, bool Bt709);

    public static Colour Resolve(PictureSettings picture, int height, bool rgbSource, bool sourceTaggedFull)
    {
        bool full = picture.Range switch
        {
            RangeMode.Expand => false,
            RangeMode.Compress => true,
            _ => rgbSource || sourceTaggedFull,
        };
        bool bt709 = picture.Matrix switch
        {
            ColorMatrix.Bt709 => true,
            ColorMatrix.Bt601 => false,
            _ => height >= 720,
        };
        return new Colour(full, bt709);
    }

    private void Upload(in Constants c)
    {
        var map = _context.Map(_constants, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        unsafe { *(Constants*)map.DataPointer = c; }
        _context.Unmap(_constants, 0);
    }

    private void Draw(ID3D11PixelShader ps, ID3D11RenderTargetView target, int width, int height,
                      ID3D11ShaderResourceView t0, ID3D11ShaderResourceView? t1 = null)
    {
        _context.OMSetRenderTargets(target);
        _context.RSSetViewport(0, 0, width, height);
        _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _context.VSSetShader(_vs);
        _context.PSSetShader(ps);
        _context.PSSetShaderResource(0, t0);
        if (t1 is not null) _context.PSSetShaderResource(1, t1);
        _context.PSSetSampler(0, _linear);
        _context.PSSetSampler(1, _point);
        _context.PSSetConstantBuffer(0, _constants);
        _context.Draw(3, 0);
        // Unbound so the same texture can be a render target in the next pass.
        _context.PSSetShaderResource(0, (ID3D11ShaderResourceView?)null!);
        if (t1 is not null) _context.PSSetShaderResource(1, (ID3D11ShaderResourceView?)null!);
        _context.OMSetRenderTargets((ID3D11RenderTargetView?)null!);
    }

    public enum InputKind { Nv12, Yuy2, Rgb }

    /// <summary>Card frame to full-range RGB, same size.</summary>
    public void Decode(InputKind kind, ID3D11ShaderResourceView plane0, ID3D11ShaderResourceView? plane1,
                       int width, int height, Colour colour, ID3D11RenderTargetView target)
    {
        Upload(new Constants
        {
            SrcW = width, SrcH = height, TargetW = width, TargetH = height,
            InFull = colour.InputFullRange ? 1 : 0,
            Bt709 = colour.Bt709 ? 1 : 0,
            ChromaShift = 0.5f / width,
        });
        var ps = kind switch { InputKind.Nv12 => _decodeNv12, InputKind.Yuy2 => _decodeYuy2, _ => _decodeRgb };
        Draw(ps, target, width, height, plane0, plane1);
    }

    /// <summary>RGB frame into the window: scaled into <paramref name="dest"/>, adjusted, letterboxed.</summary>
    public void Display(ID3D11ShaderResourceView frame, int frameWidth, int frameHeight,
                        ID3D11RenderTargetView target, int targetWidth, int targetHeight,
                        Vortice.RawRect dest, Vortice.Mathematics.Color4 background, PictureSettings picture)
    {
        Upload(new Constants
        {
            DestL = dest.Left, DestT = dest.Top, DestR = dest.Right, DestB = dest.Bottom,
            BgR = background.R, BgG = background.G, BgB = background.B, BgA = 1,
            SrcW = frameWidth, SrcH = frameHeight, TargetW = targetWidth, TargetH = targetHeight,
            // Slider ends: +/-0.25 of full scale for brightness (64 levels), 0..2x for the others.
            Brightness = Math.Clamp(picture.Brightness, -1f, 1f) * 0.25f,
            Contrast = Math.Clamp(picture.Contrast, 0f, 2f),
            Saturation = Math.Clamp(picture.Saturation, 0f, 2f),
            OutLimited = picture.Range == RangeMode.Compress ? 1 : 0,
        });
        Draw(_display, target, targetWidth, targetHeight, frame);
    }

    /// <summary>RGB frame to the two planes of an NV12 texture.</summary>
    public void EncodeNv12(ID3D11ShaderResourceView frame, int width, int height, Colour colour,
                           ID3D11RenderTargetView lumaTarget, ID3D11RenderTargetView chromaTarget)
    {
        Upload(new Constants
        {
            SrcW = width, SrcH = height, TargetW = width, TargetH = height,
            InFull = colour.InputFullRange ? 1 : 0,
            Bt709 = colour.Bt709 ? 1 : 0,
        });
        Draw(_encodeY, lumaTarget, width, height, frame);
        Draw(_encodeUV, chromaTarget, width / 2, height / 2, frame);
    }

    /// <summary>Per 8x8 block, the largest difference between two same-size frames, into an R8 target of size (w+7)/8 x (h+7)/8.</summary>
    public void Diff(ID3D11ShaderResourceView a, ID3D11ShaderResourceView b, int width, int height, ID3D11RenderTargetView target)
    {
        Upload(new Constants { SrcW = width, SrcH = height });
        Draw(_diff, target, (width + 7) / 8, (height + 7) / 8, a, b);
    }

    public void Dispose()
    {
        _diff.Dispose();
        _constants.Dispose();
        _linear.Dispose();
        _point.Dispose();
        _encodeUV.Dispose();
        _encodeY.Dispose();
        _display.Dispose();
        _decodeRgb.Dispose();
        _decodeYuy2.Dispose();
        _decodeNv12.Dispose();
        _vs.Dispose();
    }
}
