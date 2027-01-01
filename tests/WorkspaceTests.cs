using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;

namespace ImageCanvas
{
    static class Tests
    {
        [MTAThread]
        static int Main(string[] args)
        {
            try
            {
                App.CheckWorkspace();
                GraphicsTests.Run();
                ImportTests.Run();
                ToastTests.Run();
                if (Array.IndexOf(args, "--device") >= 0)
                {
                    GraphicsTests.RunDevice();
                    App.CheckDevice();
                    App.CheckScalingPixels();
                }
                Console.WriteLine("Image Canvas checks passed.");
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        }
    }

    // Compiled only by test.cmd. Drive real planning, result delivery and draw-list generation
    // without requiring a window or allocating the large textures modeled by these checks.
    sealed unsafe partial class App
    {
        const long TestBudget = 512L << 20;
        static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
        static TexSet Texture(int side)
        {
            return new TexSet { w = side, h = side, bytes = Tiler.Estimate(side, side),
                tiles = new Tile[] { new Tile { cx1 = side, cy1 = side, tw = side, th = side } } };
        }
        static Item Square(int n)
        {
            return new Item { dispW = n, dispH = n, srcW = n, srcH = n, orient = 1, jpeg = true };
        }
        static App Canvas(params Item[] contents)
        {
            App a = new App();
            a.loader = new Loader(IntPtr.Zero, 0);
            a.loader.SetDevice(null, TestBudget);
            a.r.Width = 2560; a.r.Height = 1440; a.r.VramBudget = TestBudget;
            a.uiVisible = false; a.fullscreen = true;
            a.items.AddRange(contents);
            a.refW = contents[0].dispW; a.refH = contents[0].dispH;
            a.Layout(); a.Refit(true);
            return a;
        }

