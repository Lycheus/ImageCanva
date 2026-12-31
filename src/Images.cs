// Image decoding (Windows Imaging Component), mip/tile building and the background loader.
//
// Each image has up to two GPU versions:
//   preview - a size chosen to fit the collection in the thumbnail budget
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
        public Loader owner;
        public void Release()
        {
            for (int i = 0; i < tiles.Length; i++) { Com.Release((void*)tiles[i].srv); tiles[i].srv = IntPtr.Zero; }
            if (owner != null) { owner.ReturnGpu(bytes); owner = null; }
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
        public bool wantPreview, candidate;
        public bool shrink;                 // the preview is to be replaced by a smaller one; it stays visible until then
        public int cap; public long capBytes; // size limit for a new preview, and the texture memory that takes
        public double priority;
        public long lastUsed;
        public double UnitsPerPixel { get { return tw / dispW; } }
    }

    sealed class LoadResult { public Item item; public int gen; public TexSet preview, full; public bool alpha, previewIsFull, endsPreview, endsFull; public string error; }

    // Where loading time goes, summed over all threads. Only used during benchmarks.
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
        // Keep the mode and the balance in one atomic word. An idle upload can never be
        // charged to a subsequent animation, even if the UI switches mode during Take.
        const long Unlimited = long.MaxValue;
        static long tokens = Unlimited;
        const double MinRate = 0.35e9; // bytes per second
        static double rate = 1e9, typical = 1 / 60.0;
        static readonly double[] intervals = new double[16];
        static int seen;

        public static void SetRefresh(double seconds) { typical = seconds; seen = 0; }
        public static void Frame(double dt)
        {
            // The primary display only supplies the initial estimate. A low quartile
            // follows faster and slower displays without chasing isolated short frames.
            if (dt >= .001 && dt <= .1)
            {
                intervals[seen++] = dt;
                if (seen == intervals.Length)
                {
                    Array.Sort(intervals);
                    typical = intervals[seen / 4]; seen = 0;
                }
            }
            rate = dt > typical * 1.5 ? Math.Max(MinRate, rate * 0.5) : Math.Min(3e9, rate * 1.015);
            // Never less than a modest steady flow, however slowly frames arrive, or loading would starve.
            long grant = (long)Math.Min(64e6, Math.Max(rate * typical, MinRate * dt)), old, now;
            do
            {
                old = Interlocked.Read(ref tokens);
                now = grant + Math.Min(0L, old); // carry only an unfinished tile's debt
            } while (Interlocked.CompareExchange(ref tokens, now, old) != old);
            if (now > 0) granted.Set();
        }
        public static void Idle()
        {
            if (Interlocked.Exchange(ref tokens, Unlimited) != Unlimited) granted.Set();
        }

        // Call while holding Turn, right before creating a texture.
        public static void Take(long bytes)
        {
            while (true)
            {
                long available = Interlocked.Read(ref tokens);
                if (available == Unlimited) return;
                if (available <= 0)
                {
                    if (!granted.WaitOne(100)) return; // no frame for 100 ms
                }
                else if (Interlocked.CompareExchange(ref tokens, available - bytes, available) == available) return;
            }
        }
    }
    static unsafe class Tiler
    {
        // Neighbouring tiles overlap by one texel of the smallest mip, so no seams appear at any zoom level.
        const int Tex = 1024, Gutter = 32, Content = Tex - 2 * Gutter, Mips = 6;
        static readonly Stack<IntPtr> buffers = new Stack<IntPtr>();
        static int poolGeneration;
        // One padded 32x32 block and its 16x16 through 1x1 mip levels, in BGRA bytes.
        const int BlockBytes = 4 * ((1 << (2 * Mips)) - 1) / 3;
        const int BufferSize = (Tex / 32) * (Tex / 32) * BlockBytes;

        static int Round32(int v) { return (v + 31) & ~31; }

        // Across one axis each internal tile boundary adds a gutter on both sides.
        // Tile dimensions are multiples of 32, so the sum factors into two axes.
        static long Blocks(int size)
        {
            return ((long)size + 31) / 32 + 2L * ((size - 1) / Content) * (Gutter / 32);
        }
        public static long Estimate(int w, int h)
        {
            if (w <= 0 || h <= 0) return 0;
            long blocks = Blocks(w) * Blocks(h);
            return blocks > long.MaxValue / BlockBytes ? long.MaxValue : blocks * BlockBytes;
        }

        public static void Trim()
        {
            IntPtr[] old;
            lock (buffers)
            {
                poolGeneration++; // a worker still using its buffer will free it on return
                if (buffers.Count == 0) return;
                old = buffers.ToArray(); buffers.Clear();
            }
            foreach (IntPtr mem in old) Marshal.FreeHGlobal(mem);
        }

        public static TexSet Build(void* device, byte* px, int w, int h, int threads, Item detail = null)
        {
            int nx = (w + Content - 1) / Content, ny = (h + Content - 1) / Content;
            TexSet set = new TexSet(); set.w = w; set.h = h; set.tiles = new Tile[nx * ny];
            IntPtr dev = (IntPtr)device, src = (IntPtr)px; long bytes = 0;
            try
            {
                if (set.tiles.Length == 1 || threads <= 1)
                    for (int i = 0; i < set.tiles.Length; i++) bytes += One(dev, src, w, h, set, i, nx, detail);
                else
                {
                    ParallelOptions po = new ParallelOptions(); po.MaxDegreeOfParallelism = threads;
                    Parallel.For(0, set.tiles.Length, po, delegate(int i) { Interlocked.Add(ref bytes, One(dev, src, w, h, set, i, nx, detail)); });
                }
            }
            catch { set.Release(); throw; }
            // A cancelled tile contributes zero. Never publish a partial texture set.
            if (bytes != Estimate(w, h)) { set.Release(); return null; }
            set.bytes = bytes;
            return set;
        }

        static long One(IntPtr dev, IntPtr pixels, int w, int h, TexSet set, int index, int nx, Item detail)
        {
            if (detail != null && (detail.removed || !detail.wantFull)) return 0;
            long started = Stats.Now(); Tile t = new Tile(); int ix = index % nx, iy = index / nx;
            t.cx0 = ix * Content; t.cy0 = iy * Content; t.cx1 = Math.Min(w, t.cx0 + Content); t.cy1 = Math.Min(h, t.cy0 + Content);
            t.tx = Math.Max(0, t.cx0 - Gutter); t.ty = Math.Max(0, t.cy0 - Gutter);
            t.tw = Math.Min(t.cx1 + Gutter, Round32(w)) - t.tx; t.th = Math.Min(t.cy1 + Gutter, Round32(h)) - t.ty;
            t.tw = Round32(t.tw); t.th = Round32(t.th);
            IntPtr mem = IntPtr.Zero; int generation;
            lock (buffers)
            {
                if (detail != null && (detail.removed || !detail.wantFull)) return 0;
                generation = poolGeneration; if (buffers.Count > 0) mem = buffers.Pop();
            }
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
                lock (UploadGate.Turn)
                {
                    if (detail != null && (detail.removed || !detail.wantFull)) return 0;
                    UploadGate.Take(total); Stats.Add(5, started); started = Stats.Now();
                    t.srv = Renderer.CreateTexture((void*)dev, t.tw, t.th, Mips, sub); Stats.Add(6, started);
                }
                set.tiles[index] = t;
                return total;
            }
            finally
            {
                lock (buffers) { if (generation == poolGeneration && buffers.Count < 8) { buffers.Push(mem); mem = IntPtr.Zero; } }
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
        readonly object Lock = new object();
        readonly List<LoadResult> done = new List<LoadResult>();
        readonly IntPtr hwnd;
        IntPtr device; int gen; long budget, inFlight, gpuBytes; bool stop;
        const long MaxInFlight = 1500L << 20;
        readonly int tileThreads, workerCount;
        public long GpuBytes { get { return Interlocked.Read(ref gpuBytes); } }
        public long CpuBytes { get { return Interlocked.Read(ref inFlight); } }
        public long PeakGpuBytes, PeakCpuBytes, LockWaitTicks;

        public Loader(IntPtr hwnd) : this(hwnd, Math.Max(2, Math.Min(24, Environment.ProcessorCount - 4))) { }
        internal Loader(IntPtr hwnd, int workers)
        {
            this.hwnd = hwnd;
            workerCount = workers;
            tileThreads = Math.Max(1, Math.Min(6, Environment.ProcessorCount / 4));
            for (int i = 0; i < workers; i++)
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
                pending.Clear(); cursor = 0;
            }
        }
        public void Stop() { lock (Lock) { stop = true; Monitor.PulseAll(Lock); } }

        // A reservation starts before the decode and follows the texture through the result queue
        // and the canvas. Only releasing the native views returns this space to the next job.
        public void ReturnGpu(long bytes) { Interlocked.Add(ref gpuBytes, -bytes); }

        volatile bool haveResults;
        public bool HaveResults { get { return haveResults; } }

        // Never park the rendering thread behind a low-priority worker. A busy handoff
        // leaves the frame dirty and is retried on the next display tick.
        bool TryEnter()
        {
            long start = Stats.Now();
            bool entered = Monitor.TryEnter(Lock);
            if (Stats.On) LockWaitTicks += Stats.Now() - start;
            return entered;
        }

        public bool Take(List<LoadResult> into, long frameNo)
        {
            if (!haveResults || !TryEnter()) return false;
            try
            {
                haveResults = false;
                foreach (LoadResult r in done)
                {
                    Item it = r.item;
                    if (r.gen == gen && !it.removed)
                    {
                        if (r.error != null) it.failed = true;
                        if (r.preview != null && (it.preview == null || it.shrink) && it.wantPreview &&
                            Math.Max(r.preview.w, r.preview.h) <= it.cap)
                        {
                            // A smaller replacement takes over at once; the old texture is released below.
                            TexSet old = it.preview;
                            it.preview = r.preview; it.alpha = r.alpha; it.previewIsFull = r.previewIsFull;
                            if (old == null) it.previewFade = 0;
                            it.shrink = false; r.preview = old;
                        }
                        if (r.full != null && it.full == null && it.wantFull)
                        {
                            it.full = r.full; it.fullFade = 0; it.lastUsed = frameNo; r.full = null;
                        }
                    }
                    else r.error = null;
                    // Publish the final state before a worker can observe an idle slot.
                    if (r.endsPreview) it.busyPreview = false;
                    if (r.endsFull) it.busyFull = false;
                    into.Add(r);
                }
                done.Clear();
            }
            finally { Monitor.Exit(Lock); }
            // Rejected, obsolete or duplicate textures can take time to release on the driver.
            foreach (LoadResult r in into)
            {
                if (r.preview != null) r.preview.Release();
                if (r.full != null) r.full.Release();
            }
            return true;
        }

        // Allow one third of the budget for the overview. Each step holds about twice as many images as the one
        // before, so a growing collection rarely changes size, and replacing one preview makes room for another.
        static readonly int[] PreviewSizes = { 960, 672, 480, 320, 224, 160, 96, 64, 32 };
        public static int PreviewCap(int count, long budget)
        {
            double side = Math.Min(count > 150 ? 480 : 960, Math.Sqrt(budget / 16.0 / Math.Max(1, count)));
            foreach (int size in PreviewSizes) if (size <= side) return size;
            return 32;
        }
        public static void PreviewDimensions(Item it, int cap, out int w, out int h)
        {
            int big = Math.Max(it.srcW, it.srcH);
            w = it.srcW; h = it.srcH;
            if (big <= cap) return;
            w = Math.Max(1, (int)((long)w * cap / big)); h = Math.Max(1, (int)((long)h * cap / big));
        }

        // Memory for decoding one image. Making the preview from the same pixels takes a quarter more for the first
        // halving, plus a small rest. JPEG previews are decoded separately and need none of that.
        const long PreviewScratch = 32L << 20;
        static long DecodeBytes(long pixels, bool withPreview) { return withPreview ? pixels * 5 + PreviewScratch : pixels * 4; }

        // Even a single image has to fit into the decode allowance, together with its preview.
        public static int Reduction(Item it, long budget)
        {
            int k = 1;
            for (;;)
            {
                int w = Math.Max(1, it.srcW / k), h = Math.Max(1, it.srcH / k);
                if (DecodeBytes((long)w * h, !it.jpeg) <= MaxInFlight - (8L << 20) &&
                    Tiler.Estimate(w, h) <= budget * 6 / 10) return k;
                if (k >= 1 << 30) return k;
                k *= 2;
            }
        }
        public static long FullBytes(Item it, long budget)
        {
            int k = Reduction(it, budget);
            return Tiler.Estimate(Math.Max(1, it.srcW / k), Math.Max(1, it.srcH / k));
        }

        // Only the UI thread prepares the next list. Workers advance a cursor under the
        // lock, so selecting N jobs takes N visits instead of N scans of all images.
        internal struct Job
        {
            public Item item;
            public bool preview, full;
            public int pw, ph, w, h;
            public long cpu, gpu;
        }
        List<Job> pending = new List<Job>(), next = new List<Job>();
        int cursor;

        public void Queue(Item it, bool preview)
        {
            if (it.failed || it.removed) return;
            Job job = new Job(); job.item = it;
            bool p = it.wantPreview && (it.preview == null || it.shrink) && !it.busyPreview;
            bool f = it.wantFull && it.full == null && !it.previewIsFull && !it.busyFull;
            // JPEG can supply the preview directly. For other formats, share the decode
            // only when both resolutions were actually requested.
            bool together = p && f && !it.jpeg;
            if (preview ? !p : (!f || together)) return;
            job.preview = preview; job.full = !preview || together;
            if (job.preview)
            {
                PreviewDimensions(it, it.cap, out job.pw, out job.ph);
                job.gpu = Tiler.Estimate(job.pw, job.ph);
                job.cpu = (long)job.pw * job.ph * 4;
            }
            if (job.full)
            {
                int k = Reduction(it, budget);
                job.w = Math.Max(1, it.srcW / k); job.h = Math.Max(1, it.srcH / k);
                job.gpu += Tiler.Estimate(job.w, job.h);
                job.cpu += DecodeBytes((long)job.w * job.h, together);
            }
            next.Add(job);
        }

        public bool Submit()
        {
            if (!TryEnter()) { next.Clear(); return false; }
            try
            {
                List<Job> old = pending; pending = next; next = old; cursor = 0;
                int wake = Math.Min(workerCount, pending.Count);
                for (int i = 0; i < wake; i++) Monitor.Pulse(Lock);
            }
            finally { Monitor.Exit(Lock); }
            next.Clear();
            return true;
        }

        internal bool Pick(out Job job)
        {
            while (cursor < pending.Count)
            {
                job = pending[cursor]; Item it = job.item;
                if (it.removed || it.failed ||
                    (job.preview && (!it.wantPreview || it.busyPreview || (it.preview != null && !it.shrink))) ||
                    (job.full && (!it.wantFull || it.busyFull || it.full != null)))
                { cursor++; continue; }
                // Keep the focused job at the front while an old viewport drains.
                if (inFlight + job.cpu > MaxInFlight || GpuBytes + job.gpu > budget) break;
                cursor++;
                if (job.preview) it.busyPreview = true;
                if (job.full) it.busyFull = true;
                inFlight += job.cpu;
                PeakCpuBytes = Math.Max(PeakCpuBytes, inFlight);
                PeakGpuBytes = Math.Max(PeakGpuBytes, Interlocked.Add(ref gpuBytes, job.gpu));
                return true;
            }
            job = new Job(); return false;
        }

        internal void Publish(LoadResult r)
        {
            bool notify;
            lock (Lock) { done.Add(r); notify = !haveResults; haveResults = true; }
            if (notify && hwnd != IntPtr.Zero) Win.PostMessageW(hwnd, Win.WM_APP_LOADED, IntPtr.Zero, IntPtr.Zero);
        }

        static bool HasAlpha(byte* px, long bytes) { for (long i = 3; i < bytes; i += 4) if (px[i] != 255) return true; return false; }

        void Work()
        {
            Wic.Warm();
            while (true)
            {
                Job job; IntPtr dev; int g;
                lock (Lock)
                {
                    while (true)
                    {
                        if (stop) return;
                        if (device != IntPtr.Zero && Pick(out job)) break;
                        Monitor.Wait(Lock);
                    }
                    dev = device; Com.AddRef((void*)dev); g = gen;
                }
                Item it = job.item;
                LoadResult r = new LoadResult { item = it, gen = g, endsPreview = job.preview, endsFull = job.full };
                byte* px = null, small = null;
                long reserved = job.gpu;
                try
                {
                    long started = Stats.Now();
                    if (job.full)
                    {
                        px = Wic.Decode(it, job.w, job.h); Stats.Add(1, started);
                    }
                    if (job.preview && !it.removed)
                    {
                        started = Stats.Now();
                        small = job.full ? Wic.Shrink(px, job.w, job.h, job.pw, job.ph) : Wic.Decode(it, job.pw, job.ph);
                        Stats.Add(job.full ? 2 : 1, started);
                        started = Stats.Now(); r.alpha = HasAlpha(small, (long)job.pw * job.ph * 4); Stats.Add(3, started);
                        r.previewIsFull = job.pw == it.srcW && job.ph == it.srcH;
                        r.preview = Tiler.Build((void*)dev, small, job.pw, job.ph, 1);
                        r.preview.owner = this; reserved -= r.preview.bytes;
                        if (job.full)
                        {
                            r.endsFull = false; Publish(r);
                            r = new LoadResult { item = it, gen = g, endsFull = true };
                        }
                    }
                    if (job.full && it.wantFull && !it.removed)
                    {
                        r.full = Tiler.Build((void*)dev, px, job.w, job.h, tileThreads, it);
                        if (r.full != null) { r.full.owner = this; reserved -= r.full.bytes; }
                    }
                }
                catch (Exception e) { r.error = e is OutOfMemoryException ? "Not enough memory" : e.Message; }
                finally
                {
                    if (px != null) Marshal.FreeHGlobal((IntPtr)px);
                    if (small != null) Marshal.FreeHGlobal((IntPtr)small);
                    Com.Release((void*)dev);
                }
                lock (Lock)
                {
                    inFlight -= job.cpu;
                    if (reserved > 0) ReturnGpu(reserved);
                    if (cursor < pending.Count) Monitor.Pulse(Lock);
                }
                Publish(r);
            }
        }
    }
}
