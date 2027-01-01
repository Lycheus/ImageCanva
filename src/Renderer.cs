// Direct3D 11 renderer: flip-model swap chain, one frame of latency, one draw list per frame.
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace ImageCanvas
{
    enum Ps { Image, Ui, Solid, Grid, Cubic, Lanczos, Mitchell, LanczosLimited, Trilinear, Area }

    enum Upscale { Auto = 0, Nearest = 1, Bilinear = 2, Mitchell = 3, Bicubic = 4, Lanczos = 5, LanczosLimited = 6 }
    enum Downscale { Auto = 0, Trilinear = 1, Area = 2 }

    [StructLayout(LayoutKind.Sequential)]
    struct Vtx { public float x, y, u, v, r, g, b, a, e0, e1, e2, e3; }

    [StructLayout(LayoutKind.Sequential)] struct TexDesc { public uint w, h, mips, array, format, samples, quality, usage, bind, cpu, misc; }
    [StructLayout(LayoutKind.Sequential)] unsafe struct SubData { public void* mem; public uint pitch, slice; }

    struct Color4
    {
        public float r, g, b, a;
        // Stored premultiplied, which is what the blend state expects.
        public Color4(int rgb, float alpha)
        {
            r = ((rgb >> 16) & 255) / 255f * alpha; g = ((rgb >> 8) & 255) / 255f * alpha; b = (rgb & 255) / 255f * alpha; a = alpha;
        }
        public static Color4 White(float alpha) { return new Color4(0xFFFFFF, alpha); }
    }

    sealed unsafe partial class Renderer
    {
        struct Cmd { public Ps ps; public IntPtr srv; public int first, count; }

        static readonly Guid IID_DXGIDevice1 = new Guid("77db970f-6276-48ba-ba28-070143b4392c");
        static readonly Guid IID_DXGIFactory2 = new Guid("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
        static readonly Guid IID_SwapChain2 = new Guid("a8be2ac4-199f-4946-b331-79599fb98de7");
        static readonly Guid IID_Texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        const uint SwapFlags = 64; // FRAME_LATENCY_WAITABLE_OBJECT
        public const uint BGRA8 = 87;

        public void* device;
        void* ctx, swap, rtv, vs, layout, vb, cb, sampler, blend, raster;
        void*[] ps = new void*[Entries.Length - 1];
        IntPtr waitable;
        bool frameReady;
        int vbCap;
        Vtx[] verts = new Vtx[6 * 512];
        Cmd[] cmds = new Cmd[512];
        int nv, nc;
        readonly float[] consts = new float[8];

        public int Width, Height;
        public long VramBudget;
        public string AdapterName = "";

        const string Hlsl = @"
cbuffer C : register(b0) { float4 vp; float4 grid; }; // vp.w = the Upscale setting
struct V { float2 p : POSITION; float2 uv : TEXCOORD0; float4 c : COLOR0; float4 e : TEXCOORD1; };
struct P { float4 p : SV_POSITION; float2 uv : TEXCOORD0; float4 c : COLOR0; nointerpolation float4 e : TEXCOORD1; };
Texture2D t : register(t0); SamplerState s : register(s0);
P vsMain(V i) { P o; o.p = float4(i.p.x * vp.x - 1, 1 - i.p.y * vp.y, 0, 1); o.uv = i.uv; o.c = i.c; o.e = i.e; return o; }

// Puts transparent images on a checkerboard and applies the fade.
float4 finish(P i, float4 c) {
  if (i.e.w > 0) {
    float2 q = floor((i.p.xy - grid.xy) / (8 * vp.z));
    c += (1 - c.a) * float4((frac((q.x + q.y) * .5) < .25 ? .32 : .40).xxx, 1);
  }
  return c * i.c.a;
}

// e.xy = texture size, e.z = screen pixels per texel, e.w = 1 when the image has transparency
float4 psImage(P i) : SV_Target {
  float k = i.e.z; float4 c;
  if (k < 1) {
    // Four taps spread over the pixel, one mip sharper than usual: crisp and shimmer-free when zoomed out.
    float w = saturate((1 - k) * 2), lod = max(0, -log2(k) - 1);
    float2 dx = ddx(i.uv) * w, dy = ddy(i.uv) * w;
    c = 0.25 * (t.SampleLevel(s, i.uv + dx * .125 + dy * .375, lod) + t.SampleLevel(s, i.uv - dx * .125 - dy * .375, lod)
              + t.SampleLevel(s, i.uv + dx * .375 - dy * .125, lod) + t.SampleLevel(s, i.uv - dx * .375 + dy * .125, lod));
  } else {
    // sharp = 1 is bilinear, sharp = k gives clean, anti-aliased pixel blocks.
    // Automatic is bilinear up to about 200% and turns into pixel blocks by 400%.
    float sharp = vp.w == 0 ? lerp(1, k, smoothstep(2, 4, k)) : vp.w == 1 ? k : 1;
    float2 f = i.uv * i.e.xy - .5, b = floor(f);
    c = t.SampleLevel(s, (b + saturate((f - b - .5) * sharp + .5) + .5) / i.e.xy, 0);
  }
  return finish(i, c);
}

float4 psTrilinear(P i) : SV_Target {
  return finish(i, t.SampleLevel(s, i.uv, -log2(i.e.z)));
}

// Exact average over a footprint of at most two texels per axis, which overlaps at most three cells.
float4 coverExact(float2 uv, int2 size, float span) {
  float2 start = uv * size - span * .5;
  int2 base = int2(floor(start));
  float2 a = min(span, 1 - frac(start)), c = max(0, span - a - 1), b = span - a - c;
  float3 x = float3(a.x, b.x, c.x), y = float3(a.y, b.y, c.y);
  float4 total = 0;
  [unroll] for (int v = 0; v < 3; v++) {
    float4 row = 0;
    [unroll] for (int u = 0; u < 3; u++) row += x[u] * t.Load(int3(clamp(base + int2(u, v), 0, size - 1), 0));
    total += y[v] * row;
  }
  return total / (span * span);
}
// The same for one to four texels of a mip level. The five cells are read as two linear pairs and a single.
float4 cover(float2 uv, int2 full, int level, float span) {
  float2 size = max(full >> level, 1), start = uv * size - span * .5, b = floor(start), f = start - b, e = f + span;
  float2 w0 = 1 - f, w1 = saturate(e - 1), w2 = saturate(e - 2), w3 = saturate(e - 3), w4 = saturate(e - 4);
  float2 weight[3] = { w0 + w1, w2 + w3, w4 };
  float2 at[3] = { b + .5 + w1 / (w0 + w1), b + 2.5 + w3 / max(w2 + w3, 1e-5), b + 4.5 };
  float4 total = 0;
  [unroll] for (int v = 0; v < 3; v++)
    [unroll] for (int u = 0; u < 3; u++)
      total += weight[u].x * weight[v].y * t.SampleLevel(s, float2(at[u].x, at[v].y) / size, level);
  return total / (span * span);
}
// Exact down to 50 %. Below that two neighbouring mip levels are blended, so sharpness changes evenly while zooming.
// At extreme reductions the footprint stops at the one-texel gutter of the last mip.
float4 psArea(P i) : SV_Target {
  uint w, h, levels;
  t.GetDimensions(0, w, h, levels);
  int2 size = int2(w, h);
  float ratio = 1 / i.e.z; // source pixels per screen pixel
  if (ratio <= 2) return finish(i, coverExact(i.uv, size, ratio));
  int fine = clamp((int)ceil(log2(ratio)) - 2, 0, (int)levels - 2);
  float span = min(4, ratio / (1 << fine));
  return finish(i, lerp(cover(i.uv, size, fine, span), cover(i.uv, size, fine + 1, span * .5), saturate(span * .5 - 1)));
}

// Reads one texel exactly. Every tile carries enough of its neighbours for the widest filter below.
float4 texel(float2 p, float2 size) { return t.Load(int3(clamp(p, 0, size - 1), 0)); }
// Sharp filters overshoot at hard edges; colours have to stay valid, also relative to the transparency.
float4 valid(float4 c) { c = saturate(c); c.rgb = min(c.rgb, c.a); return c; }

// Bicubic (Catmull-Rom), 4 x 4 texels
float4 cubicWeights(float x) {
  float x2 = x * x, x3 = x2 * x;
  return float4(-x3 + 2 * x2 - x, 3 * x3 - 5 * x2 + 2, -3 * x3 + 4 * x2 + x, x3 - x2) * .5;
}
// Mitchell-Netravali with B = C = 1/3. The four samples are within two texels.
float mitchell(float x) {
  if (x < 1) return ((21*x - 36)*x*x + 16)/18;
  return (((-7*x + 36)*x - 60)*x + 32)/18;
}
float4 mitchellWeights(float x) {
  return float4(mitchell(x+1), mitchell(x), mitchell(1-x), mitchell(2-x));
}
float4 filter4(P i, float2 b, float4 x, float4 y) {
  float4 c = 0;
  [unroll] for (int v = 0; v < 4; v++) {
    float4 row = 0;
    [unroll] for (int h = 0; h < 4; h++) row += x[h] * texel(b + float2(h - 1, v - 1), i.e.xy);
    c += y[v] * row;
  }
  return finish(i, valid(c));
}
float4 psCubic(P i) : SV_Target {
  float2 f = i.uv * i.e.xy - .5, b = floor(f);
  return filter4(i, b, cubicWeights(f.x - b.x), cubicWeights(f.y - b.y));
}
float4 psMitchell(P i) : SV_Target {
  float2 f = i.uv * i.e.xy - .5, b = floor(f);
  return filter4(i, b, mitchellWeights(f.x - b.x), mitchellWeights(f.y - b.y));
}

// Lanczos with three lobes, 6 x 6 texels
float3 lanczos(float3 x) {
  x = max(abs(x), 1e-4) * 3.14159265;
  return 3 * sin(x) * sin(x / 3) / (x * x);
}
float4 filterLanczos(P i, bool limited) {
  float2 f = i.uv * i.e.xy - .5, b = floor(f), d = f - b;
  float x[6], y[6]; float2 sum = 0; float4 c = 0, low = 1, high = 0;
  float3 xl = lanczos(d.x + float3(2, 1, 0)), xr = lanczos(d.x - float3(1, 2, 3));
  float3 yl = lanczos(d.y + float3(2, 1, 0)), yr = lanczos(d.y - float3(1, 2, 3));
  [unroll] for (int n = 0; n < 3; n++) { x[n] = xl[n]; x[n + 3] = xr[n]; y[n] = yl[n]; y[n + 3] = yr[n]; }
  sum = float2(dot(xl + xr, 1), dot(yl + yr, 1));
  [unroll] for (int v = 0; v < 6; v++) {
    float4 row = 0;
    [unroll] for (int h = 0; h < 6; h++) {
      float4 p = texel(b + float2(h - 2, v - 2), i.e.xy);
      // Reuse the central 2x2 texels to bound ringing without any extra loads.
      if (limited && v >= 2 && v <= 3 && h >= 2 && h <= 3) {
        low = min(low, p); high = max(high, p);
      }
      row += x[h] * p;
    }
    c += y[v] * row;
  }
  c /= sum.x * sum.y;
  return finish(i, valid(limited ? clamp(c, low, high) : c));
}
float4 psLanczos(P i) : SV_Target { return filterLanczos(i, false); }
float4 psLanczosLimited(P i) : SV_Target { return filterLanczos(i, true); }
float4 psUi(P i) : SV_Target { return t.SampleLevel(s, i.uv, 0) * i.c; }
float4 psSolid(P i) : SV_Target { return i.c; }
float dots(float2 p, float st, float r) { float2 q = abs(frac(p / st + .5) - .5) * st; return saturate(r + .5 - length(q)); }
float4 psGrid(P i) : SV_Target {
  float2 p = i.p.xy - grid.xy;
  float d = max(dots(p, grid.z * 4, 1.1 * vp.z), dots(p, grid.z, 1.1 * vp.z) * grid.w);
  return float4(lerp(float3(.110, .110, .118), float3(.235, .235, .255), d), 1);
}";

        // The slow part of starting up (the graphics driver loads here). Works on any thread.
        public void CreateDevice()
        {
            int* levels = stackalloc int[3]; levels[0] = 0xb000; levels[1] = 0xa100; levels[2] = 0xa000;
            void* d, c; int fl;
            int hr = Win.D3D11CreateDevice(null, 1, IntPtr.Zero, 0x20, levels, 3, 7, &d, &fl, &c);
            if (hr < 0) hr = Win.D3D11CreateDevice(null, 5, IntPtr.Zero, 0x20, levels, 3, 7, &d, &fl, &c); // software fallback
            Com.Check(hr, "Creating the Direct3D device");
            device = d; ctx = c;
        }

        public void Create(IntPtr hwnd, int w, int h)
        {
            Width = Math.Max(1, w); Height = Math.Max(1, h);
            if (device == null) CreateDevice();
            void* dxgi = Com.Query(device, IID_DXGIDevice1), adapter = null, factory = null, sc = null;
            if (dxgi == null) throw new Exception("The device does not support DXGI.");
            try
            {
                Com.Check(Com.Call(dxgi, 7, &adapter), "GetAdapter");
                byte* desc = stackalloc byte[304];
                Com.Check(Com.Call(adapter, 8, desc), "GetDesc");
                AdapterName = new string((char*)desc);
                long dedicated = *(long*)(desc + 272), shared = *(long*)(desc + 288);
                VramBudget = dedicated >= (1L << 30) ? dedicated / 2 : Math.Max(512L << 20, Math.Min(2L << 30, shared / 4));

                Guid iid = IID_DXGIFactory2;
                Com.Check(Com.Call(adapter, 6, &iid, &factory), "GetParent");
                uint* sd = stackalloc uint[12];
                sd[0] = (uint)Width; sd[1] = (uint)Height; sd[2] = BGRA8; sd[3] = 0; sd[4] = 1; sd[5] = 0;
                sd[6] = 0x20; sd[7] = 2; sd[8] = 1; sd[9] = 4; sd[10] = 0; sd[11] = SwapFlags;
                Com.Check(Com.Call(factory, 15, device, (void*)hwnd, sd, null, null, &sc), "Creating the swap chain");
                Com.Call(factory, 8, (void*)hwnd, (void*)3);
                swap = Com.Query(sc, IID_SwapChain2);
                if (swap == null) throw new Exception("The swap chain does not support frame latency control.");
            }
            finally { Com.Release(sc); Com.Release(factory); Com.Release(adapter); Com.Release(dxgi); }
            Com.Call(swap, 31, (void*)1);
            waitable = (IntPtr)Com.Call(swap, 33);
            frameReady = false;
            Com.Check(CreateTarget(), "Creating the render target");
            CreatePipeline();
        }

        long CreateTarget()
        {
            Guid iid = IID_Texture2D; void* back; void* v;
            long hr = Com.Call(swap, 9, null, &iid, &back);
            if (!Com.Ok(hr)) return hr;
            hr = Com.Call(device, 9, back, null, &v);
            Com.Release(back);
            if (Com.Ok(hr)) rtv = v;
            return hr;
        }

        // Pixel entries in the order of Ps, then the shared vertex shader.
        static readonly string[] Entries = { "psImage", "psUi", "psSolid", "psGrid", "psCubic", "psLanczos",
            "psMitchell", "psLanczosLimited", "psTrilinear", "psArea", "vsMain" };
        const int Basic = 4; // the first ones are needed for the first picture, the others are optional filters
        static readonly IntPtr[] blobs = new IntPtr[Entries.Length];

        // Needs no device, so it runs on worker threads while the device is still being created. Safe to call twice.
        public static void CompileShaders()
        {
            lock (blobs)
                if (blobs[0] == IntPtr.Zero)
                    System.Threading.Tasks.Parallel.For(0, Basic + 1, delegate(int i)
                    {
                        int at = i < Basic ? i : Entries.Length - 1;
                        blobs[at] = (IntPtr)Compile(Entries[at], i < Basic ? "ps_4_0" : "vs_4_0");
                    });
        }

        // The optional filters take longer to compile than everything else together. They are prepared after the
        // first picture, one by one, so they do not delay the start on PCs with few processor cores.
        public static void CompileFilters()
        {
            lock (Entries)
                for (int i = Basic; i < Entries.Length - 1; i++)
                    if (blobs[i] == IntPtr.Zero) System.Threading.Volatile.Write(ref blobs[i], (IntPtr)Compile(Entries[i], "ps_4_0"));
        }

        // Returns the wanted shader, or the basic one during the first moments when a filter is not compiled yet.
        public Ps Available(Ps want)
        {
            int i = (int)want;
            if (device == null || ps[i] != null) return want;
            void* code = (void*)System.Threading.Volatile.Read(ref blobs[i]); void* o;
            if (code == null || !Com.Ok(Com.Call(device, 15, (void*)Com.Call(code, 3), (void*)Com.Call(code, 4), null, &o))) return Ps.Image;
            ps[i] = o; return want;
        }

        static void* Compile(string entry, string target)
        {
            byte[] src = Encoding.ASCII.GetBytes(Hlsl); void* code, err;
            fixed (byte* p = src)
                if (Win.D3DCompile(p, (IntPtr)src.Length, null, null, null, entry, target, 0x8000, 0, &code, &err) < 0)
                    throw new Exception("Shader " + entry + ": " + (err == null ? "?" : Marshal.PtrToStringAnsi((IntPtr)Com.Call(err, 3))));
            return code;
        }

        void CreatePipeline()
        {
            void* o;
            CompileShaders();
            void* code = (void*)blobs[Entries.Length - 1];
            void* bytes = (void*)Com.Call(code, 3); void* size = (void*)Com.Call(code, 4);
            Com.Check(Com.Call(device, 12, bytes, size, null, &o), "CreateVertexShader"); vs = o;
            fixed (byte* pos = Encoding.ASCII.GetBytes("POSITION\0"), tex = Encoding.ASCII.GetBytes("TEXCOORD\0"), col = Encoding.ASCII.GetBytes("COLOR\0"))
            {
                byte* el = stackalloc byte[32 * 4];
                Element(el, pos, 0, 16, 0); Element(el + 32, tex, 0, 16, 8); Element(el + 64, col, 0, 2, 16); Element(el + 96, tex, 1, 2, 32);
                Com.Check(Com.Call(device, 11, el, (void*)4, bytes, size, &o), "CreateInputLayout"); layout = o;
            }
            for (int i = 0; i < Basic; i++)
            {
                code = (void*)blobs[i];
                Com.Check(Com.Call(device, 15, (void*)Com.Call(code, 3), (void*)Com.Call(code, 4), null, &o), "CreatePixelShader");
                ps[i] = o;
            }
            uint* bd = stackalloc uint[6];
            bd[0] = 32; bd[1] = 2; bd[2] = 4; bd[3] = 0x10000; bd[4] = 0; bd[5] = 0;
            Com.Check(Com.Call(device, 3, bd, null, &o), "CreateBuffer"); cb = o;

            uint* sm = stackalloc uint[13]; for (int i = 0; i < 13; i++) sm[i] = 0;
            sm[0] = 0x15; sm[1] = sm[2] = sm[3] = 3; sm[5] = 1; sm[6] = 1; *(float*)(sm + 12) = float.MaxValue;
            Com.Check(Com.Call(device, 23, sm, &o), "CreateSamplerState"); sampler = o;

            uint* bl = stackalloc uint[66]; for (int i = 0; i < 66; i++) bl[i] = 0;
            for (int i = 0; i < 8; i++) { uint* t = bl + 2 + i * 8; t[0] = i == 0 ? 1u : 0u; t[1] = 2; t[2] = 6; t[3] = 1; t[4] = 2; t[5] = 6; t[6] = 1; t[7] = 15; }
            Com.Check(Com.Call(device, 20, bl, &o), "CreateBlendState"); blend = o;

            uint* rs = stackalloc uint[10]; for (int i = 0; i < 10; i++) rs[i] = 0;
            rs[0] = 3; rs[1] = 1; rs[6] = 1;
            Com.Check(Com.Call(device, 22, rs, &o), "CreateRasterizerState"); raster = o;
        }

        static void Element(byte* e, byte* name, uint index, uint fmt, uint offset)
        {
            *(byte**)e = name; uint* u = (uint*)(e + 8);
            u[0] = index; u[1] = fmt; u[2] = 0; u[3] = offset; u[4] = 0; u[5] = 0;
        }

        // Safe to call from any thread: only the device is touched, never the immediate context.
        public static IntPtr CreateTexture(void* dev, int w, int h, int mips, SubData* data)
        {
            TexDesc d = new TexDesc();
            d.w = (uint)w; d.h = (uint)h; d.mips = (uint)mips; d.array = 1; d.format = BGRA8; d.samples = 1; d.usage = 1; d.bind = 8;
            void* tex; void* srv;
            Com.Check(Com.Call(dev, 5, &d, data, &tex), "CreateTexture2D");
            long hr = Com.Call(dev, 7, tex, null, &srv);
            Com.Release(tex);
            Com.Check(hr, "CreateShaderResourceView");
            return (IntPtr)srv;
        }

        // A monitor change can report a lost device during resize, before Present.
        // In that case the caller must recreate the device before drawing again.
        public bool Resize(int w, int h)
        {
            w = Math.Max(1, w); h = Math.Max(1, h);
            if (w == Width && h == Height && rtv != null) return true;
            Com.Call(ctx, 33, null, null, null);
            Com.Release(ref rtv);
            long hr = Com.Call(swap, 13, null, (void*)w, (void*)h, null, (void*)SwapFlags);
            if (Com.Ok(hr)) hr = CreateTarget();
            switch ((uint)hr)
            {
                case 0x887A0005: // DXGI_ERROR_DEVICE_REMOVED
                case 0x887A0006: // DXGI_ERROR_DEVICE_HUNG
                case 0x887A0007: // DXGI_ERROR_DEVICE_RESET
                case 0x887A0020: // DXGI_ERROR_DRIVER_INTERNAL_ERROR
                    return false;
            }
            Com.Check(hr, "Resizing the render target");
            Width = w; Height = h;
            return true;
        }

        public void Begin() { nv = 0; nc = 0; }

        public Upscale Filter;
        public Downscale ReductionFilter;

        // Choose once per image. The common path and temporary enlarged previews
        // don't pay for any of the wider kernels.
        public Ps ImageShader(bool native, float texel)
        {
            if (texel < 1)
            {
                if (ReductionFilter == Downscale.Trilinear) return Ps.Trilinear;
                if (ReductionFilter == Downscale.Area) return Ps.Area;
            }
            else if (native && texel > 1)
            {
                switch (Filter)
                {
                    case Upscale.Mitchell: return Ps.Mitchell;
                    case Upscale.Bicubic: return Ps.Cubic;
                    case Upscale.Lanczos: return Ps.Lanczos;
                    case Upscale.LanczosLimited: return Ps.LanczosLimited;
                }
            }
            return Ps.Image;
        }

        public void SetView(float originX, float originY, float step, float fade, float ui)
        {
            consts[0] = 2f / Width; consts[1] = 2f / Height; consts[2] = ui; consts[3] = (float)Filter;
            consts[4] = originX; consts[5] = originY; consts[6] = step; consts[7] = fade;
        }

        // General quad; (ua,va)..(ud,vd) are the texture coordinates of the TL, TR, BL and BR corners.
        public void Quad(Ps shader, IntPtr srv, float x0, float y0, float x1, float y1,
            float ua, float va, float ub, float vb_, float uc, float vc, float ud, float vd, Color4 c, float e0, float e1, float e2, float e3)
        {
            if (nv + 6 > verts.Length) Array.Resize(ref verts, verts.Length * 2);
            if (nc > 0 && cmds[nc - 1].ps == shader && cmds[nc - 1].srv == srv) cmds[nc - 1].count += 6;
            else
            {
                if (nc == cmds.Length) Array.Resize(ref cmds, nc * 2);
                cmds[nc].ps = shader; cmds[nc].srv = srv; cmds[nc].first = nv; cmds[nc].count = 6; nc++;
            }
            Vtx t; t.r = c.r; t.g = c.g; t.b = c.b; t.a = c.a; t.e0 = e0; t.e1 = e1; t.e2 = e2; t.e3 = e3;
            t.x = x0; t.y = y0; t.u = ua; t.v = va; verts[nv] = t;
            t.x = x1; t.u = ub; t.v = vb_; verts[nv + 1] = t; verts[nv + 4] = t;
            t.x = x0; t.y = y1; t.u = uc; t.v = vc; verts[nv + 2] = t; verts[nv + 3] = t;
            t.x = x1; t.u = ud; t.v = vd; verts[nv + 5] = t;
            nv += 6;
        }
        public void Solid(double x0, double y0, double x1, double y1, Color4 c)
        {
            Quad(Ps.Solid, IntPtr.Zero, (float)x0, (float)y0, (float)x1, (float)y1, 0, 0, 0, 0, 0, 0, 0, 0, c, 0, 0, 0, 0);
        }
        public void Outline(double x0, double y0, double x1, double y1, double t, Color4 c)
        {
            Solid(x0, y0, x1, y0 + t, c); Solid(x0, y1 - t, x1, y1, c); Solid(x0, y0 + t, x0 + t, y1 - t, c); Solid(x1 - t, y0 + t, x1, y1 - t, c);
        }
        public void Sprite(IntPtr srv, float x, float y, float w, float h, float u0, float v0, float u1, float v1, Color4 c)
        {
            Quad(Ps.Ui, srv, x, y, x + w, y + h, u0, v0, u1, v0, u0, v1, u1, v1, c, 0, 0, 0, 0);
        }

        // Blocks until the display is ready for another frame, so input is sampled as late as possible.
        public void WaitForFrame()
        {
            if (!frameReady) { Win.WaitForSingleObjectEx(waitable, 100, false); frameReady = true; }
        }

        bool Submit()
        {
            byte* map = stackalloc byte[16];
            if (nv > vbCap)
            {
                Com.Release(ref vb); vbCap = verts.Length;
                uint* bd = stackalloc uint[6]; void* o;
                bd[0] = (uint)(vbCap * sizeof(Vtx)); bd[1] = 2; bd[2] = 1; bd[3] = 0x10000; bd[4] = 0; bd[5] = 0;
                if (!Com.Ok(Com.Call(device, 3, bd, null, &o))) { vbCap = 0; return false; }
                vb = o;
            }
            if (!Com.Ok(Com.Call(ctx, 14, vb, null, (void*)4, null, map))) return false;
            fixed (Vtx* p = verts) Win.RtlMoveMemory(*(void**)map, p, (IntPtr)(nv * sizeof(Vtx)));
            Com.Call(ctx, 15, vb, null);
            if (!Com.Ok(Com.Call(ctx, 14, cb, null, (void*)4, null, map))) return false;
            Marshal.Copy(consts, 0, *(IntPtr*)map, 8);
            Com.Call(ctx, 15, cb, null);

            void* t = rtv; Com.Call(ctx, 33, (void*)1, &t, null);
            float* vp = stackalloc float[6]; vp[0] = vp[1] = 0; vp[2] = Width; vp[3] = Height; vp[4] = 0; vp[5] = 1;
            Com.Call(ctx, 44, (void*)1, vp);
            Com.Call(ctx, 43, raster);
            Com.Call(ctx, 35, blend, null, (void*)0xFFFFFFFF);
            Com.Call(ctx, 17, layout); Com.Call(ctx, 24, (void*)4);
            uint stride = (uint)sizeof(Vtx), off = 0; t = vb;
            Com.Call(ctx, 18, null, (void*)1, &t, &stride, &off);
            Com.Call(ctx, 11, vs, null, null);
            t = cb; Com.Call(ctx, 7, null, (void*)1, &t); Com.Call(ctx, 16, null, (void*)1, &t);
            t = sampler; Com.Call(ctx, 10, null, (void*)1, &t);
            int lastPs = -1; IntPtr lastSrv = IntPtr.Zero;
            for (int i = 0; i < nc; i++)
            {
                if ((int)cmds[i].ps != lastPs) { lastPs = (int)cmds[i].ps; Com.Call(ctx, 9, ps[lastPs], null, null); }
                if (cmds[i].srv != lastSrv && cmds[i].srv != IntPtr.Zero) { lastSrv = cmds[i].srv; t = (void*)lastSrv; Com.Call(ctx, 8, null, (void*)1, &t); }
                Com.Call(ctx, 13, (void*)cmds[i].count, (void*)cmds[i].first);
            }
            t = null; Com.Call(ctx, 8, null, (void*)1, &t); // do not keep evicted textures alive
            return true;
        }

        // Returns false when the graphics device was lost and must be recreated.
        public Action BeforePresent;
        public bool Presented { get; private set; }
        public bool End()
        {
            Presented = false;
            if (!Submit()) return false;
            if (BeforePresent != null) BeforePresent();
            int hr = (int)Com.Call(swap, 8, (void*)1, null);
            frameReady = false;
            Presented = hr == 0;
            return hr >= 0;
        }

        public void Dispose()
        {
            if (ctx != null) Com.Call(ctx, 110 /* ClearState */);
            for (int i = 0; i < ps.Length; i++) { void* p = ps[i]; Com.Release(p); ps[i] = null; }
            Com.Release(ref vb); Com.Release(ref cb); Com.Release(ref sampler); Com.Release(ref blend); Com.Release(ref raster);
            Com.Release(ref layout); Com.Release(ref vs); Com.Release(ref rtv);
            if (waitable != IntPtr.Zero) { Win.CloseHandle(waitable); waitable = IntPtr.Zero; }
            Com.Release(ref swap); Com.Release(ref ctx); Com.Release(ref device);
            vbCap = 0;
        }
    }
}