        internal static void CheckWorkspace()
        {
            Item left = Square(7000), center = Square(7000);
            App a = Canvas(left, center);
            a.FitOne(center); a.Refit(true); a.PlanLoading();
            Check(center.wantFull && !left.wantFull, "The focused image must get the only detail slot");
            a.FitOne(left); a.Refit(true); a.PlanLoading();
            Check(left.wantFull && !center.wantFull, "Focus reversal");

            Item border = Square(1000);
            border.preview = Texture(960);
            a = Canvas(border); a.PlanLoading();
            Check(border.wantFull, "A 960px preview cannot represent a native 1000px image");
            foreach (int size in new int[] { 1, 100, 101 })
            {
                Item it = Square(size); it.preview = Texture(size);
                it.previewIsFull = true; it.previewFade = 1;
                a = Canvas(it);
                a.Draw(1.0 / 60);
                Vtx[] v = (Vtx[])typeof(Renderer).GetField("verts", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(a.r);
                Check(v[7].x - v[6].x == size && v[8].y - v[6].y == size, "Native size changed on pixel alignment");
            }
            CheckDelivery(false);
            CheckDelivery(true);
            CheckBusyLoader();
            CheckPreviewRace();
            CheckBudget();
            CheckNeighbours();
            CheckGrowingCanvas();
            CheckLargePhoto();
            CheckFilters();
            CheckBenchmarks();
        }

        static void CheckBusyLoader()
        {
            Item it = Square(480);
            App a = Canvas(it);
            object gate = typeof(Loader).GetField("Lock", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(a.loader);
            a.loader.Publish(new LoadResult { item = it, gen = 1, endsPreview = true, preview = Texture(480) });
            using (ManualResetEvent held = new ManualResetEvent(false), release = new ManualResetEvent(false))
            {
                Thread worker = new Thread(delegate()
                {
                    lock (gate) { held.Set(); release.WaitOne(5000); }
                });
                worker.Start(); held.WaitOne();
                try
                {
                    a.dirty = false; a.PlanLoading(); a.TakeResults();
                    Check(a.planDirty && a.dirty && a.loader.HaveResults, "The frame waited on a busy worker or lost a wakeup");
                }
                finally { release.Set(); worker.Join(); }
            }
            a.TakeResults(); a.PlanLoading();
            Check(!a.planDirty && !a.loader.HaveResults && it.preview != null, "The handoff did not retry");
        }

        static void CheckDelivery(bool full)
        {
            Item it = Square(full ? 1200 : 480);
            if (full) it.preview = Texture(960);
            App a = Canvas(it); a.PlanLoading();
            Loader.Job job;
            Check(a.loader.Pick(out job) && job.full == full, "Initial job");
            TexSet tex = Texture(it.srcW); tex.owner = a.loader;
            // A queued copy of the same work must observe either busy or the attached texture.
            it.busyPreview = it.busyFull = false;
            a.loader.Queue(it, !full); a.loader.Submit();
            it.busyPreview = !full; it.busyFull = full;
            a.loader.Publish(new LoadResult { item = it, gen = 1, endsPreview = !full, endsFull = full,
                preview = full ? null : tex, full = full ? tex : null });
            a.loader.Take(a.results, 1);
            Check(!a.loader.Pick(out job), "Completed work could be selected twice");
            Check((full ? it.full : it.preview) == tex, "Result not attached atomically");
            Free(it);
            Check(a.loader.GpuBytes == 0, "Reservation did not follow the texture through release");
        }

        static void CheckPreviewRace()
        {
            Item it = Square(1200); it.jpeg = false;
            App a = Canvas(it);
            it.wantPreview = true; it.cap = 960;
            a.loader.Queue(it, true); a.loader.Submit();
            // A zoom requests both resolutions as a worker takes the old preview-only job.
            it.wantFull = true;
            a.loader.Queue(it, true); a.loader.Queue(it, false);
            Loader.Job job;
            Check(a.loader.Pick(out job) && !job.full, "Expected original preview job");
            a.loader.Submit();
            Check(!a.loader.Pick(out job), "Second job duplicated the busy preview");
            TexSet preview = Texture(960); preview.owner = a.loader;
            a.loader.Publish(new LoadResult { item = it, gen = 1, endsPreview = true, preview = preview });
            a.planDirty = false; a.TakeResults(); a.PlanLoading();
            Check(a.loader.Pick(out job) && job.full && !job.preview, "Lost detail request after zoom");
            TexSet stale = Texture(1200); stale.owner = a.loader;
            a.loader.SetDevice(null, TestBudget);
            a.loader.Publish(new LoadResult { item = it, gen = 1, endsFull = true, full = stale });
            a.TakeResults(); Free(it);
            Check(!it.busyFull && it.full == null && a.loader.GpuBytes == 0, "Old device result retained");
        }

        static void CheckBudget()
        {
            Item[] many = new Item[1000];
            for (int i = 0; i < many.Length; i++) many[i] = Square(2000);
            App a = Canvas(many); a.PlanLoading();
            Loader.Job job;
            int picked = 0;
            while (a.loader.Pick(out job)) picked++;
            Check(picked == many.Length && a.loader.GpuBytes <= TestBudget / 3, "Overview exceeded its allowance");

            Item huge = Square(20000); huge.jpeg = false; huge.cap = 960; huge.wantPreview = true;
            a = Canvas(huge); a.loader.SetDevice(null, 4L << 30);
            a.loader.Queue(huge, true); a.loader.Submit();
            Check(a.loader.Pick(out job) && !job.full && job.cpu < 4L << 20, "Offscreen image allocated a full decode");
            huge.wantFull = true; a.loader.Queue(huge, false); a.loader.Submit();
            Check(a.loader.Pick(out job) && job.w < 20000 && a.loader.CpuBytes <= 1500L << 20, "Single job bypassed CPU limit");

            Item existing = Square(960); existing.preview = Texture(960);
            a = Canvas(existing); a.PlanLoading();
            a.ahead = new AddBatch { ready = true, files = new List<string>(new string[1000]) };
            for (int i = 0; i < 128; i++) a.ahead.items.Add(Square(1200));
            a.LoadAhead(a.ahead); a.PlanLoading();
            Check(existing.preview != null && existing.cap == 960, "Hover changed the committed thumbnail tier");
            a.CancelAhead(); a.PlanLoading();
            while (a.loader.Pick(out job)) Check(!job.item.removed, "Cancelled work still queued");
        }

        // Joined images of odd size must touch exactly at 100 %, wherever the window happens to put them.
        static void CheckNeighbours()
        {
            foreach (int width in new int[] { 1898, 1899, 1900, 1901 })
            {
                Item left = Square(301), right = Square(300); left.dispH = left.srcH = 300;
                foreach (Item it in new Item[] { left, right }) { it.preview = Texture(300); it.previewIsFull = true; it.previewFade = 1; }
                App a = Canvas(left, right); a.r.Width = width; a.Refit(true); a.Draw(1.0 / 60);
                Vtx[] v = (Vtx[])typeof(Renderer).GetField("verts", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(a.r);
                Check(v[7].x - v[6].x == 301 && v[13].x - v[12].x == 300, "Native width changed next to another image");
                Check(v[7].x == v[12].x, "Gap or overlap between joined images in a window " + width + " wide");
            }
        }

        // Adding images one at a time must never take away a picture that is already on the canvas.
        static void CheckGrowingCanvas()
        {
            Item[] start = new Item[30];
            for (int i = 0; i < start.Length; i++) { start[i] = Square(2000); start[i].preview = Texture(960); }
            App a = Canvas(start); a.PlanLoading();
            int replaced = 0;
            for (int added = 0; added < 130; added++)
            {
                a.items.Add(Square(2000)); a.Layout(); a.Refit(true);
                for (int round = 0; round < 4; round++)
                {
                    a.PlanLoading();
                    foreach (Item it in start) Check(it.preview != null, "A visible picture disappeared when the canvas grew to " + a.items.Count);
                    Loader.Job job;
                    while (a.loader.Pick(out job))
                    {
                        if (!job.preview) continue;
                        if (job.item.preview != null) replaced++;
                        TexSet small = Texture(job.pw); small.owner = a.loader;
                        a.loader.Publish(new LoadResult { item = job.item, gen = 1, endsPreview = true, preview = small });
                    }
                    a.TakeResults();
                }
                long total = 0; foreach (Item it in a.items) { Check(it.preview != null, "A new picture did not load"); total += it.preview.bytes; }
                Check(total <= TestBudget / 3, "The overview outgrew its share of memory");
            }
            Check(replaced > 0 && replaced < 400, "Growing the canvas reloaded far too many previews: " + replaced);
        }

        static void CheckLargePhoto()
        {
            const long Six = 6L << 30;
            Item phone = new Item { srcW = 16320, srcH = 12240, dispW = 16320, dispH = 12240, orient = 1, jpeg = true };
            Check(Loader.Reduction(phone, Six) == 1, "A 200 MP JPEG lost its full resolution");
            phone.jpeg = false;
            Check(Loader.Reduction(phone, Six) == 1, "A 200 MP PNG lost its full resolution");
            // The largest image that is accepted unreduced still has to pass the decode limit.
            foreach (bool jpeg in new bool[] { true, false })
                for (int side = 13000; side <= 40000; side += 500)
                {
                    Item it = Square(side); it.jpeg = jpeg;
                    App a = Canvas(it); a.loader.SetDevice(null, 64L << 30); a.r.VramBudget = 64L << 30;
                    it.cap = 960; it.wantPreview = it.wantFull = true;
                    a.loader.Queue(it, false); a.loader.Queue(it, true); a.loader.Submit();
                    Loader.Job job; bool full = false;
                    while (a.loader.Pick(out job)) full |= job.full;
                    Check(full, "An image of " + side + " x " + side + " could never be decoded");
                }
        }

        // The two menus and shortcuts must change only their own side of 100%.
        static void CheckFilters()
        {
            Renderer.CompileShaders(); Renderer.CompileFilters();
            App a = Canvas(Square(500));
            Ps[] up = { Ps.Image, Ps.Image, Ps.Image, Ps.Mitchell, Ps.Cubic, Ps.Lanczos, Ps.LanczosLimited };
            Ps[] down = { Ps.Image, Ps.Trilinear, Ps.Area };
            Check(FilterNames.Length == up.Length && FilterNotes.Length == up.Length &&
                Enum.GetValues(typeof(Upscale)).Length == up.Length, "Missing enlargement option");
            Check(ReductionNames.Length == down.Length && ReductionNotes.Length == down.Length &&
                Enum.GetValues(typeof(Downscale)).Length == down.Length, "Missing reduction option");
            for (int i = 0; i < up.Length; i++)
            {
                a.SelectFilter(i);
                Check((int)a.r.Filter == i && a.toast.Contains(FilterNames[i]), "Enlargement selection " + i);
                for (int j = 0; j < down.Length; j++)
                {
                    a.SelectReduction(j);
                    Check((int)a.r.ReductionFilter == j && a.toast.Contains(ReductionNames[j]), "Reduction selection " + j);
                    Check(a.r.ImageShader(true, 3) == up[i], "Enlargement changed with reduction setting");
                    Check(a.r.ImageShader(true, 1) == Ps.Image, "Filtered native image");
                    Check(a.r.ImageShader(false, 3) == Ps.Image, "Wide filter on a temporary preview");
                    Check(a.r.ImageShader(true, .5f) == down[j] && a.r.ImageShader(false, .5f) == down[j],
                        "Inconsistent reduction on preview and full textures");
                }
            }
            a.NextFilter(1);
            Check(a.r.Filter == Upscale.Auto && a.r.ReductionFilter == Downscale.Area, "U wraparound");
            a.NextReduction(1);
            Check(a.r.Filter == Upscale.Auto && a.r.ReductionFilter == Downscale.Auto, "D wraparound");
            a.NextFilter(-1);
            Check(a.r.Filter == Upscale.LanczosLimited && a.r.ReductionFilter == Downscale.Auto, "Shift+U wraparound");
            a.NextReduction(-1);
            Check(a.r.Filter == Upscale.LanczosLimited && a.r.ReductionFilter == Downscale.Area, "Shift+D wraparound");
        }

        static void CheckBenchmarks()
        {
            Upscale up; Downscale down;
            Check(ReadFilter("lanczoslimited", out up) && up == Upscale.LanczosLimited &&
                ReadFilter("Area", out down) && down == Downscale.Area, "Filter arguments");
            Check(!ReadFilter("Trilinear", out up) && !ReadFilter("Nearest", out down) &&
                !ReadFilter("1", out up) && !ReadFilter("Auto,Area", out down), "Invalid filter arguments");
            Item ok = Square(500), failed = Square(100);
            ok.preview = Texture(500); ok.previewIsFull = true; failed.failed = true;
            App a = Canvas(ok, failed);
            Coverage c = a.MeasureCoverage();
            Check(c.failed == 1 && c.ready == 1 && c.native == 1 && c.faded == 0, "Failure or fade counted as displayed");
            a.benchEpoch = Stopwatch.GetTimestamp() - 30 * Stopwatch.Frequency;
            Check(a.BenchmarkExpired(), "Load deadline ignored");
        }

        internal static void CheckDevice()
        {
            // Exercise the complete WIC -> GPU -> result queue -> Clear path on a real device.
            string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".png");
            App a = new App();
            try
            {
                using (System.Drawing.Bitmap bmp = new System.Drawing.Bitmap(1200, 1200))
                    bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
                a.r.CreateDevice(); a.r.Width = 1600; a.r.Height = 1400; a.r.VramBudget = TestBudget;
                a.loader = new Loader(IntPtr.Zero, 2); a.loader.SetDevice(a.r.device, TestBudget);
                Item it = new Item { path = file };
                Wic.ReadHeader(it); a.items.Add(it); a.Layout(); a.Refit(true); a.PlanLoading();
                Stopwatch timer = Stopwatch.StartNew();
                while (it.full == null || it.preview == null)
                {
                    if (timer.Elapsed.TotalSeconds > 10 || it.failed) throw new Exception("WIC loader did not settle");
                    Thread.Sleep(2); a.TakeResults(); a.PlanLoading();
                }
                Check(a.loader.GpuBytes == it.full.bytes + it.preview.bytes, "Memory counter mismatch");
                a.Clear();
                Check(a.loader.GpuBytes == 0 && a.loader.CpuBytes == 0, "Clear retained a reservation");
            }
            finally
            {
                if (a.loader != null) { a.loader.Stop(); a.loader.SetDevice(null, 0); }
                a.r.Dispose(); System.IO.File.Delete(file);
            }
        }
    }
}
