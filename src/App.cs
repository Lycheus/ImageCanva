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
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.7.2")]

namespace ImageCanvas
{
    struct View { public double s, x, y; }   // screen = canvas * s + (x, y)
    struct Rc { public double x0, y0, x1, y1; }

    sealed unsafe partial class App : IDropTarget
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
        const int ToastTimer = 3;
        const double ToastFade = .3;
        string toast; long toastEnd, frameNo; bool toastTimerArmed;
        IntPtr curArrow, curMove, curHand;
        Bench bench;

        sealed class AddBatch
        {
            public string[] paths;
            public List<string> files;
            public readonly List<Item> items = new List<Item>();
            public readonly List<string> failed = new List<string>();
            public int index, next;
            public bool ready;
            public volatile bool published, cancelled;
        }
        bool ImportsPending { get { return batches.Count != 0; } }
        int ImportFailures, remainingHeaders;

        [STAThread]
        static int Main(string[] args)
        {
            try { return new App().Run(args); }
            catch (Exception e)
            {
                if (IsBenchmark(args))
                {
                    int report = args[0] == "--bench" ? 2 : 1;
                    if (args.Length > report) WriteReport(args[report], "status         error\r\n" + e);
                    return 1;
                }
                Win.MessageBoxW(IntPtr.Zero, "Image Canvas had to stop.\n\n" + e.Message + "\n\n" + e.StackTrace, AppName, 0x10);
                return 1;
            }
        }

        // ---------------------------------------------------------------- start-up and message loop

        int Run(string[] args)
        {
            if (!ConfigureBenchmark(ref args)) return 2;
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            Win.OleInitialize(IntPtr.Zero);
            Task deviceTask = Task.Factory.StartNew(delegate
            {
                long start = Stats.Now(); r.CreateDevice(); deviceTicks = Stats.Now() - start;
            });
            Task.Factory.StartNew(delegate
            {
                long start = Stats.Now(); Renderer.CompileShaders(); shaderTicks = Stats.Now() - start;
                WarmUp();
            });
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
            Win.ShowWindow(hwnd, 5); if (benchReport != null) shownAt = SinceStart();
            while (!deviceTask.IsCompleted)
            {
                if (!Pump()) return 0;
                Win.MsgWaitForMultipleObjectsEx(0, IntPtr.Zero, 5, 0x4FF, 4);
            }
            if (deviceTask.IsFaulted) throw deviceTask.Exception.InnerException;
            RECT rc; Win.GetClientRect(hwnd, out rc);
            long setup = Stats.Now(); r.Create(hwnd, rc.right, rc.bottom); setupTicks = Stats.Now() - setup;
            UiTex.Window = hwnd; ui.SetScale(Win.GetDpiForWindow(hwnd) / 96f);
            UploadGate.SetRefresh(Win.RefreshInterval());
            loader = new Loader(hwnd); loader.SetDevice(r.device, r.VramBudget);
            Com.Check(Win.RegisterDragDrop(hwnd, this), "RegisterDragDrop");
            cur.s = tgt.s = 1; cur.x = tgt.x = r.Width / 2.0; cur.y = tgt.y = r.Height / 2.0;
            ready = true;
            TakeBatches();
            benchEpoch = Stats.Now();
            Frame();
            Thread filters = new Thread(delegate()
            {
                try { Renderer.CompileFilters(); } catch (Exception) { } // the basic filters keep working
                Win.PostMessageW(hwnd, Win.WM_APP_LOADED, IntPtr.Zero, IntPtr.Zero); // draw again with the chosen filter
            });
            filters.IsBackground = true; filters.Priority = ThreadPriority.BelowNormal; filters.Name = "Filters"; filters.Start();

            while (running)
            {
                if (!Pump()) break;
                if (benchReport != null && BenchmarkExpired()) FinishBenchmark("timeout", false);
                if ((dirty || animating) && !Win.IsIconic(hwnd))
                {
                    r.WaitForFrame(); if (bench != null) bench.Waited();
                    if (!Pump()) break;   // pick up the newest mouse position right before drawing
                    Frame();
                }
                else
                {
                    idle = true; UploadGate.Idle();
                    Win.MsgWaitForMultipleObjectsEx(0, IntPtr.Zero, benchReport == null ? 0xFFFFFFFFu : 100u, 0x4FF, 4);
                }
            }
            loader.Stop();
            Win.RevokeDragDrop(hwnd);
            return benchExit;
        }

        bool ready;

