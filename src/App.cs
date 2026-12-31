// Window, input, canvas view, layout and the frame loop.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using ComTypes = System.Runtime.InteropServices.ComTypes;

[assembly: AssemblyTitle("Image Canvas")]
[assembly: AssemblyProduct("Image Canvas")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.7.2")]

namespace ImageCanvas
{
    struct View { public double s, x, y; }   // screen = canvas * s + (x, y)
    struct Rc { public double x0, y0, x1, y1; }

    sealed unsafe class App : IDropTarget
    {
        const string AppName = "Image Canvas";
        const double ZoomTau = 0.045, FlyTau = 0.085, LayoutTau = 0.075, FadeTime = 0.08;
        static readonly string[] Extensions = { ".jpg", ".jpeg", ".jfif", ".jpe", ".png", ".bmp", ".dib", ".gif", ".tif", ".tiff", ".webp", ".heic", ".heif",
            ".avif", ".jxr", ".wdp", ".ico", ".dds", ".jxl", ".dng", ".cr2", ".cr3", ".nef", ".arw", ".orf", ".rw2", ".raf" };

        enum Mode { None, Pan, Reorder, Button }
        enum Fit { None, All, One }

        IntPtr hwnd; WndProcDelegate proc;
        readonly Renderer r = new Renderer(); readonly Ui ui = new Ui(); Loader loader;
        readonly List<Item> items = new List<Item>();
        readonly List<LoadResult> results = new List<LoadResult>();
        readonly List<AddBatch> batches = new List<AddBatch>();

        View cur, tgt; double viewTau = ZoomTau; bool viewMoving;
        Fit fit = Fit.All; Item fitItem;
        bool horizontal = true, match = true, gap; double refW = 1000, refH = 1000;

        Mode mode; int mx, my, lastX, lastY; bool mouseIn; Cmd hoverCmd, pressed; Item hover, drag;
        bool dropping; int dropIndex;
        bool dirty = true, animating, inFrame, inModal, running = true, uiVisible = true, fullscreen, idle = true;
        WINDOWPLACEMENT savedPlacement; IntPtr savedStyle;
        long lastTick; double lastDt = 1 / 120.0, clock; readonly double freq = Stopwatch.Frequency;
        string toast; double toastEnd; long frameNo;
        IntPtr curArrow, curMove, curHand;
        Bench bench;

        sealed class AddBatch { public string[] paths; public List<Item> items = new List<Item>(); public List<string> failed = new List<string>(); public int index; public bool ready, dropped; public volatile bool cancelled; }

        [STAThread]
        static int Main(string[] args)
        {
            try { return new App().Run(args); }
            catch (Exception e)
            {
                Win.MessageBoxW(IntPtr.Zero, "Image Canvas had to stop.\n\n" + e.Message + "\n\n" + e.StackTrace, AppName, 0x10);
                return 1;
            }
        }

        // ---------------------------------------------------------------- start-up and message loop

        int Run(string[] args)
        {
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            Win.OleInitialize(IntPtr.Zero);
            if (args.Length > 2 && args[0].Equals("--bench"))
            {
                bench = new Bench(double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture), args[2]); r.BeforePresent = delegate { Mark(6); };
                string[] rest = new string[args.Length - 3]; Array.Copy(args, 3, rest, 0, rest.Length); benchFiles = rest; args = new string[0];
            }
            Task deviceTask = Task.Factory.StartNew(delegate { r.CreateDevice(); });
            Task.Factory.StartNew(delegate { Renderer.CompileShaders(); WarmUp(); });
            if (args.Length > 2 && args[0] == "--bench-load")
            {
                loadReport = args[1]; Stats.On = true; if (args[2].StartsWith("hover=")) { loadHover = double.Parse(args[2].Substring(6)) / 1000; args[2] = args[1]; string[] cut = new string[args.Length - 1]; Array.Copy(args, 1, cut, 0, cut.Length); args = cut; } loadFiles = new string[args.Length - 2]; Array.Copy(args, 2, loadFiles, 0, loadFiles.Length); args = new string[0];
            }
            IntPtr inst = Win.GetModuleHandleW(IntPtr.Zero);
            curArrow = Win.LoadCursorW(IntPtr.Zero, (IntPtr)32512); curMove = Win.LoadCursorW(IntPtr.Zero, (IntPtr)32646); curHand = Win.LoadCursorW(IntPtr.Zero, (IntPtr)32649);
            proc = WndProc;
            WNDCLASSEX wc = new WNDCLASSEX(); wc.cbSize = Marshal.SizeOf(typeof(WNDCLASSEX)); wc.style = 8; // double clicks
            wc.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc); wc.hInstance = inst; wc.hCursor = curArrow;
            wc.hIcon = wc.hIconSm = Win.LoadIconW(inst, (IntPtr)32512); wc.lpszClassName = "ImageCanvasWindow";
            wc.hbrBackground = Win.CreateSolidBrush(0x1E1C1C); // canvas colour, so there is never a white flash
            Win.RegisterClassExW(ref wc);
            double sc = Win.GetDpiForSystem() / 96.0;
            hwnd = Win.CreateWindowExW(0, wc.lpszClassName, AppName, 0x00CF0000,
                unchecked((int)0x80000000), 0, (int)(1280 * sc), (int)(820 * sc), IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
            if (hwnd == IntPtr.Zero) throw new Exception("Could not create the window.");
            int dark = 1; Win.DwmSetWindowAttribute(hwnd, 20, ref dark, 4);
            // Show the window at once and let the graphics card get ready meanwhile; files are already being read too.
            if (args.Length > 0) AddFiles(args, int.MaxValue);
            Win.ShowWindow(hwnd, 5); shownAt = SinceStart();
            while (!deviceTask.IsCompleted)
            {
                if (!Pump()) return 0;
                Win.MsgWaitForMultipleObjectsEx(0, IntPtr.Zero, 5, 0x4FF, 4);
            }
            if (deviceTask.IsFaulted) throw deviceTask.Exception.InnerException;
            RECT rc; Win.GetClientRect(hwnd, out rc);
            r.Create(hwnd, rc.right, rc.bottom);
            UiTex.Window = hwnd; ui.SetScale(Win.GetDpiForWindow(hwnd) / 96f);
            UploadGate.SetRefresh(Win.RefreshInterval());
            loader = new Loader(hwnd); loader.SetDevice(r.device, r.VramBudget);
            Com.Check(Win.RegisterDragDrop(hwnd, this), "RegisterDragDrop");
            cur.s = tgt.s = 1; cur.x = tgt.x = r.Width / 2.0; cur.y = tgt.y = r.Height / 2.0;
            ready = true;
            TakeBatches();
            Frame(); readyAt = SinceStart();

            while (running)
            {
                if (!Pump()) break;
                if ((dirty || animating) && !Win.IsIconic(hwnd))
                {
                    r.WaitForFrame(); if (bench != null) bench.Waited();
                    if (!Pump()) break;   // pick up the newest mouse position right before drawing
                    Frame();
                }
                else
                {
                    idle = true; UploadGate.Idle();
                    Win.MsgWaitForMultipleObjectsEx(0, IntPtr.Zero, 0xFFFFFFFF, 0x4FF, 4);
                }
            }
            loader.Stop();
            Win.RevokeDragDrop(hwnd);
            return 0;
        }

        bool ready; double shownAt, readyAt;
        static double SinceStart() { return (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds; }

        // Compiles every method ahead of time in the background, so the first zoom or drag is as smooth as the hundredth.
        static void WarmUp()
        {
            const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            foreach (Type t in typeof(App).Assembly.GetTypes())
            {
                if (t.IsInterface || t.ContainsGenericParameters) continue;
                foreach (MethodInfo m in t.GetMethods(All))
                    if (!m.IsAbstract && m.GetMethodBody() != null)
                        try { System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(m.MethodHandle); } catch (Exception) { }
            }
        }

        bool Pump()
        {
            MSG m;
            while (Win.PeekMessageW(out m, IntPtr.Zero, 0, 0, 1))
            {
                if (m.message == Win.WM_QUIT) { running = false; return false; }
                Win.TranslateMessage(ref m); Win.DispatchMessageW(ref m);
                if (m.message == Win.WM_PAINT) break; // only sent when nothing else is waiting; drawing must get its turn now
            }
            return true;
        }

        // ---------------------------------------------------------------- adding, removing, ordering

        void AddFiles(string[] paths, int index) { Prepare(paths, index, true); }

        // Reads the headers in the background. With dropped = false the files are only hovering over the window:
        // they are loaded ahead of time and thrown away again if the pointer leaves.
        AddBatch Prepare(string[] paths, int index, bool dropped)
        {
            AddBatch b = new AddBatch(); b.paths = paths; b.index = index; b.dropped = dropped;
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<string> files = new List<string>();
                foreach (string p in paths)
                {
                    try
                    {
                        if (Directory.Exists(p)) { foreach (string f in Directory.GetFiles(p)) if (IsImage(f)) files.Add(f); }
                        else files.Add(Path.GetFullPath(p));
                    }
                    catch (Exception) { b.failed.Add(p); }
                }
                files.Sort(ByName);
                Item[] made = new Item[files.Count];
                ParallelOptions po = new ParallelOptions(); po.MaxDegreeOfParallelism = 16;
                Parallel.For(0, files.Count, po, delegate(int i)
                {
                    if (b.cancelled) return;
                    Item it = new Item(); it.path = files[i]; it.name = Path.GetFileName(files[i]);
                    long s0 = Stats.Now();
                    try { Wic.ReadHeader(it); made[i] = it; } catch (Exception) { }
                    Stats.Add(0, s0);
                });
                for (int i = 0; i < made.Length; i++) if (made[i] != null) b.items.Add(made[i]); else b.failed.Add(files[i]);
                lock (batches) batches.Add(b);
                Win.PostMessageW(hwnd, Win.WM_APP_ADD, IntPtr.Zero, IntPtr.Zero);
            });
            return b;
        }

        static bool IsImage(string f) { return Array.IndexOf(Extensions, Path.GetExtension(f).ToLowerInvariant()) >= 0; }
        static int ByName(string a, string b)
        {
            int c = Win.StrCmpLogicalW(Path.GetFileName(a), Path.GetFileName(b));
            return c != 0 ? c : Win.StrCmpLogicalW(a, b);
        }

        void TakeBatches()
        {
            while (true)
            {
                AddBatch b;
                lock (batches) { if (batches.Count == 0) return; b = batches[0]; batches.RemoveAt(0); }
                b.ready = true;
                if (b.dropped) Insert(b); else if (!b.cancelled) LoadAhead(b);
            }
        }

        void Insert(AddBatch b)
        {
            if (b == ahead) ahead = null;
            if (b.items.Count > 0)
            {
                bool first = items.Count == 0;
                if (first) { refW = b.items[0].dispW; refH = b.items[0].dispH; }
                items.InsertRange(Math.Max(0, Math.Min(b.index, items.Count)), b.items);
                foreach (Item it in b.items)
                {
                    if (it.preview != null) it.previewFade = 1; if (it.full != null) it.fullFade = 1; // loaded while hovering: simply there
                    if (it.failed) b.failed.Add(it.path);
                }
                Layout();
                if (first) { fit = Fit.All; Refit(true); } else if (fit == Fit.All) Refit(false);
                PlanLoading(); // decide what is needed before the loader sees the new images, so nothing is decoded twice
                lock (loader.Lock) SyncLoader();
                UpdateTitle();
            }
            if (b.failed.Count > 0) CouldNotOpen(b.failed);
            dirty = true;
        }

        // The files being dragged over the window, if any.
        AddBatch ahead;
        void LoadAhead(AddBatch b)
        {
            if (b.items.Count == 0) return;
            if (items.Count == 0) { refW = b.items[0].dispW; refH = b.items[0].dispH; }
            // Work out how large they would be if dropped now, then put the layout back.
            List<Item> all = new List<Item>(items); all.InsertRange(Math.Max(0, Math.Min(dropIndex, all.Count)), b.items);
            Arrange(all); double s = items.Count == 0 || fit == Fit.All ? FitView(all, null).s : tgt.s; long planned = 0; int n = 0;
            foreach (Item it in b.items)
            {
                it.placed = false; it.onScreen = true; it.priority = n++;
                long bytes = Loader.FullBytes(it, r.VramBudget);
                it.wantFull = Math.Max(it.tw, it.th) * s > 960 * 1.05 && planned + bytes < Math.Min(1L << 30, r.VramBudget / 2);
                if (it.wantFull) planned += bytes;
            }
            Arrange(items);
            lock (loader.Lock) SyncLoader();
        }
        void CancelAhead()
        {
            if (ahead == null) return;
            AddBatch b = ahead; ahead = null; b.cancelled = true;
            if (!b.ready) return;
            lock (loader.Lock) { foreach (Item it in b.items) it.removed = true; SyncLoader(); }
            foreach (Item it in b.items) Free(it);
        }

        void CouldNotOpen(List<string> files)
        {
            string names = Path.GetFileName(files[0]);
            if (files.Count > 1) names += ", " + Path.GetFileName(files[1]);
            if (files.Count > 2) names += " and " + (files.Count - 2) + " more";
            Toast("Couldn't open " + names);
        }
        void Toast(string s) { toast = s; toastEnd = clock + 5; dirty = true; }

        // Call with loader.Lock held.
        void SyncLoader()
        {
            loader.Items.Clear(); loader.Items.AddRange(items);
            if (ahead != null && ahead.ready) loader.Items.AddRange(ahead.items);
            Monitor.PulseAll(loader.Lock);
        }

        void Remove(Item it)
        {
            lock (loader.Lock) { it.removed = true; items.Remove(it); SyncLoader(); }
            Free(it); if (hover == it) hover = null; if (drag == it) EndMode();
            if (fitItem == it) { fitItem = null; fit = Fit.None; }
            Layout(); if (fit == Fit.All) Refit(false);
            UpdateTitle(); dirty = true;
        }
        void Clear()
        {
            Item[] all = items.ToArray();
            lock (loader.Lock) { foreach (Item it in all) it.removed = true; items.Clear(); SyncLoader(); }
            foreach (Item it in all) Free(it);
            hover = null; EndMode(); fit = Fit.All; fitItem = null; UpdateTitle(); dirty = true;
        }
        static void Free(Item it)
        {
            if (it.preview != null) { it.preview.Release(); it.preview = null; }
            if (it.full != null) { it.full.Release(); it.full = null; }
        }

        void Reorder(Action<List<Item>> change)
        {
            lock (loader.Lock) { change(items); SyncLoader(); }
            Layout(); if (fit != Fit.None) Refit(false); dirty = true;
        }
        void MoveTo(Item it, int index)
        {
            Reorder(delegate(List<Item> l) { l.Remove(it); l.Insert(Math.Max(0, Math.Min(index, l.Count)), it); });
        }
        void SortByDate()
        {
            Dictionary<Item, DateTime> t = new Dictionary<Item, DateTime>();
            foreach (Item it in items) { DateTime d; try { d = File.GetLastWriteTimeUtc(it.path); } catch (Exception) { d = DateTime.MinValue; } t[it] = d; }
            Reorder(delegate(List<Item> l) { l.Sort(delegate(Item a, Item b) { int c = t[a].CompareTo(t[b]); return c != 0 ? c : ByName(a.path, b.path); }); });
        }

        void UpdateTitle()
        {
            Win.SetWindowTextW(hwnd, items.Count == 0 ? AppName : items.Count == 1 ? items[0].name + " - " + AppName : items.Count + " images - " + AppName);
        }

        void Layout() { Arrange(items); dirty = true; }
        void Arrange(List<Item> list)
        {
            double pos = 0, g = gap ? (horizontal ? refH : refW) * 0.02 : 0;
            foreach (Item it in list)
            {
                double k = match ? (horizontal ? refH / it.dispH : refW / it.dispW) : 1;
                it.tw = it.dispW * k; it.th = it.dispH * k;
                if (horizontal) { it.tx = pos; it.ty = -it.th / 2; pos = it.tx + it.tw + g; }
                else { it.ty = pos; it.tx = -it.tw / 2; pos = it.ty + it.th + g; }
                if (!it.placed) { it.x = it.tx; it.y = it.ty; it.w = it.tw; it.h = it.th; it.placed = true; }
            }
        }

        // ---------------------------------------------------------------- view

        double MinUnits() { return MinUnits(items); }
        static double MinUnits(List<Item> list) { double m = double.MaxValue; foreach (Item it in list) m = Math.Min(m, it.UnitsPerPixel); return list.Count == 0 ? 1 : m; }

        View FitView(Item one) { return FitView(items, one); }
        View FitView(List<Item> list, Item one)
        {
            Rc b = new Rc();
            if (one != null) { b.x0 = one.tx; b.y0 = one.ty; b.x1 = one.tx + one.tw; b.y1 = one.ty + one.th; }
            else
            {
                b.x0 = b.y0 = double.MaxValue; b.x1 = b.y1 = double.MinValue;
                foreach (Item it in list) { b.x0 = Math.Min(b.x0, it.tx); b.y0 = Math.Min(b.y0, it.ty); b.x1 = Math.Max(b.x1, it.tx + it.tw); b.y1 = Math.Max(b.y1, it.ty + it.th); }
            }
            double m = (fullscreen ? 0 : 20) * ui.S, bottom = uiVisible ? 72 * ui.S : m, top = m;
            double aw = Math.Max(50, r.Width - 2 * m), ah = Math.Max(50, r.Height - top - bottom);
            View v; v.s = Math.Min(aw / (b.x1 - b.x0), ah / (b.y1 - b.y0));
            v.s = Math.Min(v.s, 1 / (one != null ? one.UnitsPerPixel : MinUnits(list))); // never enlarge beyond 100 %
            v.x = r.Width / 2.0 - (b.x0 + b.x1) / 2 * v.s; v.y = top + ah / 2 - (b.y0 + b.y1) / 2 * v.s;
            return v;
        }
        void Refit(bool instant)
        {
            if (items.Count == 0 || fit == Fit.None) return;
            tgt = FitView(fit == Fit.One ? fitItem : null); viewTau = FlyTau;
            if (instant) cur = tgt; else viewMoving = true;
            dirty = true;
        }
        void FitAll() { fit = Fit.All; fitItem = null; Refit(false); }
        void FitOne(Item it) { if (it == null) return; fit = Fit.One; fitItem = it; Refit(false); }

        // Zoom so that whatever is under (px, py) stays exactly there.
        void ZoomAt(double px, double py, double s, double tau)
        {
            if (items.Count == 0) return;
            double cx = (px - cur.x) / cur.s, cy = (py - cur.y) / cur.s, all = FitView(null).s;
            s = Math.Max(Math.Min(all * 0.25, 0.05 / MinUnits()), Math.Min(64 / MinUnits(), s));
            tgt.s = s; tgt.x = px - cx * s; tgt.y = py - cy * s;
            viewTau = tau; viewMoving = true; fit = Fit.None; fitItem = null; dirty = true;
        }
        void Pan(double dx, double dy)
        {
            if (dx == 0 && dy == 0) return;
            lastPan = clock; cur.x += dx; cur.y += dy; tgt.x += dx; tgt.y += dy; fit = Fit.None; fitItem = null; dirty = true;
        }
        void ActualSize()
        {
            Item f = Focus(); if (f == null) return;
            bool over = mouseIn && hover != null;
            ZoomAt(over ? mx : r.Width / 2.0, over ? my : r.Height / 2.0, 1 / f.UnitsPerPixel, FlyTau);
        }
        void Step(int dir)
        {
            if (items.Count == 0) return;
            int i = fit == Fit.One ? items.IndexOf(fitItem) + dir : (fit == Fit.All ? (dir > 0 ? 0 : items.Count - 1) : items.IndexOf(Focus()) + dir);
            FitOne(items[Math.Max(0, Math.Min(items.Count - 1, i))]);
        }

        Rc Screen(Item it)
        {
            Rc a; a.x0 = it.x * cur.s + cur.x; a.y0 = it.y * cur.s + cur.y; a.x1 = (it.x + it.w) * cur.s + cur.x; a.y1 = (it.y + it.h) * cur.s + cur.y;
            return a;
        }
        Item ItemAt(int px, int py)
        {
            foreach (Item it in items) { Rc a = Screen(it); if (px >= a.x0 && px < a.x1 && py >= a.y0 && py < a.y1) return it; }
            return null;
        }
        // The image the zoom figure refers to: under the pointer, otherwise nearest to the middle of the window.
        Item Focus()
        {
            if (hover != null) return hover;
            Item best = null; double bd = double.MaxValue;
            foreach (Item it in items)
            {
                Rc a = Screen(it); double dx = Math.Max(0, Math.Max(a.x0 - r.Width / 2.0, r.Width / 2.0 - a.x1)), dy = Math.Max(0, Math.Max(a.y0 - r.Height / 2.0, r.Height / 2.0 - a.y1));
                if (dx + dy < bd) { bd = dx + dy; best = it; }
            }
            return best;
        }
        int IndexAt(int px, int py)
        {
            double p = horizontal ? (px - cur.x) / cur.s : (py - cur.y) / cur.s; int n = 0;
            foreach (Item it in items) if ((horizontal ? it.tx + it.tw / 2 : it.ty + it.th / 2) < p) n++;
            return n;
        }

        // ---------------------------------------------------------------- one frame

        void Frame()
        {
            if (inFrame) return;
            inFrame = true;
            try
            {
                long t0 = Stopwatch.GetTimestamp(); double dt = (t0 - lastTick) / freq; lastTick = t0;
                if (idle || dt <= 0) dt = lastDt; else { dt = Math.Min(dt, 0.25); lastDt = Math.Min(dt, 1 / 30.0); }
                idle = false; clock += dt; frameNo++; dirty = false; animating = false;

                Mark(0); if (Moving()) UploadGate.Frame(dt); else UploadGate.Idle(); TakeResults(); Mark(1);
                if (loadReport != null) LoadStep();
                if (bench != null) BenchStep(t0);
                UpdateView(dt); UpdateItems(dt);
                if (mode == Mode.Reorder) UpdateReorder(dt);
                Mark(2); UpdateHover(); Mark(3);
                PlanLoading(); Mark(4);
                Draw(dt); Mark(5);
                if (toast != null) animating = true;
                if (bench != null) { animating = true; bench.Cpu((Stopwatch.GetTimestamp() - t0) / freq); }
                if (!r.End()) Recover();
                if (bench != null) bench.Drawn();
                if (bench != null) { if (items.Count > 0) bench.Check(freq, clock - benchStart); }
            }
            finally { inFrame = false; }
        }

        // Loading only has to be considerate while something moves on screen.
        double lastPan = -1; bool layoutMoving;
        bool Moving() { return viewMoving || layoutMoving || mode == Mode.Pan || mode == Mode.Reorder || clock - lastPan < 0.15 || bench != null; }

        void Mark(int i) { if (bench != null) bench.Mark(i); }

        void UpdateView(double dt)
        {
            if (!viewMoving) return;
            double k = 1 - Math.Exp(-dt / viewTau), ratio = Math.Log(tgt.s / cur.s), f = k;
            // Moving the offset in proportion to the scale keeps the anchor point perfectly still during a zoom.
            if (Math.Abs(ratio) > 1e-5) { double s = cur.s * Math.Exp(ratio * k); f = (s - cur.s) / (tgt.s - cur.s); cur.s = s; }
            cur.x += (tgt.x - cur.x) * f; cur.y += (tgt.y - cur.y) * f;
            if (Math.Abs(ratio) < 2e-4 && Math.Abs(tgt.x - cur.x) < .1 && Math.Abs(tgt.y - cur.y) < .1) { cur = tgt; viewMoving = false; }
            else animating = true;
            dirty |= !viewMoving;
        }

        void UpdateItems(double dt)
        {
            double k = 1 - Math.Exp(-dt / LayoutTau), eps = 0.2 / cur.s; layoutMoving = false;
            foreach (Item it in items)
            {
                if (it.x != it.tx || it.y != it.ty || it.w != it.tw || it.h != it.th)
                {
                    it.x += (it.tx - it.x) * k; it.y += (it.ty - it.y) * k; it.w += (it.tw - it.w) * k; it.h += (it.th - it.h) * k;
                    if (Math.Abs(it.x - it.tx) < eps && Math.Abs(it.y - it.ty) < eps && Math.Abs(it.w - it.tw) < eps && Math.Abs(it.h - it.th) < eps)
                    { it.x = it.tx; it.y = it.ty; it.w = it.tw; it.h = it.th; dirty = true; }
                    else animating = layoutMoving = true;
                }
                if (it.preview != null && it.previewFade < 1) { it.previewFade = (float)Math.Min(1, it.previewFade + dt / FadeTime); animating = true; }
                if (it.full != null && it.fullFade < 1) { it.fullFade = (float)Math.Min(1, it.fullFade + dt / FadeTime); animating = true; }
            }
        }

        void UpdateReorder(double dt)
        {
            // Near the window edge the canvas scrolls along, so an image can be carried further than one screen.
            double edge = 48 * ui.S, v = 0, p = horizontal ? mx : my, size = horizontal ? r.Width : r.Height;
            if (p < edge) v = (edge - p) / edge; else if (p > size - edge) v = -(p - size + edge) / edge;
            if (v != 0) { v = Math.Max(-1, Math.Min(1, v)) * 1400 * ui.S * dt; Pan(horizontal ? v : 0, horizontal ? 0 : v); animating = true; }
            double c = horizontal ? (mx - cur.x) / cur.s : (my - cur.y) / cur.s; int i = items.IndexOf(drag), j = i;
            while (j < items.Count - 1 && c > Mid(items[j + 1])) j++;
            if (j == i) while (j > 0 && c < Mid(items[j - 1])) j--;
            if (j != i)
            {
                lock (loader.Lock) { items.RemoveAt(i); items.Insert(j, drag); SyncLoader(); }
                Layout(); animating = true;
            }
        }
        double Mid(Item it) { return horizontal ? it.tx + it.tw / 2 : it.ty + it.th / 2; }

        void UpdateHover()
        {
            if (mode != Mode.None) return;
            hoverCmd = Cmd.None; Item h = null;
            if (mouseIn && !dropping)
            {
                if (uiVisible && ui.BarRect.Contains(mx, my)) hoverCmd = ui.HitBar(mx, my);
                else if (hover != null && ui.ChipRect.Contains(mx, my)) { h = hover; hoverCmd = mx > ui.ChipRect.Right - 28 * ui.S ? Cmd.ChipClose : Cmd.ChipGrip; }
                else h = ItemAt(mx, my);
            }
            hover = h;
        }

        // Where an image will be once all animations have finished.
        Rc Target(Item it)
        {
            Rc a; a.x0 = it.tx * tgt.s + tgt.x; a.y0 = it.ty * tgt.s + tgt.y; a.x1 = (it.tx + it.tw) * tgt.s + tgt.x; a.y1 = (it.ty + it.th) * tgt.s + tgt.y;
            return a;
        }
        bool Within(Rc a, double margin) { double mw = r.Width * margin, mh = r.Height * margin; return a.x1 > -mw && a.y1 > -mh && a.x0 < r.Width + mw && a.y0 < r.Height + mh; }

        // Decides which images need full resolution right now and frees what has not been needed for longest.
        void PlanLoading()
        {
            bool wake = false; long planned = 0; double cx = r.Width / 2.0, cy = r.Height / 2.0;
            foreach (Item it in items)
            {
                Rc a = Screen(it), z = Target(it);
                bool on = Within(a, 0) || Within(z, 0), nearNow = Within(a, .5), nearSoon = Within(z, .5);
                double dx = Math.Max(0, Math.Max(z.x0 - cx, cx - z.x1)), dy = Math.Max(0, Math.Max(z.y0 - cy, cy - z.y1));
                it.priority = dx + dy; it.onScreen = on;
                bool want = false;
                if ((nearNow || nearSoon) && !it.previewIsFull)
                {
                    double have = it.preview != null ? Math.Max(it.preview.w, it.preview.h) : 960;
                    want = Math.Max(nearNow ? Math.Max(a.x1 - a.x0, a.y1 - a.y0) : 0, nearSoon ? Math.Max(z.x1 - z.x0, z.y1 - z.y0) : 0) > have * 1.05;
                    if (want)
                    {
                        long b = Loader.FullBytes(it, r.VramBudget);
                        if (planned > 0 && planned + b > r.VramBudget) want = false; else planned += b;
                    }
                }
                if (want) it.lastUsed = frameNo;
                if (want && !it.wantFull && it.full == null) wake = true;
                it.wantFull = want;
            }
            if (wake) loader.Wake();
        }

        void TakeResults()
        {
            results.Clear();
            if (!loader.Take(results)) return;
            List<string> failed = null;
            foreach (LoadResult x in results)
            {
                Item it = x.item;
                if (x.error != null)
                {
                    it.failed = true;
                    if (!it.placed) continue; // still hovering; reported when dropped
                    if (failed == null) failed = new List<string>(); failed.Add(it.path);
                    continue;
                }
                if (x.preview != null) { it.preview = x.preview; it.alpha = x.alpha; it.previewIsFull = x.previewIsFull; it.previewFade = 0; }
                if (x.full != null) { it.full = x.full; it.fullFade = 0; it.lastUsed = frameNo; }
            }
            if (failed != null) CouldNotOpen(failed);
            long total = 0; foreach (Item it in items) if (it.full != null) total += it.full.bytes;
            while (total > r.VramBudget)
            {
                Item old = null;
                foreach (Item it in items) if (it.full != null && !it.wantFull && (old == null || it.lastUsed < old.lastUsed)) old = it;
                if (old == null) break;
                total -= old.full.bytes; old.full.Release(); old.full = null;
            }
        }

        void Recover()
        {
            // The graphics driver was reset or updated: rebuild everything. The images are simply loaded again.
            loader.SetDevice(null, 0);
            foreach (Item it in items) Free(it);
            if (ahead != null && ahead.ready) foreach (Item it in ahead.items) Free(it);
            ui.Reset(); r.Dispose();
            RECT rc; Win.GetClientRect(hwnd, out rc);
            Exception last = null;
            for (int i = 0; i < 20; i++)
            {
                try { r.Create(hwnd, rc.right, rc.bottom); last = null; break; }
                catch (Exception e) { last = e; r.Dispose(); Thread.Sleep(250); }
            }
            if (last != null) throw last;
            loader.SetDevice(r.device, r.VramBudget); dirty = true;
        }

        // ---------------------------------------------------------------- drawing

        void Draw(double dt)
        {
            r.Begin();
            double step = 32; // canvas grid, always between 22 and 88 pixels apart on screen
            double min = 22 * ui.S; while (step * cur.s < min) step *= 4; while (step * cur.s >= min * 4) step /= 4;
            double px = step * cur.s, major = px * 4;
            r.SetView((float)(cur.x - Math.Floor(cur.x / major) * major), (float)(cur.y - Math.Floor(cur.y / major) * major), (float)px, (float)Math.Min(1, (px - min) / (min * 3)), ui.S);
            r.Quad(Ps.Grid, IntPtr.Zero, 0, 0, r.Width, r.Height, 0, 0, 0, 0, 0, 0, 0, 0, Color4.White(1), 0, 0, 0, 0);

            Item focus = Focus(); double zoom = focus == null ? 0 : focus.w / focus.dispW * cur.s;
            bool snap = !viewMoving && focus != null && Math.Abs(zoom - 1) < 1e-6; // exact pixels at 100 %
            foreach (Item it in items)
            {
                Rc a = Screen(it);
                if (snap) { a.x0 = Math.Round(a.x0); a.y0 = Math.Round(a.y0); a.x1 = Math.Round(a.x1); a.y1 = Math.Round(a.y1); }
                if (a.x1 <= 0 || a.y1 <= 0 || a.x0 >= r.Width || a.y0 >= r.Height) continue;
                DrawItem(it, a, it == drag && mode == Mode.Reorder ? .35f : 1);
            }
            double u = ui.S; Color4 accent = new Color4(0x4084F6, 1);
            if (mode == Mode.Reorder && drag != null)
            {
                Rc a = Screen(drag); r.Outline(a.x0, a.y0, a.x1, a.y1, 2 * u, accent);
                double k = 170 * u / Math.Max(drag.dispW, drag.dispH), w = drag.dispW * k, h = drag.dispH * k; Rc g;
                g.x0 = mx + 14 * u; g.y0 = my + 14 * u; g.x1 = g.x0 + w; g.y1 = g.y0 + h;
                r.Solid(g.x0 - 2 * u, g.y0 - 2 * u, g.x1 + 2 * u, g.y1 + 2 * u, accent); DrawItem(drag, g, 1);
            }
            else if (hover != null && uiVisible && mode == Mode.None && !dropping)
            {
                Rc a = Screen(hover); double x0 = Math.Max(a.x0, 0), y0 = Math.Max(a.y0, 0), room = Math.Min(a.x1, r.Width) - x0 - 16 * u;
                if (room > 60 * u && a.y1 - y0 > 46 * u) ui.DrawChip(r, hover, (float)Math.Round(x0 + 8 * u), (float)Math.Round(y0 + 8 * u), (int)(Math.Min(room, 420 * u) / (8 * u)) * (int)(8 * u), hoverCmd);
                else ui.ChipRect = System.Drawing.RectangleF.Empty;
            }
            else ui.ChipRect = System.Drawing.RectangleF.Empty;

            if (dropping)
            {
                if (items.Count > 0)
                {
                    int i = dropIndex; Rc a = Screen(items[Math.Min(i, items.Count - 1)]);
                    double e = horizontal ? (i < items.Count ? a.x0 : a.x1) : (i < items.Count ? a.y0 : a.y1);
                    if (horizontal) r.Solid(e - 2 * u, a.y0, e + 2 * u, a.y1, accent); else r.Solid(a.x0, e - 2 * u, a.x1, e + 2 * u, accent);
                }
                r.Outline(0, 0, r.Width, r.Height, 3 * u, accent);
            }
            if (items.Count == 0) ui.DrawHint(r, "Drop images here", "or press Ctrl+O to open files");
            if (uiVisible) ui.DrawBar(r, hoverCmd, horizontal, match, gap, zoom <= 0 ? 0 : Math.Max(1, (int)Math.Round(zoom * 100)));
            if (toast != null)
            {
                if (clock > toastEnd) { toast = null; dirty = true; }
                else ui.DrawToast(r, toast, (float)Math.Min(1, (toastEnd - clock) / .3));
            }
        }

        void DrawItem(Item it, Rc a, float alpha)
        {
            if (it.preview == null || it.previewFade < 1) r.Solid(a.x0, a.y0, a.x1, a.y1, new Color4(it.failed ? 0x4A2A2E : 0x2C2C32, alpha));
            if (it.preview == null && it.full == null) return;
            bool useFull = it.full != null && (it.preview == null || Math.Max(a.x1 - a.x0, a.y1 - a.y0) > Math.Max(it.preview.w, it.preview.h) * .9);
            if (it.preview != null && (!useFull || it.fullFade < 1)) DrawSet(it, it.preview, a, alpha * it.previewFade, it.previewIsFull);
            if (useFull) DrawSet(it, it.full, a, alpha * it.fullFade, true);
        }

        void DrawSet(Item it, TexSet t, Rc a, float alpha, bool native)
        {
            bool turned = it.orient >= 5; double w = a.x1 - a.x0, h = a.y1 - a.y0;
            float texel = (float)(w / (turned ? t.h : t.w)); if (!native) texel = Math.Min(texel, 1.5f);
            Color4 c = Color4.White(alpha); float chk = it.alpha ? 1 : 0;
            for (int i = 0; i < t.tiles.Length; i++)
            {
                Tile q = t.tiles[i];
                double X0, Y0, X1, Y1; // tile edges in display space, 0..1
                Forward(it.orient, (double)q.cx0 / t.w, (double)q.cy0 / t.h, out X0, out Y0); Forward(it.orient, (double)q.cx1 / t.w, (double)q.cy1 / t.h, out X1, out Y1);
                if (X0 > X1) { double z = X0; X0 = X1; X1 = z; } if (Y0 > Y1) { double z = Y0; Y0 = Y1; Y1 = z; }
                // Clipping here in double precision keeps extreme zoom levels exact.
                double sx0 = Math.Max(a.x0 + w * X0, -1), sy0 = Math.Max(a.y0 + h * Y0, -1), sx1 = Math.Min(X1 == 1 ? a.x1 : a.x0 + w * X1, r.Width + 1), sy1 = Math.Min(Y1 == 1 ? a.y1 : a.y0 + h * Y1, r.Height + 1);
                if (sx0 >= sx1 || sy0 >= sy1) continue;
                double l = (sx0 - a.x0) / w, rr = (sx1 - a.x0) / w, tp = (sy0 - a.y0) / h, bt = (sy1 - a.y0) / h;
                float ua, va, ub, vb, uc, vc, ud, vd;
                Uv(it.orient, l, tp, t, ref q, out ua, out va); Uv(it.orient, rr, tp, t, ref q, out ub, out vb);
                Uv(it.orient, l, bt, t, ref q, out uc, out vc); Uv(it.orient, rr, bt, t, ref q, out ud, out vd);
                r.Quad(Ps.Image, q.srv, (float)sx0, (float)sy0, (float)sx1, (float)sy1, ua, va, ub, vb, uc, vc, ud, vd, c, q.tw, q.th, texel, chk);
            }
        }

        static void Forward(int o, double x, double y, out double X, out double Y)
        {
            switch (o)
            {
                case 2: X = 1 - x; Y = y; break; case 3: X = 1 - x; Y = 1 - y; break; case 4: X = x; Y = 1 - y; break;
                case 5: X = y; Y = x; break; case 6: X = 1 - y; Y = x; break; case 7: X = 1 - y; Y = 1 - x; break; case 8: X = y; Y = 1 - x; break;
                default: X = x; Y = y; break;
            }
        }
        static void Uv(int o, double X, double Y, TexSet t, ref Tile q, out float u, out float v)
        {
            double x, y;
            switch (o)
            {
                case 2: x = 1 - X; y = Y; break; case 3: x = 1 - X; y = 1 - Y; break; case 4: x = X; y = 1 - Y; break;
                case 5: x = Y; y = X; break; case 6: x = Y; y = 1 - X; break; case 7: x = 1 - Y; y = 1 - X; break; case 8: x = 1 - Y; y = X; break;
                default: x = X; y = Y; break;
            }
            u = (float)((x * t.w - q.tx) / q.tw); v = (float)((y * t.h - q.ty) / q.th);
        }

        // ---------------------------------------------------------------- commands

        void Run(Cmd c)
        {
            switch (c)
            {
                case Cmd.Open: OpenDialog(); break;
                case Cmd.Horizontal: case Cmd.Vertical:
                    if (horizontal != (c == Cmd.Horizontal)) { horizontal = c == Cmd.Horizontal; Layout(); FitAll(); }
                    break;
                case Cmd.Match: match = !match; Layout(); FitAll(); break;
                case Cmd.Gap: gap = !gap; Layout(); if (fit != Fit.None) Refit(false); break;
                case Cmd.Sort: SortMenu(); break;
                case Cmd.FitAll: FitAll(); break;
                case Cmd.Actual: ActualSize(); break;
            }
            dirty = true;
        }

        void OpenDialog()
        {
            const int Cap = 1 << 18; OPENFILENAME o = new OPENFILENAME(); o.lStructSize = Marshal.SizeOf(typeof(OPENFILENAME)); o.hwndOwner = hwnd;
            o.lpstrFilter = "Images\0*" + string.Join(";*", Extensions) + "\0All files\0*.*\0"; o.nFilterIndex = 1; o.lpstrTitle = "Add images";
            o.lpstrFile = Marshal.AllocHGlobal(Cap * 2); o.nMaxFile = Cap; Marshal.WriteInt32(o.lpstrFile, 0);
            o.Flags = 0x00080000 | 0x200 | 0x1000 | 0x800 | 0x4 | 0x8; // explorer style, multi-select, must exist, keep current folder
            try
            {
                inModal = true;
                if (!Win.GetOpenFileNameW(ref o)) return;
                List<string> parts = new List<string>(); char* p = (char*)o.lpstrFile;
                while (*p != 0) { string s = new string(p); parts.Add(s); p += s.Length + 1; }
                if (parts.Count == 1) AddFiles(parts.ToArray(), int.MaxValue);
                else
                {
                    string[] f = new string[parts.Count - 1];
                    for (int i = 0; i < f.Length; i++) f[i] = Path.Combine(parts[0], parts[i + 1]);
                    AddFiles(f, int.MaxValue);
                }
            }
            finally { inModal = false; Marshal.FreeHGlobal(o.lpstrFile); }
        }

        void Paste()
        {
            if (!Win.OpenClipboard(hwnd)) return;
            string[] files = null;
            try { IntPtr h = Win.GetClipboardData(15); if (h != IntPtr.Zero) files = Win.ReadHDrop(h); }
            finally { Win.CloseClipboard(); }
            if (files != null) AddFiles(files, int.MaxValue); else Toast("Copy image files in Explorer first, then paste them here");
        }

        int Menu(int x, int y, params object[] entries)
        {
            IntPtr m = Win.CreatePopupMenu();
            for (int i = 0; i < entries.Length; i += 2)
            {
                string s = (string)entries[i];
                if (s == "-") Win.AppendMenuW(m, 0x800, IntPtr.Zero, null);
                else Win.AppendMenuW(m, (int)entries[i + 1] < 0 ? 1u : 0u, (IntPtr)Math.Abs((int)entries[i + 1]), s);
            }
            POINT p; p.x = x; p.y = y; Win.ClientToScreen(hwnd, ref p);
            inModal = true;
            try { return Win.TrackPopupMenuEx(m, 0x100 | 0x2, p.x, p.y, hwnd, IntPtr.Zero); }
            finally { inModal = false; Win.DestroyMenu(m); dirty = true; }
        }
        void SortMenu()
        {
            int on = items.Count > 1 ? 1 : -1;
            Sort(Menu(mx, my, "By name", 1 * on, "By date modified", 2 * on, "Reverse order", 3 * on));
        }
        void Sort(int c)
        {
            if (c == 1) Reorder(delegate(List<Item> l) { l.Sort(delegate(Item a, Item b) { return ByName(a.path, b.path); }); });
            if (c == 2) SortByDate();
            if (c == 3) Reorder(delegate(List<Item> l) { l.Reverse(); });
        }
        void ContextMenu(int x, int y)
        {
            Item it = ItemAt(x, y);
            if (it == null)
            {
                int on = items.Count > 1 ? 1 : -1, any = items.Count > 0 ? 1 : -1;
                int c = Menu(x, y, "Open images…\tCtrl+O", 10, "Paste files\tCtrl+V", 11, "-", 0, "Sort by name", 1 * on, "Sort by date modified", 2 * on, "Reverse order", 3 * on, "-", 0, "Fit all\tF", 12 * any, "Remove all images", 13 * any);
                if (c == 10) OpenDialog(); else if (c == 11) Paste(); else if (c == 12) FitAll(); else if (c == 13) Clear(); else Sort(c);
                return;
            }
            int i = items.IndexOf(it), prev = i > 0 ? 1 : -1, next = i < items.Count - 1 ? 1 : -1;
            int k = Menu(x, y, "Fit this image\tDouble-click", 1, "Actual size\t1", 2, "-", 0, horizontal ? "Move left" : "Move up", 3 * prev, horizontal ? "Move right" : "Move down", 4 * next,
                "Move to start", 5 * prev, "Move to end", 6 * next, "-", 0, "Show in Explorer", 7, "Remove from canvas\tDel", 8, "Remove all images", 9);
            switch (k)
            {
                case 1: FitOne(it); break; case 2: hover = it; mx = x; my = y; ActualSize(); break;
                case 3: MoveTo(it, i - 1); break; case 4: MoveTo(it, i + 1); break; case 5: MoveTo(it, 0); break; case 6: MoveTo(it, items.Count); break;
                case 7: try { Process.Start("explorer.exe", "/select,\"" + it.path + "\""); } catch (Exception) { } break;
                case 8: Remove(it); break; case 9: Clear(); break;
            }
        }

        void ToggleFullscreen()
        {
            fullscreen = !fullscreen;
            if (fullscreen)
            {
                savedPlacement.length = Marshal.SizeOf(typeof(WINDOWPLACEMENT)); Win.GetWindowPlacement(hwnd, ref savedPlacement);
                savedStyle = Win.GetWindowLongPtrW(hwnd, -16);
                MONITORINFO mi = new MONITORINFO(); mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO)); Win.GetMonitorInfoW(Win.MonitorFromWindow(hwnd, 2), ref mi);
                Win.SetWindowLongPtrW(hwnd, -16, (IntPtr)((long)savedStyle & ~0x00CF0000L));
                Win.SetWindowPos(hwnd, IntPtr.Zero, mi.monitor.left, mi.monitor.top, mi.monitor.right - mi.monitor.left, mi.monitor.bottom - mi.monitor.top, 0x220);
            }
            else
            {
                Win.SetWindowLongPtrW(hwnd, -16, savedStyle); Win.SetWindowPlacement(hwnd, ref savedPlacement);
                Win.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x237);
            }
            dirty = true;
        }

        // ---------------------------------------------------------------- input

        void Begin(Mode m) { mode = m; lastX = mx; lastY = my; Win.SetCapture(hwnd); dirty = true; SetCursor(); }
        void EndMode()
        {
            if (mode == Mode.None) return;
            bool was = mode == Mode.Reorder; mode = Mode.None; drag = null; pressed = Cmd.None; Win.ReleaseCapture(); dirty = true; SetCursor();
            if (was && fit != Fit.None) Refit(false);
        }
        void SetCursor() { Win.SetCursor(mode == Mode.Pan || mode == Mode.Reorder ? curMove : hoverCmd == Cmd.ChipGrip ? curHand : curArrow); }

        void SetMouse(IntPtr l) { long v = (long)l; mx = (short)(v & 0xFFFF); my = (short)((v >> 16) & 0xFFFF); }

        void LeftDown(bool twice)
        {
            UpdateHover();
            if (hoverCmd == Cmd.ChipClose) { Remove(hover); return; }
            if (uiVisible && ui.BarRect.Contains(mx, my)) { pressed = hoverCmd; Begin(Mode.Button); return; }
            if (hover != null && (hoverCmd == Cmd.ChipGrip || Win.Key(0x11))) { drag = hover; Begin(Mode.Reorder); return; }
            if (twice) { if (hover == null || (fit == Fit.One && fitItem == hover)) FitAll(); else FitOne(hover); return; }
            Begin(Mode.Pan);
        }

        void KeyDown(int k)
        {
            bool ctrl = Win.Key(0x11);
            if (ctrl && k == 'O') OpenDialog();
            else if (ctrl && k == 'V') Paste();
            else if (ctrl) return;
            else if (k == 'H') Run(Cmd.Horizontal);
            else if (k == 'V') Run(Cmd.Vertical);
            else if (k == 'M') Run(Cmd.Match);
            else if (k == 'G') Run(Cmd.Gap);
            else if (k == 'F' || k == '0' || k == 0x24) FitAll();
            else if (k == '1') ActualSize();
            else if (k == 0xBB || k == 0x6B) ZoomAt(r.Width / 2.0, r.Height / 2.0, tgt.s * 1.3, ZoomTau);
            else if (k == 0xBD || k == 0x6D) ZoomAt(r.Width / 2.0, r.Height / 2.0, tgt.s / 1.3, ZoomTau);
            else if (k == 0x25 || k == 0x26) Step(-1);
            else if (k == 0x27 || k == 0x28) Step(1);
            else if (k == 0x2E) { UpdateHover(); Item it = hover ?? (fit == Fit.One ? fitItem : null); if (it != null) Remove(it); }
            else if (k == 0x09) { uiVisible = !uiVisible; if (fit != Fit.None) Refit(false); dirty = true; }
            else if (k == 0x7A) ToggleFullscreen();
            else if (k == 0x1B) { if (mode != Mode.None) EndMode(); else if (fullscreen) ToggleFullscreen(); }
        }

        IntPtr WndProc(IntPtr h, uint m, IntPtr w, IntPtr l)
        {
            if (!ready && m != Win.WM_DESTROY) return Win.DefWindowProcW(h, m, w, l);
            switch (m)
            {
                case Win.WM_MOUSEMOVE:
                    SetMouse(l);
                    if (!mouseIn) { mouseIn = true; int* t = stackalloc int[6]; t[0] = 24; t[1] = 2; *(IntPtr*)(t + 2) = hwnd; t[4] = 0; t[5] = 0; Win.TrackMouseEvent(t); }
                    if (mode == Mode.Pan) { Pan(mx - lastX, my - lastY); lastX = mx; lastY = my; }
                    dirty = true; return IntPtr.Zero;
                case Win.WM_MOUSELEAVE: mouseIn = false; dirty = true; return IntPtr.Zero;
                case Win.WM_LBUTTONDOWN: SetMouse(l); mouseIn = true; LeftDown(false); return IntPtr.Zero;
                case Win.WM_LBUTTONDBLCLK: SetMouse(l); mouseIn = true; LeftDown(true); return IntPtr.Zero;
                case Win.WM_MBUTTONDOWN: SetMouse(l); mouseIn = true; if (mode == Mode.None) Begin(Mode.Pan); return IntPtr.Zero;
                case Win.WM_LBUTTONUP:
                case Win.WM_MBUTTONUP:
                    {
                        SetMouse(l); if (mode == Mode.Pan) Pan(mx - lastX, my - lastY);
                        Cmd c = mode == Mode.Button && ui.BarRect.Contains(mx, my) && ui.HitBar(mx, my) == pressed ? pressed : Cmd.None;
                        EndMode(); if (c != Cmd.None) Run(c);
                        return IntPtr.Zero;
                    }
                case Win.WM_CAPTURECHANGED: if (mode != Mode.None && l != hwnd) { mode = Mode.None; drag = null; pressed = Cmd.None; dirty = true; } return IntPtr.Zero;
                case Win.WM_RBUTTONUP: SetMouse(l); if (mode == Mode.None && !(uiVisible && ui.BarRect.Contains(mx, my))) ContextMenu(mx, my); return IntPtr.Zero;
                case Win.WM_MOUSEWHEEL:
                case Win.WM_MOUSEHWHEEL:
                    {
                        POINT p; long v = (long)l; p.x = (short)(v & 0xFFFF); p.y = (short)((v >> 16) & 0xFFFF); Win.ScreenToClient(hwnd, ref p);
                        double d = (short)(((long)w >> 16) & 0xFFFF) / 120.0;
                        if (m == Win.WM_MOUSEHWHEEL) Pan(-d * 90 * ui.S, 0);
                        else if (Win.Key(0x10)) Pan(horizontal ? d * 90 * ui.S : 0, horizontal ? 0 : d * 90 * ui.S);
                        else ZoomAt(p.x, p.y, (viewMoving && viewTau == ZoomTau ? tgt.s : cur.s) * Math.Pow(1.22, d), ZoomTau);
                        return IntPtr.Zero;
                    }
                case Win.WM_SETCURSOR: if (((long)l & 0xFFFF) == 1) { SetCursor(); return (IntPtr)1; } break;
                case Win.WM_KEYDOWN: KeyDown((int)w); return IntPtr.Zero;
                case Win.WM_SIZE:
                    if ((long)w != 1 && r.device != null)
                    {
                        r.Resize((int)((long)l & 0xFFFF), (int)(((long)l >> 16) & 0xFFFF));
                        if (items.Count == 0) { cur.x = tgt.x = r.Width / 2.0; cur.y = tgt.y = r.Height / 2.0; }
                        Refit(true); if (loader != null) { r.WaitForFrame(); Frame(); }
                    }
                    return IntPtr.Zero;
                case Win.WM_ENTERSIZEMOVE: inModal = true; Win.SetTimer(hwnd, (IntPtr)1, 8, IntPtr.Zero); return IntPtr.Zero;
                case Win.WM_EXITSIZEMOVE: inModal = false; Win.KillTimer(hwnd, (IntPtr)1); return IntPtr.Zero;
                case Win.WM_TIMER: if (dirty || animating) { r.WaitForFrame(); Frame(); } return IntPtr.Zero;
                case Win.WM_APP_ADD: TakeBatches(); if (inModal) Frame(); return IntPtr.Zero;
                case Win.WM_APP_LOADED: dirty = true; if (inModal) Frame(); return IntPtr.Zero;
                case Win.WM_DPICHANGED:
                    {
                        ui.SetScale(((long)w & 0xFFFF) / 96f); RECT* n = (RECT*)l;
                        Win.SetWindowPos(hwnd, IntPtr.Zero, n->left, n->top, n->right - n->left, n->bottom - n->top, 0x14); dirty = true;
                        return IntPtr.Zero;
                    }
                case 0x7E: UploadGate.SetRefresh(Win.RefreshInterval()); break; // display mode changed
                case Win.WM_ERASEBKGND: return (IntPtr)1;
                case Win.WM_PAINT: dirty = true; break; // the default handler acknowledges it; ValidateRect alone is not enough for captured windows
                case Win.WM_DESTROY: Win.PostQuitMessage(0); return IntPtr.Zero;
            }
            return Win.DefWindowProcW(h, m, w, l);
        }

        // ---------------------------------------------------------------- drag and drop from Explorer

        static string[] Files(ComTypes.IDataObject d)
        {
            ComTypes.FORMATETC f = new ComTypes.FORMATETC(); f.cfFormat = 15; f.dwAspect = ComTypes.DVASPECT.DVASPECT_CONTENT; f.lindex = -1; f.tymed = ComTypes.TYMED.TYMED_HGLOBAL;
            if (d.QueryGetData(ref f) != 0) return null;
            ComTypes.STGMEDIUM s; d.GetData(ref f, out s);
            try { return Win.ReadHDrop(s.unionmember); } finally { Win.ReleaseStgMedium(ref s); }
        }
        void DropFiles(string[] files)
        {
            AddBatch b = ahead;
            bool same = b != null && b.paths.Length == files.Length;
            for (int i = 0; same && i < files.Length; i++) same = files[i] == b.paths[i];
            if (!same) { CancelAhead(); AddFiles(files, dropIndex); return; }
            b.index = dropIndex; b.dropped = true;
            if (b.ready) Insert(b); else ahead = null; // otherwise it is inserted as soon as the headers are read
        }
        void TrackDrop(POINTL pt)
        {
            POINT p; p.x = pt.x; p.y = pt.y; Win.ScreenToClient(hwnd, ref p); mx = p.x; my = p.y; dropIndex = IndexAt(mx, my); dirty = true;
        }
        int IDropTarget.DragEnter(ComTypes.IDataObject data, uint keys, POINTL pt, ref uint effect)
        {
            string[] f = null; try { f = Files(data); } catch (Exception) { }
            dropping = f != null; CancelAhead();
            if (dropping) ahead = Prepare(f, 0, false); // the files are known already, so start loading before they are let go
            if (dropping) TrackDrop(pt); effect = dropping ? effect & 1 : 0; return 0;
        }
        int IDropTarget.DragOver(uint keys, POINTL pt, ref uint effect) { if (dropping) TrackDrop(pt); effect = dropping ? effect & 1 : 0; return 0; }
        int IDropTarget.DragLeave() { dropping = false; CancelAhead(); dirty = true; return 0; }
        int IDropTarget.Drop(ComTypes.IDataObject data, uint keys, POINTL pt, ref uint effect)
        {
            dropping = false; dirty = true; effect &= 1;
            try { TrackDrop(pt); string[] f = Files(data); if (f != null) DropFiles(f); } catch (Exception e) { Toast("Drop failed: " + e.Message); }
            return 0;
        }

        // ---------------------------------------------------------------- loading test (--bench-load report.txt [hover=milliseconds] files...)

        string loadReport; string[] loadFiles; double loadHover; long loadStart; readonly double[] reached = new double[5]; readonly double loadBegin = 0.5;
        void LoadStep()
        {
            animating = true; long now = Stopwatch.GetTimestamp();
            if (loadStart == 0)
            {
                if (clock > loadBegin && ahead == null && loadHover > 0) ahead = Prepare(loadFiles, 0, false);
                if (clock > loadBegin + loadHover) { loadStart = now; DropFiles(loadFiles); }
                return;
            }
            double ms = (now - loadStart) / freq * 1000; int seen = 0, on = 0, want = 0, full = 0;
            foreach (Item it in items) { if (it.onScreen) on++; if (it.onScreen && (it.preview != null || it.full != null || it.failed)) seen++; if (it.wantFull) want++; if (it.wantFull && it.full != null) full++; }
            if (items.Count == 0 || on == 0) return;
            if (reached[0] == 0) reached[0] = ms;
            if (reached[1] == 0 && seen > 0) reached[1] = ms;
            if (reached[2] == 0 && seen == on) reached[2] = ms;
            if (reached[3] == 0 && seen == on && want == full && !viewMoving) reached[3] = ms;
            if (reached[3] == 0 && ms < 20000) return;
            File.WriteAllText(loadReport, string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} images: frames appear {1:F0} ms, first picture {2:F0} ms, all visible pictures {3:F0} ms, all sharp {4:F0} ms ({5} at full resolution)\r\n", items.Count, reached[0], reached[1], reached[2], reached[3], full) + Stats.Report());
            loadReport = null; Win.PostMessageW(hwnd, Win.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }

        // ---------------------------------------------------------------- smoothness test (--bench seconds report.txt files...)

        // The images are dropped one second after start-up: Windows itself delays a few frames while a window opens.
        double benchStart = -1; string[] benchFiles;
        void BenchStep(long now)
        {
            if (benchFiles != null && clock > 1) { AddFiles(benchFiles, 0); benchFiles = null; }
            if (items.Count == 0) return;
            if (benchStart < 0) benchStart = clock;
            double t = clock - benchStart; bench.Tick(now);
            if (t > bench.Seconds) { bench.Save(freq, r, items, shownAt, readyAt); bench = null; Win.PostMessageW(hwnd, Win.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); return; }
            mouseIn = true; mx = (int)((0.5 - 0.5 * Math.Cos(t * 2.3)) * r.Width); my = (int)(t * 2) % 2 == 0 ? r.Height - (int)(36 * ui.S) : r.Height / 2;
            View all = FitView(null); Item last = items[items.Count - 1];
            double end = horizontal ? last.tx + last.tw : last.ty + last.th, p = (0.5 - 0.5 * Math.Cos(t * 0.9)) * end;
            cur.s = all.s * Math.Exp((0.5 - 0.5 * Math.Cos(t * 1.7)) * Math.Log(Math.Max(2, 1.5 / (all.s * MinUnits()))));
            cur.x = r.Width / 2.0 - (horizontal ? p : 0) * cur.s; cur.y = r.Height / 2.0 - (horizontal ? 0 : p) * cur.s; tgt = cur; viewMoving = false; fit = Fit.None;
        }
    }

    sealed class Bench
    {
        public readonly double Seconds; readonly string file; readonly List<double> cpu = new List<double>(100000); readonly List<long> ticks = new List<long>(100000);
        public Bench(double s, string f) { Seconds = s; file = f; }
        // Notes every late frame with its cause: handing it to Windows, waiting for the display, or handling messages in between.
        long drawn, waited; readonly System.Text.StringBuilder lateLog = new System.Text.StringBuilder();
        public void Drawn() { drawn = Stopwatch.GetTimestamp(); }
        public void Waited() { waited = Stopwatch.GetTimestamp(); }
        public void Tick(long t)
        {
            double f = Stopwatch.Frequency / 1000.0;
            if (ticks.Count > 0 && (t - ticks[ticks.Count - 1]) / f > 6 && lateLog.Length < 2000)
                lateLog.AppendFormat(System.Globalization.CultureInfo.InvariantCulture, "  frame {0}: {1:F1} ms (present {2:F2}, wait for display {3:F2}, messages {4:F2})\r\n", ticks.Count, (t - ticks[ticks.Count - 1]) / f,
                    (drawn - marks[6]) / f, (waited - drawn) / f, (t - waited) / f);
            ticks.Add(t);
        }
        // Records how long each step of a frame took and keeps the details of slow ones.
        static readonly string[] Names = { "results", "view", "hover", "plan", "draw", "submit" };
        readonly long[] marks = new long[7]; readonly System.Text.StringBuilder slow = new System.Text.StringBuilder(); int slowCount;
        public void Mark(int i) { marks[i] = Stopwatch.GetTimestamp(); }
        public void Check(double freq, double at)
        {
            if ((marks[6] - marks[0]) / freq < 0.002 || slowCount++ >= 40) return;
            slow.AppendFormat(System.Globalization.CultureInfo.InvariantCulture, "  at {0:F2} s:", at);
            for (int i = 0; i < 6; i++) slow.AppendFormat(System.Globalization.CultureInfo.InvariantCulture, " {0} {1:F2}", Names[i], (marks[i + 1] - marks[i]) / freq * 1000);
            slow.Append("\r\n");
        }
        public void Cpu(double s) { cpu.Add(s * 1000); }
        public void Save(double freq, Renderer r, List<Item> items, double shown, double usable)
        {
            List<double> gaps = new List<double>(); for (int i = 1; i < ticks.Count; i++) gaps.Add((ticks[i] - ticks[i - 1]) / freq * 1000);
            double sum = 0; foreach (double g in gaps) sum += g;
            List<double> sorted = new List<double>(gaps); sorted.Sort(); double med = sorted[sorted.Count / 2]; int late = 0; foreach (double g in gaps) if (g > med * 1.5) late++;
            cpu.Sort(); int full = 0, pre = 0; foreach (Item it in items) { if (it.full != null) full++; if (it.preview != null) pre++; }
            File.WriteAllText(file, string.Format(System.Globalization.CultureInfo.InvariantCulture, "start-up       window after {0:F0} ms, ready to use after {1:F0} ms\r\n", shown, usable) + string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "gpu            {0}\r\nwindow         {1} x {2}\r\nimages         {3} ({4} previews, {5} at full resolution at the end)\r\nframes         {6} in {7:F1} s = {8:F1} fps\r\n" +
                "frame interval median {9:F2} ms, 99% {10:F2} ms, 99.9% {11:F2} ms, worst {12:F2} ms\r\nlate frames    {13} (more than 1.5x the median interval)\r\n" +
                "cpu per frame  median {14:F3} ms, 99% {15:F3} ms, worst {16:F3} ms\r\ngarbage coll.  {17} / {18} / {19}\r\n",
                r.AdapterName, r.Width, r.Height, items.Count, pre, full, gaps.Count, sum / 1000, gaps.Count / (sum / 1000), med, sorted[(int)(sorted.Count * .99)], sorted[(int)(sorted.Count * .999)], sorted[sorted.Count - 1],
                late, cpu[cpu.Count / 2], cpu[(int)(cpu.Count * .99)], cpu[cpu.Count - 1], GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)) + "frames over 2 ms of CPU time: " + slowCount + " (steps in ms)\r\n" + slow + "late frames in detail:\r\n" + lateLog);
        }
    }
}
