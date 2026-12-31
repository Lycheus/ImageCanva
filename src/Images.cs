// Image decoding (Windows Imaging Component), mip/tile building and the background loader.
//
// Each image has up to two GPU versions:
//   preview - at most 960 px on its long side, always kept, so every image can be drawn at any moment
//   full    - full resolution in 1024 px tiles, loaded only while it is needed on screen, evicted when memory runs low
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ImageCanvas
{
    struct Tile { public IntPtr srv; public int cx0, cy0, cx1, cy1, tx, ty, tw, th; }

    sealed unsafe class TexSet
    {
        public Tile[] tiles; public int w, h; public long bytes;
        public void Release()
        {
            for (int i = 0; i < tiles.Length; i++) { Com.Release((void*)tiles[i].srv); tiles[i].srv = IntPtr.Zero; }
        }
    }

    sealed class Item
    {
        public string path, name;
        public int srcW, srcH, orient;      // as stored in the file; orient is the EXIF value 1..8
        public bool jpeg, alpha;
        public int dispW, dispH;            // after applying the orientation
        public double x, y, w, h;           // current (animated) rectangle in canvas units
        public double tx, ty, tw, th;       // where layout wants it
        public bool placed;
        public TexSet preview, full;
        public bool previewIsFull;          // small image: the preview already has every pixel
        public float previewFade, fullFade;
        // Shared with the loader threads (plain flags; a stale read only delays a decision by one frame)
        public volatile bool wantFull, onScreen, busyPreview, busyFull, failed, removed;
        public double priority;
        public long lastUsed;
        public double UnitsPerPixel { get { return tw / dispW; } }
    }

    sealed class LoadResult { public Item item; public int gen; public TexSet preview, full; public bool alpha, previewIsFull, endsPreview, endsFull; public string error; }

    // Where loading time goes, summed over all threads. Only used by --bench-load.
    static class Stats
    {
        public static bool On; static readonly long[] sum = new long[7]; static readonly int[] count = new int[7];
        public static readonly string[] Names = { "header", "decode", "shrink", "scan", "tiles", "wait", "upload" };
        public static long Now() { return On ? System.Diagnostics.Stopwatch.GetTimestamp() : 0; }
        public static void Add(int i, long since) { if (On) { Interlocked.Add(ref sum[i], Now() - since); Interlocked.Increment(ref count[i]); } }
        public static string Report()
        {
            string s = "work per step (sum over threads):"; for (int i = 0; i < 7; i++) s += "  " + Names[i] + " " + (sum[i] * 1000 / System.Diagnostics.Stopwatch.Frequency) + " ms/" + count[i];
            return s + "\r\n";
        }
    }

    static unsafe class Wic
    {
        static readonly Guid CLSID_Factory = new Guid("cacaf262-9370-4615-a13b-9f5539da4c0a");
        static readonly Guid IID_Factory = new Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
        static readonly Guid PBGRA = new Guid("6fddc324-4e03-4bfe-b185-3d77768dc910");
        static readonly Guid BGRA = new Guid("6fddc324-4e03-4bfe-b185-3d77768dc90f");
        static readonly Guid Jpeg = new Guid("19e4a5aa-5662-4fc5-a0c0-1758028e1057");
        static readonly Guid Heif = new Guid("e1e62521-6787-405b-a339-500715b5763f");
        [ThreadStatic] static void* factory;

        static void* Factory()
        {
            if (factory == null)
            {
                Guid c = CLSID_Factory, i = IID_Factory; void* f;
                Com.Check(Win.CoCreateInstance(&c, null, 1, &i, &f), "Starting the Windows image decoder");
                factory = f;
            }
            return factory;
        }

        static void Open(string path, out void* decoder, out void* frame)
        {
            void* d = null, f = null; decoder = frame = null;
            fixed (char* p = path)
                Com.Check(Com.Call(Factory(), 3, p, null, (void*)0x80000000u, null, &d), "Opening");
            long hr = Com.Call(d, 13, null, &f);
            if (!Com.Ok(hr)) { Com.Release(d); Com.Check(hr, "Reading"); }
            decoder = d; frame = f;
        }

        public static void ReadHeader(Item it)
        {
            void* dec, frame; Open(it.path, out dec, out frame);
            try
            {
                uint w, h; Com.Check(Com.Call(frame, 3, &w, &h), "GetSize");
                if (w == 0 || h == 0) throw new Exception("Empty image");
                Guid fmt; Com.Call(dec, 5, &fmt);
                it.srcW = (int)w; it.srcH = (int)h; it.jpeg = fmt == Jpeg; it.orient = 1;
                void* q;
                if (fmt != Heif && Com.Ok(Com.Call(frame, 8, &q))) // the HEIF decoder already turns the picture upright
                {
                    byte* pv = stackalloc byte[24]; *(long*)pv = 0; *(long*)(pv + 8) = 0;
                    fixed (char* n = "System.Photo.Orientation")
                        if (Com.Ok(Com.Call(q, 5, n, pv)) && *(ushort*)pv == 18)
                        {
                            int o = *(ushort*)(pv + 8);
                            if (o >= 1 && o <= 8) it.orient = o;
                        }
                    Com.Release(q);
                }
                bool turned = it.orient >= 5;
                it.dispW = turned ? it.srcH : it.srcW; it.dispH = turned ? it.srcW : it.srcH;
            }
            finally { Com.Release(frame); Com.Release(dec); }
        }

        static void* Scale(void* src, int w, int h)
        {
            void* s; Com.Check(Com.Call(Factory(), 11, &s), "CreateBitmapScaler");
            long hr = Com.Call(s, 8, src, (void*)w, (void*)h, (void*)3); // Fant: area-averaging, no aliasing
            if (!Com.Ok(hr)) { Com.Release(s); return null; }
            return s;
        }

        // Finds an embedded colour profile that is not sRGB; returns null when no conversion is needed.
        static void* WideProfile(void* frame)
        {
            uint n = 0;
            if (!Com.Ok(Com.Call(frame, 9, null, null, &n)) || n == 0 || n > 8) return null;
            void** cc = stackalloc void*[8]; void* found = null;
            for (int i = 0; i < n; i++) { void* c = null; Com.Check(Com.Call(Factory(), 15, &c), "CreateColorContext"); cc[i] = c; }
            uint got;
            if (Com.Ok(Com.Call(frame, 9, (void*)n, cc, &got)))
                for (int i = 0; i < got && found == null; i++)
                {
                    int type = 0; Com.Call(cc[i], 6, &type);
                    if (type == 1)
                    {
                        uint len = 0; Com.Call(cc[i], 7, null, null, &len);
                        if (len < 128 || len > 8 << 20) continue;
                        byte[] prof = new byte[len];
                        fixed (byte* p = prof) if (!Com.Ok(Com.Call(cc[i], 7, (void*)len, p, &len))) continue;
                        if (!LooksSrgb(prof)) found = cc[i];
                    }
                    else if (type == 2) { uint space = 0; Com.Call(cc[i], 8, &space); if (space == 2) found = cc[i]; } // Adobe RGB
                }
            for (int i = 0; i < n; i++) if (cc[i] != found) Com.Release(cc[i]);
            return found;
        }

        static bool LooksSrgb(byte[] p)
        {
            for (int i = 128; i + 8 < p.Length; i++)
                if (p[i] == 's' && ((p[i + 1] == 'R' && p[i + 2] == 'G' && p[i + 3] == 'B') ||
                    (p[i + 1] == 0 && p[i + 2] == 'R' && p[i + 3] == 0 && p[i + 4] == 'G' && p[i + 5] == 0 && p[i + 6] == 'B'))) return true;
            return false;
        }

        static void* ToSrgb(void* src, void* profile)
        {
            void* dst = null, tr = null; bool ok = false; Guid fmt = BGRA;
            if (Com.Ok(Com.Call(Factory(), 15, &dst)) && Com.Ok(Com.Call(dst, 5, (void*)1)) && Com.Ok(Com.Call(Factory(), 16, &tr)))
                ok = Com.Ok(Com.Call(tr, 8, src, profile, dst, &fmt));
            Com.Release(dst);
            if (!ok) { Com.Release(tr); return null; }
            return tr;
        }

        // Decodes to premultiplied BGRA at the requested size. The caller frees the buffer.
        public static byte* Decode(Item it, int w, int h)
        {
            void* dec, frame; Open(it.path, out dec, out frame);
            void* scaler = null, profile = null, colour = null, conv = null, scaler2 = null; byte* buf = null;
            try
            {
                uint fw, fh; Com.Check(Com.Call(frame, 3, &fw, &fh), "GetSize");
                if (fw != it.srcW || fh != it.srcH) throw new Exception("The file changed on disk");
                bool resize = w != it.srcW || h != it.srcH;
                void* src = frame;
                // JPEGs can be decoded straight to a smaller size, which is several times faster.
                if (resize && it.jpeg) { scaler = Scale(src, w, h); if (scaler != null) { src = scaler; resize = false; } }
                profile = WideProfile(frame);
                if (profile != null) { colour = ToSrgb(src, profile); if (colour != null) src = colour; }
                void* c; Com.Check(Com.Call(Factory(), 10, &c), "CreateFormatConverter"); conv = c;
                Guid fmt = PBGRA;
                Com.Check(Com.Call(conv, 8, src, &fmt, null, null, null, null), "Converting");
                src = conv;
                if (resize) { scaler2 = Scale(src, w, h); if (scaler2 == null) throw new Exception("Scaling failed"); src = scaler2; }
                buf = (byte*)Marshal.AllocHGlobal((IntPtr)((long)w * h * 4));
                CopyPixels(src, w, h, buf);
                byte* r = buf; buf = null; return r;
            }
            finally
            {
                if (buf != null) Marshal.FreeHGlobal((IntPtr)buf);
                Com.Release(scaler2); Com.Release(conv); Com.Release(colour); Com.Release(profile); Com.Release(scaler);
                Com.Release(frame); Com.Release(dec);
            }
        }

        static void CopyPixels(void* src, int w, int h, byte* buf)
        {
            long stride = (long)w * 4; int rows = (int)Math.Min(h, Math.Max(1, (1L << 30) / stride)); // the API is limited to 32-bit sizes
            int* rc = stackalloc int[4];
            for (int y = 0; y < h; y += rows)
            {
                int n = Math.Min(rows, h - y); rc[0] = 0; rc[1] = y; rc[2] = w; rc[3] = n;
                Com.Check(Com.Call(src, 7, rc, (void*)stride, (void*)(stride * n), buf + y * stride), "Decoding");
            }
        }

        // Loads the decoder ahead of time so the first image does not have to wait for it.
        public static void Warm() { try { Factory(); } catch (Exception) { } }

        // Reduces a decoded image to preview size: quick halving first, then one high-quality step for the rest.
        public static byte* Shrink(byte* src, int sw, int sh, int w, int h)
        {
            byte* tmp = null;
            try
            {
                while (sw / 2 >= w && sh / 2 >= h)
                {
                    int hw = sw / 2, hh = sh / 2;
                    if (tmp == null) tmp = (byte*)Marshal.AllocHGlobal((IntPtr)((long)hw * hh * 4));
                    Tiler.Halve((uint*)src, sw, hw, hh, (uint*)tmp); // reads always stay ahead of writes, so it can run in place
                    src = tmp; sw = hw; sh = hh;
                }
                return Resample(src, sw, sh, w, h);
            }
            finally { if (tmp != null) Marshal.FreeHGlobal((IntPtr)tmp); }
        }

        static byte* Resample(byte* src, int sw, int sh, int w, int h)
        {
            Guid fmt = PBGRA; void* bmp; byte* buf = null; void* sc = null;
            Com.Check(Com.Call(Factory(), 20, (void*)sw, (void*)sh, &fmt, (void*)((long)sw * 4), (void*)((long)sw * sh * 4), src, &bmp), "CreateBitmapFromMemory");
            try
            {
                sc = Scale(bmp, w, h); if (sc == null) throw new Exception("Scaling failed");
                buf = (byte*)Marshal.AllocHGlobal((IntPtr)((long)w * h * 4));
                CopyPixels(sc, w, h, buf);
                byte* r = buf; buf = null; return r;
            }
            finally { if (buf != null) Marshal.FreeHGlobal((IntPtr)buf); Com.Release(sc); Com.Release(bmp); }
        }
    }

    // Texture uploads share the graphics card with drawing. While frames are being shown, each frame grants a small
    // upload allowance so loading does not crowd out panning and zooming; when nothing moves, uploads run flat out.
    // The rate adapts to the machine: a late frame halves it at once, frames on time raise it again little by little.
    static class UploadGate
    {
        // Uploads take turns using this lock. The frame loop never touches it: waiting for a low-priority
        // thread that holds a lock is exactly the kind of hitch this class exists to prevent.
        public static readonly object Turn = new object();
        static readonly AutoResetEvent granted = new AutoResetEvent(false);
        static volatile bool open = true; static long tokens;
        const double MinRate = 0.35e9; // bytes per second
        static double rate = 1e9, refresh = 1 / 60.0, typical = 1 / 60.0, best = double.MaxValue; static int seen;

        public static void SetRefresh(double seconds) { refresh = typical = seconds; best = double.MaxValue; seen = 0; }
        public static void Frame(double dt)
        {
            // The normal frame time is the shortest of the last 32 frames. The reported refresh rate alone is not
            // enough: the window may be on a slower second monitor.
            best = Math.Min(best, dt);
            if (++seen >= 32) { typical = Math.Max(refresh, best); best = double.MaxValue; seen = 0; }
            else if (dt < typical) typical = Math.Max(refresh, dt);
            rate = dt > typical * 1.5 ? Math.Max(MinRate, rate * 0.5) : Math.Min(3e9, rate * 1.015);
            // Never less than a modest steady flow, however slowly frames arrive, or loading would starve.
            long grant = (long)Math.Min(64e6, Math.Max(rate * typical, MinRate * dt)), now = Interlocked.Read(ref tokens);
            open = false;
            if (now < grant) now = Interlocked.Add(ref tokens, Math.Min(grant, grant - now));
            if (now > 0) granted.Set();
        }
        public static void Idle() { if (open) return; open = true; Interlocked.Exchange(ref tokens, 0); granted.Set(); }

        // Call while holding Turn, right before creating a texture.
        public static void Take(long bytes)
        {
            while (!open && Interlocked.Read(ref tokens) <= 0) if (!granted.WaitOne(100)) break; // no frame for 100 ms: nothing to disturb
            Interlocked.Add(ref tokens, -bytes);
        }
    }
    static unsafe class Tiler
    {
        // Neighbouring tiles overlap by one texel of the smallest mip, so no seams appear at any zoom level.
        const int Tex = 1024, Gutter = 32, Content = Tex - 2 * Gutter, Mips = 6;
        static readonly Stack<IntPtr> buffers = new Stack<IntPtr>();
        const int BufferSize = Tex * Tex * 4 / 3 * 4 + 65536;

        static int Round32(int v) { return (v + 31) & ~31; }

        public static TexSet Build(void* device, byte* px, int w, int h, int threads)
        {
            int nx = (w + Content - 1) / Content, ny = (h + Content - 1) / Content;
            TexSet set = new TexSet(); set.w = w; set.h = h; set.tiles = new Tile[nx * ny];
            IntPtr dev = (IntPtr)device, src = (IntPtr)px; long bytes = 0;
            try
            {
                if (set.tiles.Length == 1 || threads <= 1)
                    for (int i = 0; i < set.tiles.Length; i++) bytes += One(dev, src, w, h, set, i, nx);
                else
                {
                    ParallelOptions po = new ParallelOptions(); po.MaxDegreeOfParallelism = threads;
                    Parallel.For(0, set.tiles.Length, po, delegate(int i) { Interlocked.Add(ref bytes, One(dev, src, w, h, set, i, nx)); });
                }
            }
            catch { set.Release(); throw; }
            set.bytes = bytes;
            return set;
        }

        static long One(IntPtr dev, IntPtr pixels, int w, int h, TexSet set, int index, int nx)
        {
            long started = Stats.Now(); Tile t = new Tile(); int ix = index % nx, iy = index / nx;
            t.cx0 = ix * Content; t.cy0 = iy * Content; t.cx1 = Math.Min(w, t.cx0 + Content); t.cy1 = Math.Min(h, t.cy0 + Content);
            t.tx = Math.Max(0, t.cx0 - Gutter); t.ty = Math.Max(0, t.cy0 - Gutter);
            t.tw = Math.Min(t.cx1 + Gutter, Round32(w)) - t.tx; t.th = Math.Min(t.cy1 + Gutter, Round32(h)) - t.ty;
            t.tw = Round32(t.tw); t.th = Round32(t.th);
            IntPtr mem = IntPtr.Zero;
            lock (buffers) if (buffers.Count > 0) mem = buffers.Pop();
            if (mem == IntPtr.Zero) mem = Marshal.AllocHGlobal(BufferSize);
            try
            {
                uint* dst = (uint*)mem; int realW = Math.Min(t.tw, w - t.tx), realH = Math.Min(t.th, h - t.ty);
                for (int y = 0; y < t.th; y++)
                {
                    uint* d = dst + (long)y * t.tw;
                    if (y < realH)
                    {
                        uint* s = (uint*)pixels + (long)(t.ty + y) * w + t.tx;
                        Win.RtlMoveMemory(d, s, (IntPtr)((long)realW * 4));
                        for (int x = realW; x < t.tw; x++) d[x] = d[realW - 1];
                    }
                    else Win.RtlMoveMemory(d, d - t.tw, (IntPtr)((long)t.tw * 4));
                }
                SubData* sub = stackalloc SubData[Mips];
                uint* lvl = dst; int lw = t.tw, lh = t.th; long total = 0;
                for (int m = 0; m < Mips; m++)
                {
                    sub[m].mem = lvl; sub[m].pitch = (uint)(lw * 4); sub[m].slice = 0; total += (long)lw * lh * 4;
                    if (m == Mips - 1) break;
                    uint* next = lvl + (long)lw * lh;
                    Halve(lvl, lw, lw / 2, lh / 2, next);
                    lvl = next; lw >>= 1; lh >>= 1;
                }
                Stats.Add(4, started); started = Stats.Now();
                lock (UploadGate.Turn) { UploadGate.Take(total); Stats.Add(5, started); started = Stats.Now(); t.srv = Renderer.CreateTexture((void*)dev, t.tw, t.th, Mips, sub); Stats.Add(6, started); }
                set.tiles[index] = t;
                return total;
            }
            finally
            {
                lock (buffers) { if (buffers.Count < 16) { buffers.Push(mem); mem = IntPtr.Zero; } }
                if (mem != IntPtr.Zero) Marshal.FreeHGlobal(mem);
            }
        }

        // Averages 2x2 pixels. stride is the width of a source row; dw and dh are the size of the result.
        public static void Halve(uint* s, int stride, int dw, int dh, uint* d)
        {
            for (int y = 0; y < dh; y++)
            {
                uint* a = s + (long)y * 2 * stride; uint* b = a + stride; uint* end = a + dw * 2;
                while (a < end)
                {
                    uint p = a[0], q = a[1], r = b[0], t = b[1];
                    uint lo = (p & 0xFF00FF) + (q & 0xFF00FF) + (r & 0xFF00FF) + (t & 0xFF00FF) + 0x20002;
                    uint hi = ((p >> 8) & 0xFF00FF) + ((q >> 8) & 0xFF00FF) + ((r >> 8) & 0xFF00FF) + ((t >> 8) & 0xFF00FF) + 0x20002;
                    *d++ = ((lo >> 2) & 0xFF00FF) | ((hi << 6) & 0xFF00FF00);
                    a += 2; b += 2;
                }
            }
        }
    }

    sealed unsafe class Loader
    {
        public readonly object Lock = new object();
        public List<Item> Items = new List<Item>();   // change only while holding Lock
        readonly List<LoadResult> done = new List<LoadResult>();
        readonly IntPtr hwnd;
        IntPtr device; int gen; long budget, inFlight; bool stop;
        const long MaxInFlight = 1500L << 20;
        readonly int tileThreads;

        public Loader(IntPtr hwnd)
        {
            this.hwnd = hwnd;
            int cores = Environment.ProcessorCount, n = Math.Max(2, Math.Min(24, cores - 4));
            tileThreads = Math.Max(1, Math.Min(6, cores / 4));
            for (int i = 0; i < n; i++)
            {
                Thread t = new Thread(Work); t.IsBackground = true; t.Priority = ThreadPriority.BelowNormal;
                t.SetApartmentState(ApartmentState.MTA); t.Name = "Decode " + i; t.Start();
            }
        }

        public void SetDevice(void* dev, long vramBudget)
        {
            lock (Lock)
            {
                if (dev != null) Com.AddRef(dev);
                Com.Release((void*)device);
                device = (IntPtr)dev; budget = vramBudget; gen++;
                Monitor.PulseAll(Lock);
            }
        }
        public void Stop() { lock (Lock) { stop = true; Monitor.PulseAll(Lock); } }
        public void Wake() { lock (Lock) Monitor.PulseAll(Lock); }

        // Only results made for the current device are handed out; anything else is freed here.
        volatile bool haveResults;
        public bool Take(List<LoadResult> into)
        {
            if (!haveResults) return false; // the usual case costs nothing and waits for nobody
            lock (Lock)
            {
                haveResults = false;
                if (done.Count == 0) return false;
                foreach (LoadResult r in done)
                {
                    if (r.endsPreview) r.item.busyPreview = false;
                    if (r.endsFull) r.item.busyFull = false;
                    if (r.gen == gen && !r.item.removed) { into.Add(r); continue; }
                    if (r.preview != null) r.preview.Release();
                    if (r.full != null) r.full.Release();
                }
                done.Clear();
                Monitor.PulseAll(Lock);
                return true;
            }
        }

        // Large images are reduced by whole factors until they fit comfortably in graphics memory.
        public static int Reduction(Item it, long budget)
        {
            int r = 1;
            while ((long)(it.srcW / r) * (it.srcH / r) * 6 > budget * 6 / 10) r *= 2;
            return r;
        }
        public static long FullBytes(Item it, long budget) { int r = Reduction(it, budget); return (long)(it.srcW / r) * (it.srcH / r) * 6; }

        const int PreviewSize = 960, ManyPreviewSize = 480;
        const long DirectPixels = 4300000; // up to about 2048 x 2048: loaded in one go, without a separate preview

        int Cap { get { return Items.Count > 150 ? ManyPreviewSize : PreviewSize; } }
        bool Direct(Item it) { return Math.Max(it.srcW, it.srcH) <= Cap || (it.wantFull && (long)it.srcW * it.srcH <= DirectPixels); }

        // The next thing worth doing: previews of visible images, then full resolution, then previews of the rest.
        // A JPEG can have both jobs running at once; other formats get both versions out of a single decode.
        Item Pick(out bool preview, out bool full, out bool direct, out long bytes)
        {
            Item best = null; double bestScore = double.MaxValue; preview = full = direct = false; bytes = 0;
            for (int i = 0; i < Items.Count; i++)
            {
                Item it = Items[i];
                if (it.failed) continue;
                bool noPreview = it.preview == null, p = noPreview && !it.busyPreview, d = noPreview && Direct(it);
                bool f = it.wantFull && it.full == null && !it.previewIsFull && !it.busyFull && !d;
                if (p && !d && !it.jpeg) f = !it.busyFull; // decoding everything anyway
                else if (p) f = false;
                if (!p && !f) continue;
                long cost = f || (d && !it.jpeg) ? FullBytes(it, budget) : 0;
                if (cost > 0 && inFlight > 0 && inFlight + cost > MaxInFlight) continue;
                double score = it.priority + (it.onScreen ? 0 : 1e12) + (p ? 0 : 1e9);
                if (score < bestScore) { bestScore = score; best = it; preview = p; full = f; direct = d && p; bytes = cost; }
            }
            return best;
        }

        void Publish(LoadResult r)
        {
            lock (Lock) { done.Add(r); haveResults = true; }
            Win.PostMessageW(hwnd, Win.WM_APP_LOADED, IntPtr.Zero, IntPtr.Zero);
        }

        static bool HasAlpha(byte* px, long bytes) { for (long i = 3; i < bytes; i += 4) if (px[i] != 255) return true; return false; }

        void Work()
        {
            Wic.Warm();
            while (true)
            {
                Item it; bool preview, full, direct; long bytes, bud; IntPtr dev; int cap, g;
                lock (Lock)
                {
                    while (true)
                    {
                        if (stop) return;
                        preview = full = direct = false; bytes = 0;
                        it = device == IntPtr.Zero ? null : Pick(out preview, out full, out direct, out bytes);
                        if (it != null) break;
                        Monitor.Wait(Lock);
                    }
                    if (preview) it.busyPreview = true; if (full) it.busyFull = true;
                    inFlight += bytes; dev = device; Com.AddRef((void*)dev); g = gen; bud = budget; cap = Cap;
                }
                LoadResult r = new LoadResult(); r.item = it; r.gen = g; r.endsPreview = preview; r.endsFull = full;
                byte* px = null, small = null;
                try
                {
                    long started = Stats.Now();
                    int big = Math.Max(it.srcW, it.srcH), pw = it.srcW, ph = it.srcH;
                    if (!direct && big > cap) { pw = Math.Max(1, (int)((long)pw * cap / big)); ph = Math.Max(1, (int)((long)ph * cap / big)); }
                    if (full)
                    {
                        int k = Reduction(it, bud), w = Math.Max(1, it.srcW / k), h = Math.Max(1, it.srcH / k);
                        px = Wic.Decode(it, w, h); Stats.Add(1, started);
                        if (preview)
                        {
                            started = Stats.Now(); small = Wic.Shrink(px, w, h, pw, ph); Stats.Add(2, started);
                            LoadResult early = new LoadResult(); early.item = it; early.gen = g; early.endsPreview = true; r.endsPreview = false;
                            try { started = Stats.Now(); early.alpha = HasAlpha(small, (long)pw * ph * 4); Stats.Add(3, started); early.preview = Tiler.Build((void*)dev, small, pw, ph, 1); }
                            finally { Publish(early); } // visible right away, before full resolution is uploaded
                        }
                        if (it.wantFull && !it.removed) r.full = Tiler.Build((void*)dev, px, w, h, tileThreads);
                    }
                    else
                    {
                        small = Wic.Decode(it, pw, ph); Stats.Add(1, started);
                        started = Stats.Now(); r.alpha = HasAlpha(small, (long)pw * ph * 4); Stats.Add(3, started);
                        r.previewIsFull = pw == it.srcW && ph == it.srcH;
                        r.preview = Tiler.Build((void*)dev, small, pw, ph, tileThreads);
                    }
                }
                catch (Exception e) { r.error = e is OutOfMemoryException ? "Not enough memory" : e.Message; }
                finally
                {
                    if (px != null) Marshal.FreeHGlobal((IntPtr)px);
                    if (small != null) Marshal.FreeHGlobal((IntPtr)small);
                    Com.Release((void*)dev);
                }
                lock (Lock) { inFlight -= bytes; if (bytes > 0) Monitor.PulseAll(Lock); }
                Publish(r);
            }
        }
    }
}
