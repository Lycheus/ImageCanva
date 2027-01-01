// Built-in benchmarks. The normal viewer does not allocate sample lists or take instrumentation timestamps.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace ImageCanvas
{
    sealed unsafe partial class App
    {
        const double LoadTimeout = 20;
        static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        string benchReport;
        string[] benchFiles;
        int benchExit;
        long benchEpoch, dropAt, motionStart, deviceTicks, shaderTicks, setupTicks;
        double hoverSeconds, shownAt, firstPresent;
        double framesReady = -1, firstReady = -1, allReady = -1, firstPicture = -1, allPictures = -1, detailReady = -1, faded = -1;

        static double SinceStart()
        {
            using (Process p = Process.GetCurrentProcess()) return (DateTime.UtcNow - p.StartTime.ToUniversalTime()).TotalMilliseconds;
        }

        static bool ReadNumber(string s, out double value)
        {
            return double.TryParse(s, NumberStyles.Float, Invariant, out value) && !double.IsInfinity(value) && value >= 0;
        }

        static bool WriteReport(string path, string text)
        {
            try { File.WriteAllText(path, text); return true; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
        }

        static bool IsBenchmark(string[] args)
        {
            return args.Length != 0 && (args[0] == "--bench" || args[0] == "--bench-load");
        }

        static bool ReadFilter<T>(string name, out T value) where T : struct
        {
            return Enum.TryParse(name, true, out value) && name.Equals(value.ToString(), StringComparison.OrdinalIgnoreCase)
                && Enum.IsDefined(typeof(T), value);
        }

        bool ConfigureBenchmark(ref string[] args)
        {
            if (!IsBenchmark(args)) return true;
            bool motion = args[0] == "--bench";
            int start = motion ? 3 : 2;
            if (args.Length < start) return false;
            benchReport = args[start - 1];
            double seconds = 0;
            bool valid = !motion || (ReadNumber(args[1], out seconds) && seconds > 0);
            if (!motion && args.Length > start && args[start].StartsWith("hover=", StringComparison.Ordinal))
            {
                double ms;
                valid = ReadNumber(args[start++].Substring(6), out ms);
                hoverSeconds = ms / 1000;
            }
            while (valid && start < args.Length)
            {
                string arg = args[start];
                if (arg.StartsWith("--up=", StringComparison.Ordinal)) valid = ReadFilter(arg.Substring(5), out r.Filter);
                else if (arg.StartsWith("--down=", StringComparison.Ordinal)) valid = ReadFilter(arg.Substring(7), out r.ReductionFilter);
                else break;
                start++;
            }
            if (!valid || args.Length == start)
            {
                WriteReport(benchReport, "status         invalid arguments or no input files\r\n");
                return false;
            }
            if (motion)
            {
                bench = new Bench(seconds);
                r.BeforePresent = delegate { Mark(6); };
            }
            Stats.On = true;
            benchFiles = new string[args.Length - start];
            Array.Copy(args, start, benchFiles, 0, benchFiles.Length);
            args = new string[0];
            return true;
        }

        // The deadline also applies while waiting for headers, without a single image, or minimized.
        bool BenchmarkExpired()
        {
            if (motionStart != 0) return (Stopwatch.GetTimestamp() - motionStart) / freq >= bench.Seconds + LoadTimeout;
            double allowance = bench == null ? 0.5 + hoverSeconds : 1;
            return (Stopwatch.GetTimestamp() - benchEpoch) / freq >= allowance + LoadTimeout;
        }

        void BenchmarkStep(long now)
        {
            animating = true;
            if (dropAt == 0)
            {
                double elapsed = (now - benchEpoch) / freq;
                if (elapsed < (bench == null ? 0.5 : 1)) return;
                if (bench == null && elapsed < 0.5 + hoverSeconds)
                {
                    if (ahead == null) ahead = Prepare(benchFiles, 0, false);
                    return;
                }
                dropAt = Stopwatch.GetTimestamp();
                if (bench == null) DropFiles(benchFiles); else AddFiles(benchFiles, 0);
            }
            if (bench == null || items.Count == 0) return;
            if (motionStart == 0) motionStart = now;
            double t = (now - motionStart) / freq;
            bench.Tick(now);
            mouseIn = true; mx = (int)((0.5 - 0.5 * Math.Cos(t * 2.3)) * r.Width); my = (int)(t * 2) % 2 == 0 ? r.Height - (int)(36 * ui.S) : r.Height / 2;
            View all = FitView(null); Item last = items[items.Count - 1];
            double end = horizontal ? last.tx + last.tw : last.ty + last.th, p = (0.5 - 0.5 * Math.Cos(t * 0.9)) * end;
            cur.s = all.s * Math.Exp((0.5 - 0.5 * Math.Cos(t * 1.7)) * Math.Log(Math.Max(2, 1.5 / (all.s * MinUnits()))));
            cur.x = r.Width / 2.0 - (horizontal ? p : 0) * cur.s; cur.y = r.Height / 2.0 - (horizontal ? 0 : p) * cur.s; tgt = cur; viewMoving = false; fit = Fit.None;
        }

        struct Coverage
        {
            public int failed, visible, ready, showing, native, faded, pendingDetail, previews, full;
            public bool entering;
            public bool AllReady { get { return !entering && visible > 0 && ready == visible; } }
        }
        Coverage coverage;

        Coverage MeasureCoverage()
        {
            Coverage c = new Coverage();
            foreach (Item it in items)
            {
                if (it.preview != null) c.previews++;
                if (it.full != null) c.full++;
                if (it.failed) { c.failed++; continue; }
                Rc a = Screen(it);
                // During a refit, newly appended items can be at the target but outside this frame.
                if (!Within(a, 0)) { if (it.onScreen) c.entering = true; continue; }
                c.visible++;
                if (it.wantFull && it.full == null && !it.previewIsFull) c.pendingDetail++;
                bool full = UseFull(it, a);
                TexSet drawn = full ? it.full : it.preview;
                if (drawn == null) continue;
                c.ready++;
                if ((full && it.fullFade > 0) || (it.preview != null && it.previewFade > 0)) c.showing++;
                if (drawn.w == it.srcW && drawn.h == it.srcH) c.native++;
                if ((full ? it.fullFade : it.previewFade) >= 1) c.faded++;
            }
            return c;
        }

        // Keep the pre-draw milestones comparable with the old reports. A partial import cannot be "all ready".
        void SampleLoading()
        {
            if (dropAt == 0) return;
            double ms = (Stopwatch.GetTimestamp() - dropAt) * 1000 / freq;
            coverage = MeasureCoverage();
            if (framesReady < 0 && coverage.visible > 0) framesReady = ms;
            if (firstReady < 0 && coverage.ready > 0) firstReady = ms;
            if (allReady < 0 && !ImportsPending && coverage.AllReady) allReady = ms;
        }

        void BenchmarkEnd(bool presented)
        {
            long now = Stopwatch.GetTimestamp();
            if (presented && firstPresent == 0) firstPresent = SinceStart();
            if (dropAt == 0) return;
            double ms = (now - dropAt) * 1000 / freq;
            if (bench != null)
            {
                if (motionStart != 0) bench.Drawn(now, motionStart, loader.LockWaitTicks, presented);
                // Stop scanning as soon as a real image has been presented. This keeps steady-state
                // motion timings independent of the extra coverage checks in the loading test.
                if (firstPicture < 0)
                {
                    coverage = MeasureCoverage();
                    if (presented && coverage.showing > 0) firstPicture = ms;
                    if (!ImportsPending && items.Count == coverage.failed)
                    {
                        FinishBenchmark("no valid images", false);
                        return;
                    }
                }
                if (motionStart != 0 && (now - motionStart) / freq >= bench.Seconds)
                    FinishBenchmark(firstPicture < 0 ? "no image presented during motion" : "complete", firstPicture >= 0);
                return;
            }
            if (!ImportsPending && items.Count == coverage.failed)
            {
                FinishBenchmark("no valid images", false);
                return;
            }
            if (!presented || coverage.showing == 0) return;
            if (firstPicture < 0) firstPicture = ms;
            if (ImportsPending || !coverage.AllReady || coverage.showing != coverage.visible) return;
            if (allPictures < 0) allPictures = ms;
            if (viewMoving || layoutMoving || coverage.pendingDetail != 0) return;
            if (detailReady < 0) detailReady = ms;
            if (coverage.faded != coverage.visible) return;
            faded = ms;
            FinishBenchmark("complete", true);
        }

        static string TimeLabel(double ms) { return ms < 0 ? "n/a" : ms.ToString("F1", Invariant) + " ms"; }

        void FinishBenchmark(string status, bool success)
        {
            coverage = MeasureCoverage();
            StringBuilder log = new StringBuilder();
            log.AppendFormat(Invariant, "status         {0} ({1} header/path failures, {2} decode/upload failures, imports pending {3})\r\n",
                status, ImportFailures, coverage.failed, ImportsPending);
            log.AppendFormat(Invariant, "start-up       window after {0:F0} ms, first successful Present after {1}\r\n",
                shownAt, TimeLabel(firstPresent == 0 ? -1 : firstPresent));
            log.AppendFormat(Invariant, "startup work   device {0:F1} ms, shader preparation {1:F1} ms, renderer setup {2:F1} ms (overlapping)\r\n",
                deviceTicks * 1000 / freq, shaderTicks * 1000 / freq, setupTicks * 1000 / freq);
            log.AppendFormat(Invariant, "gpu            {0}\r\nwindow         {1} x {2}\r\nimages         {3} ({4} previews, {5} detail textures)\r\n",
                r.AdapterName, r.Width, r.Height, items.Count, coverage.previews, coverage.full);
            log.AppendFormat(Invariant, "scaling        --up={0} --down={1}\r\n", r.Filter, r.ReductionFilter);
            log.AppendFormat(Invariant, "visible        {0}/{1} valid images ready, {2}/{1} native pixels, {3}/{1} fades complete\r\n",
                coverage.ready, coverage.visible, coverage.native, coverage.faded);
            if (bench == null)
            {
                log.AppendFormat(Invariant, "before draw    frames ready {0}, first ready {1}, all valid visible ready {2}\r\n",
                    TimeLabel(framesReady), TimeLabel(firstReady), TimeLabel(allReady));
                log.AppendFormat(Invariant, "after Present  first picture {0}, all valid visible pictures {1}, requested detail {2}, fades complete {3}\r\n",
                    TimeLabel(firstPicture), TimeLabel(allPictures), TimeLabel(detailReady), TimeLabel(faded));
            }
            else
            {
                log.AppendFormat(Invariant, "after Present  first picture {0} after import began\r\n", TimeLabel(firstPicture));
                bench.Append(log);
            }
            log.AppendFormat(Invariant, "loader         UI lock wait {0:F3} ms, texture bytes reserved {1} (peak {2}), decode bytes reserved {3} (peak {4})\r\n",
                loader.LockWaitTicks * 1000 / freq, loader.GpuBytes, loader.PeakGpuBytes, loader.CpuBytes, loader.PeakCpuBytes);
            log.Append(Stats.Report());
            benchExit = WriteReport(benchReport, log.ToString()) && success ? 0 : 2;
            benchReport = null; bench = null; r.BeforePresent = null;
            Win.PostMessageW(hwnd, Win.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
    }

    // Smoothness test. Retain the timing components until the final median is known.
    sealed class Bench
    {
        struct Interval { public double gap, present, wait, messages; }
        readonly List<Interval> intervals = new List<Interval>(2048);
        readonly List<double> cpu = new List<double>(2048);
        static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        static readonly double ms = 1000.0 / Stopwatch.Frequency;
        static readonly string[] Names = { "results", "view", "hover", "plan", "draw", "submit" };
        readonly long[] marks = new long[7];
        readonly StringBuilder slow = new StringBuilder();
        int slowCount;
        long previous, drawn, waited, previousSubmit, lockAtStart;
        public readonly double Seconds;
        public int Presented;
        public Bench(double seconds) { Seconds = seconds; }
        public void Mark(int i) { marks[i] = Stopwatch.GetTimestamp(); }
        public void Waited() { waited = Stopwatch.GetTimestamp(); }

        public void BeginFrame(long lockTicks) { lockAtStart = lockTicks; }
        public void Tick(long t)
        {
            if (previous != 0)
            {
                Interval i;
                i.gap = (t - previous) * ms;
                i.present = (drawn - previousSubmit) * ms;
                i.wait = (Math.Max(waited, drawn) - drawn) * ms;
                i.messages = (t - Math.Max(waited, drawn)) * ms;
                intervals.Add(i);
            }
            previous = t;
        }

        public void Drawn(long now, long start, long lockTicks, bool presented)
        {
            drawn = now;
            if (presented) Presented++;
            // A failed map can bypass BeforePresent. Never reuse its previous frame's timestamp.
            previousSubmit = marks[6] >= previous ? marks[6] : now;
            cpu.Add((marks[5] - previous) * ms);
            if (marks[6] < previous || (marks[6] - marks[0]) * ms < 2 || ++slowCount > 40) return;
            slow.AppendFormat(Invariant, "  at {0:F2} s", (previous - start) * ms / 1000);
            for (int i = 0; i < 6; i++) slow.AppendFormat(Invariant, " {0} {1:F2}", Names[i], (marks[i + 1] - marks[i]) * ms);
            slow.AppendFormat(Invariant, " (loader lock wait {0:F3})\r\n", (lockTicks - lockAtStart) * ms);
        }

        public void Append(StringBuilder log)
        {
            log.AppendFormat(Invariant, "presentations  {0} successful out of {1} attempts\r\n", Presented, cpu.Count);
            if (intervals.Count == 0) { log.AppendLine("frames         insufficient samples"); return; }
            double sum = 0;
            List<double> gaps = new List<double>(intervals.Count);
            foreach (Interval i in intervals) { gaps.Add(i.gap); sum += i.gap; }
            gaps.Sort(); cpu.Sort();
            double median = gaps[gaps.Count / 2], limit = 1.5 * median;
            int late = 0;
            StringBuilder details = new StringBuilder();
            for (int n = 0; n < intervals.Count; n++)
            {
                Interval i = intervals[n];
                if (i.gap <= limit) continue;
                if (++late <= 40)
                    details.AppendFormat(Invariant, "  frame {0}: {1:F2} ms (present {2:F2}, wait for display {3:F2}, messages {4:F2})\r\n",
                        n + 1, i.gap, i.present, i.wait, i.messages);
            }
            log.AppendFormat(Invariant, "frames         {0} in {1:F1} s = {2:F1} fps\r\n" +
                "frame interval median {3:F2} ms, 99% {4:F2} ms, 99.9% {5:F2} ms, worst {6:F2} ms\r\n" +
                "late frames    {7} (more than 1.5x the median interval, {8:F2} ms)\r\n" +
                "cpu per frame  median {9:F3} ms, 99% {10:F3} ms, worst {11:F3} ms\r\n" +
                "garbage coll.  {12} / {13} / {14}\r\n",
                gaps.Count, sum / 1000, gaps.Count * 1000 / sum, median, gaps[(int)(gaps.Count * .99)], gaps[(int)(gaps.Count * .999)],
                gaps[gaps.Count - 1], late, limit, cpu[cpu.Count / 2], cpu[(int)(cpu.Count * .99)], cpu[cpu.Count - 1],
                GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
            log.AppendFormat(Invariant, "frames over 2 ms of CPU time: {0} (steps in ms, first 40)\r\n", slowCount);
            log.Append(slow).AppendLine("late frames in detail (first 40):").Append(details);
        }
    }
}