        // Compiles every method ahead of time in the background, so the first zoom or drag is as smooth as the hundredth.
        static void WarmUp()
        {
            const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            foreach (Type t in typeof(App).Assembly.GetTypes())
            {
                if (t == typeof(Bench) || t.IsInterface || t.ContainsGenericParameters) continue;
                foreach (MethodInfo m in t.GetMethods(All))
                    if (!m.IsAbstract && !m.ContainsGenericParameters && m.GetMethodBody() != null)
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

        // The UI owns the queue, in the order the user committed imports. Hovering only primes the first group.
        AddBatch Prepare(string[] paths, int index, bool dropped)
        {
            AddBatch b = new AddBatch(); b.paths = paths; b.index = index;
            if (dropped) batches.Add(b);
            ReadNext(b);
            return b;
        }

        // At most one group per import is waiting for the UI. The worker owns its buffers until publication.
        void ReadNext(AddBatch b)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                if (b.files == null)
                {
                    b.files = new List<string>();
                    foreach (string p in b.paths)
                    {
                        if (b.cancelled) return;
                        try
                        {
                            if (Directory.Exists(p))
                            {
                                foreach (string f in Directory.EnumerateFiles(p))
                                {
                                    if (b.cancelled) return;
                                    if (IsImage(f)) b.files.Add(f);
                                }
                            }
                            else b.files.Add(Path.GetFullPath(p));
                        }
                        catch (Exception) { b.failed.Add(p); }
                    }
                    if (b.cancelled) return;
                    b.files.Sort(ByName);
                }
                Item[] made = new Item[Math.Min(128, b.files.Count - b.next)];
                ParallelOptions po = new ParallelOptions(); po.MaxDegreeOfParallelism = 16;
                Parallel.For(0, made.Length, po, delegate(int i)
                {
                    if (b.cancelled) return;
                    Item it = new Item(); it.path = b.files[b.next + i]; it.name = Path.GetFileName(it.path);
                    long s0 = Stats.Now();
                    try { Wic.ReadHeader(it); made[i] = it; } catch (Exception) { }
                    Stats.Add(0, s0);
                });
                if (b.cancelled) return;
                for (int i = 0; i < made.Length; i++) if (made[i] != null) b.items.Add(made[i]); else b.failed.Add(b.files[b.next + i]);
                b.next += made.Length;
                b.published = true;
                Win.PostMessageW(hwnd, Win.WM_APP_ADD, IntPtr.Zero, IntPtr.Zero);
            });
        }

        static bool IsImage(string f) { return Array.IndexOf(Extensions, Path.GetExtension(f).ToLowerInvariant()) >= 0; }
        static int ByName(string a, string b)
        {
            int c = Win.StrCmpLogicalW(Path.GetFileName(a), Path.GetFileName(b));
            return c != 0 ? c : Win.StrCmpLogicalW(a, b);
        }

        void TakeBatches()
        {
            while (ImportsPending && batches[0].published)
            {
                AddBatch b = batches[0];
                b.published = false;
                Insert(b);
                if (b.next == b.files.Count) batches.RemoveAt(0);
                else
                {
                    b.items.Clear(); b.failed.Clear();
                    ReadNext(b);
                    break;
                }
            }
            if (!ImportsPending && ahead != null && ahead.published && !ahead.ready)
            {
                ahead.ready = true;
                LoadAhead(ahead);
            }
            if (!ImportsPending && sortWhenImported != null) BeginSort((bool)sortWhenImported);
            ApplySort();
        }

        void Insert(AddBatch b)
        {
            // Reserve for the whole folder on the first group, so subsequent groups don't
            // invalidate every preview as they cross a thumbnail-size boundary.
            remainingHeaders = b.files.Count - b.next;
            ImportFailures += b.failed.Count;
            if (b.items.Count > 0)
            {
                bool first = items.Count == 0;
                if (first) { refW = b.items[0].dispW; refH = b.items[0].dispH; }
                int at = Math.Max(0, Math.Min(b.index, items.Count));
                items.InsertRange(at, b.items); collection++;
                // Preserve the order of drops at the same gap, including drops on an empty canvas.
                foreach (AddBatch pending in batches)
                    if (pending.index != int.MaxValue && pending.index >= at) pending.index += b.items.Count;
                foreach (Item it in b.items)
                {
                    if (it.preview != null) it.previewFade = 1; if (it.full != null) it.fullFade = 1; // loaded while hovering: simply there
                    if (it.failed) b.failed.Add(it.path);
                }
                Layout();
                if (first) { fit = Fit.All; Refit(true); } else if (fit != Fit.None) Refit(false);
                planDirty = true;
                UpdateTitle();
            }
            if (b.failed.Count > 0) CouldNotOpen(b.failed);
            dirty = true;
        }

        // The files being dragged over the window, if any.
        AddBatch ahead;
        double aheadScale;
        void LoadAhead(AddBatch b)
        {
            if (b.items.Count == 0) return;
            if (items.Count == 0) { refW = b.items[0].dispW; refH = b.items[0].dispH; }
            List<Item> all = new List<Item>(items); all.InsertRange(Math.Max(0, Math.Min(dropIndex, all.Count)), b.items);
            Arrange(all); aheadScale = items.Count == 0 || fit == Fit.All ? FitView(all, null).s : tgt.s;
            foreach (Item it in b.items) { it.placed = false; it.onScreen = true; }
            Arrange(items);
            planDirty = dirty = true;
        }
        void CancelAhead()
        {
            if (ahead == null) return;
            AddBatch b = ahead; ahead = null; b.cancelled = true;
            if (!b.ready) return;
            foreach (Item it in b.items) it.removed = true;
            planDirty = dirty = true;
            foreach (Item it in b.items) Free(it);
        }

        void CouldNotOpen(List<string> files)
        {
            string names = Path.GetFileName(files[0]);
            if (files.Count > 1) names += ", " + Path.GetFileName(files[1]);
            if (files.Count > 2) names += " and " + (files.Count - 2) + " more";
            Toast("Couldn't open " + names);
        }
        void Toast(string s)
        {
            long now = Stopwatch.GetTimestamp();
            toast = s; toastEnd = now + 5 * Stopwatch.Frequency; dirty = true;
            ScheduleToast(now);
        }

        // Sleep during the static part. A queued WM_TIMER can belong to the previous
        // message, so always check the new deadline before starting the fade.
        void ScheduleToast(long now)
        {
            if (toastTimerArmed) Win.KillTimer(hwnd, (IntPtr)ToastTimer);
            double delay = (toastEnd - now) / freq - ToastFade;
            toastTimerArmed = delay > 0 && hwnd != IntPtr.Zero &&
                Win.SetTimer(hwnd, (IntPtr)ToastTimer, (uint)Math.Ceiling(delay * 1000), IntPtr.Zero) != IntPtr.Zero;
        }

        float ToastOpacity(long now)
        {
            double left = (toastEnd - now) / freq;
            if (left <= 0)
            {
                if (toastTimerArmed) ScheduleToast(now);
                toast = null; return 0;
            }
            if (left <= ToastFade || !toastTimerArmed) animating = true; // fallback if SetTimer failed
            return (float)Math.Min(1, left / ToastFade);
        }


        void Remove(Item it)
        {
            int at = items.IndexOf(it);
            if (at < 0) return;
            foreach (AddBatch pending in batches)
                if (pending.index != int.MaxValue && pending.index > at) pending.index--;
            it.removed = true; items.RemoveAt(at); collection++; planDirty = true;
            Free(it); if (hover == it) hover = null; if (drag == it) EndMode();
            if (fitItem == it) { fitItem = null; fit = Fit.None; }
            Layout(); if (fit != Fit.None) Refit(false);
            if (items.Count == 0) Tiler.Trim();
            UpdateTitle(); dirty = true;
        }
        void Clear()
        {
            foreach (AddBatch b in batches) b.cancelled = true;
            batches.Clear(); ImportFailures = remainingHeaders = 0; CancelSort(); collection++; CancelAhead();
            Item[] all = items.ToArray();
            foreach (Item it in all) it.removed = true;
            items.Clear(); planDirty = true;
            foreach (Item it in all) Free(it);
            Tiler.Trim();
            hover = null; EndMode(); fit = Fit.All; fitItem = null; UpdateTitle(); dirty = true;
        }
        static void Free(Item it)
        {
            if (it.preview != null) { it.preview.Release(); it.preview = null; it.previewIsFull = false; }
            it.shrink = false;
            if (it.full != null) { it.full.Release(); it.full = null; }
        }

        void Reorder(Action<List<Item>> change)
        {
            CancelSort(); // an order made by hand wins over a sort that is still running
            change(items); collection++; planDirty = true;
            Layout(); if (fit != Fit.None) Refit(false); dirty = true;
        }
        void MoveTo(Item it, int index)
        {
            Reorder(delegate(List<Item> l) { l.Remove(it); l.Insert(Math.Max(0, Math.Min(index, l.Count)), it); });
        }
        // Sorting works on a snapshot. If images were added or removed in the meantime it simply starts again, and a sort
        // requested during an import is repeated once everything has arrived.
        sealed class SortJob { public Item[] order; public bool byDate; public int collection; public volatile bool done; public bool failed; }
        volatile SortJob sorting;
        bool? sortWhenImported;
        int collection; // changes whenever images are added, removed or moved
        void CancelSort() { sorting = null; sortWhenImported = null; }
        void BeginSort(bool byDate)
        {
            SortJob job = new SortJob(); job.order = items.ToArray(); job.byDate = byDate; job.collection = collection; sorting = job;
            sortWhenImported = ImportsPending ? byDate : (bool?)null;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Dictionary<Item, DateTime> dates = byDate ? new Dictionary<Item, DateTime>(job.order.Length) : null;
                    if (byDate) foreach (Item it in job.order)
                    {
                        if (sorting != job) return;
                        try { dates[it] = File.GetLastWriteTimeUtc(it.path); } catch (Exception) { dates[it] = DateTime.MinValue; }
                    }
                    Array.Sort(job.order, delegate(Item a, Item b)
                    {
                        int c = byDate ? dates[a].CompareTo(dates[b]) : 0;
                        return c != 0 ? c : ByName(a.path, b.path);
                    });
                }
                catch (Exception) { job.failed = true; }
                job.done = true;
                Win.PostMessageW(hwnd, Win.WM_APP_ADD, IntPtr.Zero, IntPtr.Zero);
            });
        }
        void ApplySort()
        {
            SortJob job = sorting;
            if (job == null || !job.done) return;
            sorting = null;
            if (job.failed) { sortWhenImported = null; Toast("Could not sort images"); return; }
            if (job.collection != collection) { BeginSort(job.byDate); return; }
            items.Clear(); items.AddRange(job.order); collection++; planDirty = true;
            Layout(); if (fit != Fit.None) Refit(false);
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
        void FitOne(Item it) { if (it == null) return; fit = Fit.One; fitItem = it; planDirty = true; Refit(false); }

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

                if (bench != null) bench.BeginFrame(loader.LockWaitTicks);
                Mark(0); if (Moving()) UploadGate.Frame(dt); else UploadGate.Idle(); TakeResults(); Mark(1);
                if (benchReport != null) BenchmarkStep(t0);
                UpdateView(dt); UpdateItems(dt);
                if (mode == Mode.Reorder) UpdateReorder(dt);
                Mark(2); UpdateHover(); Mark(3);
                PlanLoading(); Mark(4);
                if (benchReport != null && bench == null) SampleLoading();
                Draw(dt); Mark(5);
                bool ok = r.End();
                if (benchReport != null) BenchmarkEnd(ok && r.Presented);
                if (!ok) Recover();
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
                CancelSort(); items.RemoveAt(i); items.Insert(j, drag); collection++; planDirty = true;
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

        // Keep overview textures predictable. Sorting and building a work list is only
        // needed when eligibility changes, never on each worker wakeup.
        bool planDirty = true;
        readonly List<Item> candidates = new List<Item>(), cached = new List<Item>(), visible = new List<Item>();
        static readonly Comparison<Item> ByPriority = delegate(Item a, Item b) { return a.priority.CompareTo(b.priority); };
        static readonly Comparison<Item> ByAge = delegate(Item a, Item b) { return a.lastUsed.CompareTo(b.lastUsed); };

        static bool NeedsDetail(Item it, double side, int cap)
        {
            int native = Math.Max(it.srcW, it.srcH);
            int have = it.preview == null ? Math.Min(native, cap) : Math.Max(it.preview.w, it.preview.h);
            // Don't let the normal 5% dead band absorb a 1:1 zoom.
            return have < native && (side >= native - .001 || side > have * (it.wantFull ? .95 : 1.05));
        }

        void SetCap(Item it, int size)
        {
            if (it.cap == size && it.capBytes != 0) return;
            int w, h; Loader.PreviewDimensions(it, size, out w, out h);
            it.cap = size; it.capBytes = Tiler.Estimate(w, h); planDirty = true;
        }

        // Pictures already on the canvas stay visible when the collection grows. Only when the overview no longer fits
        // are previews replaced by smaller ones: as few as possible, farthest from the view first. Returns its size.
        long PlanOverview(int cap, long allowance)
        {
            long total = 0, saved = 0;
            foreach (Item it in items)
            {
                SetCap(it, cap);
                if (it.preview == null || it.failed || Math.Max(it.preview.w, it.preview.h) <= cap) it.shrink = false;
                total += it.preview != null && !it.shrink ? it.preview.bytes : it.capBytes;
                if (it.shrink) saved += it.preview.bytes - it.capBytes;
            }
            if (total > allowance)
            {
                larger.Clear();
                foreach (Item it in items)
                    if (it.preview != null && !it.shrink && !it.failed && it.preview.bytes > it.capBytes && Math.Max(it.preview.w, it.preview.h) > cap) larger.Add(it);
                larger.Sort(ByPriority);
                for (int i = larger.Count - 1; i >= 0 && total > allowance; i--)
                {
                    larger[i].shrink = true; planDirty = true; total -= larger[i].preview.bytes - larger[i].capBytes;
                }
            }
            else if (saved > 0 && total + saved <= allowance)
            {
                foreach (Item it in items) it.shrink = false; // enough was removed meanwhile, keep what is there
                total += saved; planDirty = true;
            }
            return total;
        }
        readonly List<Item> larger = new List<Item>();

        void PlanLoading()
        {
            List<Item> hoverItems = ahead != null && ahead.ready ? ahead.items : null;
            int n = items.Count + (hoverItems == null ? 0 : hoverItems.Count);
            int committed = items.Count + remainingHeaders;
            int cap = Loader.PreviewCap(committed, r.VramBudget);
            long allowance = r.VramBudget / 3;
            long perPreview = Tiler.Estimate(cap, cap);
            int slots = (int)Math.Min(items.Count, allowance / perPreview);
            long overview = PlanOverview(cap, allowance);
            int hoverCap = 0;
            if (hoverItems != null)
            {
                // A speculative drag must never shrink previews on the current canvas.
                long spare = Math.Max(0, allowance - Math.Max(slots * perPreview, overview));
                int count = ahead.files.Count;
                hoverCap = Math.Min(Loader.PreviewCap(committed + count, r.VramBudget), Loader.PreviewCap(count, spare * 3));
                slots += (int)Math.Min(hoverItems.Count, spare / Tiler.Estimate(hoverCap, hoverCap));
            }
            double cx = r.Width / 2.0, cy = r.Height / 2.0;
            candidates.Clear(); cached.Clear(); visible.Clear();
            for (int i = 0; i < n; i++)
            {
                bool hovering = i >= items.Count;
                Item it = hovering ? hoverItems[i - items.Count] : items[i];
                int size = hovering ? hoverCap : cap;
                if (hovering)
                {
                    SetCap(it, size); // not on the canvas yet, so nothing visible is lost by dropping a larger preview
                    if (it.preview != null && Math.Max(it.preview.w, it.preview.h) > size)
                    {
                        it.preview.Release(); it.preview = null; it.previewIsFull = false; planDirty = true;
                    }
                }
                bool eligible;
                if (hovering)
                {
                    it.priority = 3e12 + i;
                    eligible = NeedsDetail(it, Math.Max(it.tw, it.th) * aheadScale, size);
                }
                else
                {
                    Rc a = Screen(it), z = Target(it);
                    bool target = Within(z, 0), current = Within(a, 0);
                    bool nearNow = Within(a, .5), nearSoon = Within(z, .5);
                    bool on = current || target;
                    if (it.onScreen != on) { it.onScreen = on; planDirty = true; }
                    double dx = Math.Max(0, Math.Max(z.x0 - cx, cx - z.x1)), dy = Math.Max(0, Math.Max(z.y0 - cy, cy - z.y1));
                    it.priority = fit == Fit.One && it == fitItem ? -1 :
                        (target ? 0 : current ? 1e12 : 2e12) + dx + dy;
                    double side = Math.Max(nearNow ? Math.Max(a.x1 - a.x0, a.y1 - a.y0) : 0,
                        nearSoon ? Math.Max(z.x1 - z.x0, z.y1 - z.y0) : 0);
                    eligible = NeedsDetail(it, side, cap);
                }
                it.candidate = eligible && !it.failed;
                if (it.candidate) candidates.Add(it);
                if (it.onScreen || slots < n) visible.Add(it);
            }

            // Only exceptionally large collections can exhaust even the 32 px tier.
            if (slots < n) visible.Sort(ByPriority);
            long planned = 0;
            for (int i = 0; i < n; i++)
            {
                Item it = slots < n ? visible[i] : i < items.Count ? items[i] : hoverItems[i - items.Count];
                bool keep = i < slots;
                if (keep != it.wantPreview)
                {
                    it.wantPreview = keep; planDirty = true;
                    if (!keep) { Free(it); it.candidate = false; }
                }
                if (!keep) continue;
                if (it.preview != null) planned += it.preview.bytes;
                if (it.preview == null || it.shrink) planned += it.capBytes; // both exist for a moment while replacing
            }

            if (candidates.Count > 1) candidates.Sort(ByPriority);
            long speculative = 0;
            foreach (Item it in candidates)
            {
                long bytes = Loader.FullBytes(it, r.VramBudget);
                if (!it.wantPreview || planned + bytes > r.VramBudget || (!it.placed && speculative + bytes > (1L << 30)))
                { it.candidate = false; continue; }
                planned += bytes;
                if (!it.placed) speculative += bytes;
            }

            for (int i = 0; i < n; i++)
            {
                Item it = i < items.Count ? items[i] : hoverItems[i - items.Count];
                if (it.wantFull != it.candidate) { it.wantFull = it.candidate; planDirty = true; }
                if (it.wantFull) it.lastUsed = frameNo;
                else if (it.full != null) { cached.Add(it); planned += it.full.bytes; }
            }
            if (planned > r.VramBudget)
            {
                cached.Sort(ByAge);
                foreach (Item it in cached)
                {
                    if (planned <= r.VramBudget) break;
                    planned -= it.full.bytes; it.full.Release(); it.full = null; planDirty = true;
                }
            }
            if (!planDirty) return;
            planDirty = false;
            if (slots == n && visible.Count > 1) visible.Sort(ByPriority);
            foreach (Item it in visible) loader.Queue(it, true);
            foreach (Item it in candidates) loader.Queue(it, false);
            if (slots == n) foreach (Item it in items) if (!it.onScreen) loader.Queue(it, true);
            if (!loader.Submit()) planDirty = dirty = true;
        }

        void TakeResults()
        {
            results.Clear();
            if (!loader.Take(results, frameNo)) { dirty |= loader.HaveResults; return; }
            if (hwnd != IntPtr.Zero && loader.CpuBytes == 0) Win.SetTimer(hwnd, (IntPtr)2, 1500, IntPtr.Zero);
            List<string> failed = null;
            foreach (LoadResult x in results)
            {
                Item it = x.item;
                // Rejected textures just freed reservations. Reconsider any blocked work.
                if (x.preview != null || x.full != null) planDirty = true;
                if (it.removed) continue;
                // A viewport, thumbnail tier or graphics device may have changed during a job.
                if (!it.failed && ((it.wantPreview && (it.preview == null || it.shrink) && !it.busyPreview) ||
                    (it.wantFull && it.full == null && !it.busyFull))) planDirty = true;
                if (x.error == null || !it.placed) continue;
                if (failed == null) failed = new List<string>(); failed.Add(it.path);
            }
            if (failed != null) CouldNotOpen(failed);
        }

        void Recover()
        {
            // The graphics driver was reset or updated: rebuild everything. The images are simply loaded again.
            loader.SetDevice(null, 0);
            foreach (Item it in items) { Free(it); it.failed = false; }
            if (ahead != null && ahead.ready) foreach (Item it in ahead.items) { Free(it); it.failed = false; }
            ui.Reset(); r.Dispose();
            RECT rc; Win.GetClientRect(hwnd, out rc);
            Exception last = null;
            for (int i = 0; i < 20; i++)
            {
                try { r.Create(hwnd, rc.right, rc.bottom); last = null; break; }
                catch (Exception e) { last = e; r.Dispose(); Thread.Sleep(250); }
            }
            if (last != null) throw last;
            loader.SetDevice(r.device, r.VramBudget); planDirty = dirty = true;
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
            // At native scale align the origin only. Rounding the far edge independently loses odd pixels.
            // Halves always round up: rounding them to even would open a gap between neighbours of odd size.
            foreach (Item it in items)
            {
                Rc a = Screen(it);
                if (!viewMoving && Math.Abs(a.x1 - a.x0 - it.dispW) < .001 && Math.Abs(a.y1 - a.y0 - it.dispH) < .001)
                {
                    a.x0 = Pixel(a.x0); a.y0 = Pixel(a.y0);
                    a.x1 = a.x0 + it.dispW; a.y1 = a.y0 + it.dispH;
                }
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
                float alpha = ToastOpacity(Stopwatch.GetTimestamp());
                if (alpha > 0) ui.DrawToast(r, toast, alpha);
            }
        }

        // The small tolerance gives neighbours the same result when their positions differ only by rounding errors.
        static double Pixel(double v) { return Math.Floor(v + .5 + 1e-6); }

        static bool UseFull(Item it, Rc a)
        {
            return it.full != null && (it.preview == null ||
                Math.Max(a.x1 - a.x0, a.y1 - a.y0) > Math.Max(it.preview.w, it.preview.h) * .9);
        }

        void DrawItem(Item it, Rc a, float alpha)
        {
            if (it.preview == null || it.previewFade < 1) r.Solid(a.x0, a.y0, a.x1, a.y1, new Color4(it.failed ? 0x4A2A2E : 0x2C2C32, alpha));
            if (it.preview == null && it.full == null) return;
            bool useFull = UseFull(it, a);
            if (it.preview != null && (!useFull || it.fullFade < 1)) DrawSet(it, it.preview, a, alpha * it.previewFade, it.previewIsFull);
            if (useFull) DrawSet(it, it.full, a, alpha * it.fullFade, true);
        }

        void DrawSet(Item it, TexSet t, Rc a, float alpha, bool native)
        {
            bool turned = it.orient >= 5; double w = a.x1 - a.x0, h = a.y1 - a.y0;
            float texel = (float)(w / (turned ? t.h : t.w)); if (!native) texel = Math.Min(texel, 1.5f);
            Ps shader = r.Available(r.ImageShader(native, texel));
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
                r.Quad(shader, q.srv, (float)sx0, (float)sy0, (float)sx1, (float)sy1, ua, va, ub, vb, uc, vc, ud, vd, c, q.tw, q.th, texel, chk);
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
                case Cmd.Filter: FilterMenu(); break;
            }
            dirty = true;
        }

        // A common dialog or menu owns the message loop while it is open. Service
        // dirty frames on a timer instead of presenting on every worker notification.
        void Modal(bool active)
        {
            inModal = active;
            if (active) Win.SetTimer(hwnd, (IntPtr)1, 8, IntPtr.Zero);
            else Win.KillTimer(hwnd, (IntPtr)1);
        }

        void OpenDialog()
        {
            const int Cap = 1 << 18; OPENFILENAME o = new OPENFILENAME(); o.lStructSize = Marshal.SizeOf(typeof(OPENFILENAME)); o.hwndOwner = hwnd;
            o.lpstrFilter = "Images\0*" + string.Join(";*", Extensions) + "\0All files\0*.*\0"; o.nFilterIndex = 1; o.lpstrTitle = "Add images";
            o.lpstrFile = Marshal.AllocHGlobal(Cap * 2); o.nMaxFile = Cap; Marshal.WriteInt32(o.lpstrFile, 0);
            o.Flags = 0x00080000 | 0x200 | 0x1000 | 0x800 | 0x4 | 0x8; // explorer style, multi-select, must exist, keep current folder
            try
            {
                Modal(true);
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
            finally { Modal(false); Marshal.FreeHGlobal(o.lpstrFile); }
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
                else // zero is a heading, negative commands are disabled, a leading * marks the selection
                    Win.AppendMenuW(m, (int)entries[i + 1] <= 0 ? 1u : s[0] == '*' ? 8u : 0u, (IntPtr)Math.Abs((int)entries[i + 1]), s.TrimStart('*'));
            }
            POINT p; p.x = x; p.y = y; Win.ClientToScreen(hwnd, ref p);
            Modal(true);
            try { return Win.TrackPopupMenuEx(m, 0x100 | 0x2, p.x, p.y, hwnd, IntPtr.Zero); }
            finally { Modal(false); Win.DestroyMenu(m); dirty = true; }
        }
        static readonly string[] FilterNames = { "Automatic", "Nearest", "Bilinear", "Mitchell–Netravali", "Bicubic", "Lanczos", "Lanczos Anti-Ringing" };
        static readonly string[] FilterNotes = { "smooth to crisp pixels", "crisp pixels", "soft", "balanced", "sharp Catmull–Rom", "fine detail", "fewer halos" };
        static readonly string[] ReductionNames = { "Automatic", "Trilinear", "Area averaging" };
        static readonly string[] ReductionNotes = { "crisp detail", "soft and fast", "weighted coverage" };

        static void AddFilters(List<object> menu, string heading, string[] names, string[] notes, int selected, int first)
        {
            menu.Add(heading); menu.Add(0);
            for (int i = 0; i < names.Length; i++)
            {
                menu.Add((selected == i ? "*" : "") + names[i] + "\t" + notes[i]);
                menu.Add(first + i);
            }
        }
        void FilterMenu()
        {
            List<object> menu = new List<object>();
            int firstReduction = 1 + FilterNames.Length;
            AddFilters(menu, "Enlargement\tU / Shift+U", FilterNames, FilterNotes, (int)r.Filter, 1);
            menu.Add("-"); menu.Add(0);
            AddFilters(menu, "Reduction\tD / Shift+D", ReductionNames, ReductionNotes, (int)r.ReductionFilter, firstReduction);
            int c = Menu(mx, my, menu.ToArray());
            if (c >= firstReduction) SelectReduction(c - firstReduction);
            else if (c > 0) SelectFilter(c - 1);
        }
        void SelectFilter(int index)
        {
            r.Filter = (Upscale)index;
            Toast("Enlargement  ·  " + FilterNames[index] + "  (above 100%)");
        }
        void SelectReduction(int index)
        {
            r.ReductionFilter = (Downscale)index;
            Toast("Reduction  ·  " + ReductionNames[index] + "  (below 100%)");
        }
        void NextFilter(int step)
        {
            int n = FilterNames.Length;
            SelectFilter(((int)r.Filter + step + n) % n);
        }
        void NextReduction(int step)
        {
            int n = ReductionNames.Length;
            SelectReduction(((int)r.ReductionFilter + step + n) % n);
        }
        void SortMenu()
        {
            int on = items.Count > 1 ? 1 : -1;
            Sort(Menu(mx, my, "By name", 1 * on, "By date modified", 2 * on, "Reverse order", 3 * on));
        }
        void Sort(int c)
        {
            if (c == 1 || c == 2) BeginSort(c == 2);
            if (c == 3) Reorder(delegate(List<Item> l) { l.Reverse(); });
        }
        void ContextMenu(int x, int y)
        {
            Item it = ItemAt(x, y);
            if (it == null)
            {
                int on = items.Count > 1 ? 1 : -1, any = items.Count > 0 ? 1 : -1;
                int c = Menu(x, y, "Open images…\tCtrl+O", 10, "Paste files\tCtrl+V", 11, "-", 0, "Sort by name", 1 * on, "Sort by date modified", 2 * on, "Reverse order", 3 * on, "-", 0, "Scaling…", 14, "Fit all\tF", 12 * any, "Remove all images", ImportsPending ? 13 : 13 * any);
                if (c == 10) OpenDialog(); else if (c == 11) Paste(); else if (c == 12) FitAll(); else if (c == 13) Clear(); else if (c == 14) FilterMenu(); else Sort(c);
                return;
            }
            int i = items.IndexOf(it), prev = i > 0 ? 1 : -1, next = i < items.Count - 1 ? 1 : -1;
            int k = Menu(x, y, "Fit this image\tDouble-click", 1, "Actual size\t1", 2, "Scaling…", 10, "-", 0, horizontal ? "Move left" : "Move up", 3 * prev, horizontal ? "Move right" : "Move down", 4 * next,
                "Move to start", 5 * prev, "Move to end", 6 * next, "-", 0, "Show in Explorer", 7, "Remove from canvas\tDel", 8, "Remove all images", 9);
            switch (k)
            {
                case 1: FitOne(it); break; case 2: hover = it; mx = x; my = y; ActualSize(); break;
                case 3: MoveTo(it, i - 1); break; case 4: MoveTo(it, i + 1); break; case 5: MoveTo(it, 0); break; case 6: MoveTo(it, items.Count); break;
                case 7: try { Process.Start("explorer.exe", "/select,\"" + it.path + "\""); } catch (Exception) { } break;
                case 8: Remove(it); break; case 9: Clear(); break; case 10: FilterMenu(); break;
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
            else if (k == 'U') NextFilter(Win.Key(0x10) ? -1 : 1);
            else if (k == 'D') NextReduction(Win.Key(0x10) ? -1 : 1);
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
                        if (!r.Resize((int)((long)l & 0xFFFF), (int)(((long)l >> 16) & 0xFFFF)))
                        { Recover(); Refit(true); return IntPtr.Zero; }
                        if (items.Count == 0) { cur.x = tgt.x = r.Width / 2.0; cur.y = tgt.y = r.Height / 2.0; }
                        Refit(true); if (loader != null) { r.WaitForFrame(); Frame(); }
                    }
                    return IntPtr.Zero;
                case Win.WM_ENTERSIZEMOVE: Modal(true); return IntPtr.Zero;
                case Win.WM_EXITSIZEMOVE: Modal(false); return IntPtr.Zero;
                case Win.WM_TIMER:
                    if ((long)w == ToastTimer && toastTimerArmed)
                    {
                        ScheduleToast(Stopwatch.GetTimestamp());
                        if (!toastTimerArmed) dirty = true;
                    }
                    if ((long)w == 2)
                    {
                        Win.KillTimer(hwnd, (IntPtr)2);
                        if (loader.CpuBytes == 0) Tiler.Trim();
                    }
                    if (inModal && (long)w == 1 && (dirty || animating) && !Win.IsIconic(hwnd)) { r.WaitForFrame(); Frame(); }
                    return IntPtr.Zero;
                case Win.WM_APP_ADD: TakeBatches(); return IntPtr.Zero;
                case Win.WM_APP_LOADED: dirty = true; return IntPtr.Zero;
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
            if (!same || (b.ready && ImportsPending)) { CancelAhead(); AddFiles(files, dropIndex); return; }
            ahead = null; b.index = dropIndex; batches.Add(b);
            TakeBatches();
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
            try { TrackDrop(pt); string[] f = Files(data); if (f != null) DropFiles(f); else CancelAhead(); }
            catch (Exception e) { CancelAhead(); Toast("Drop failed: " + e.Message); }
            return 0;
        }

    }
}
