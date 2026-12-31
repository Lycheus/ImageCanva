using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Threading;

namespace ImageCanvas
{
    // Pump the import queue without a window or a graphics device. Real WIC reads exercise the worker handoff.
    static class ImportTests
    {
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        static T Field<T>(object obj, string name) { return (T)obj.GetType().GetField(name, Flags).GetValue(obj); }
        static object Call(App app, string name, params object[] args) { return typeof(App).GetMethod(name, Flags).Invoke(app, args); }
        static bool Pending(App app) { return (bool)typeof(App).GetProperty("ImportsPending", Flags).GetValue(app, null); }
        static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
        static void WaitUntil(Func<bool> ready)
        {
            Stopwatch timer = Stopwatch.StartNew();
            while (!ready())
            {
                if (timer.Elapsed.TotalSeconds > 10) throw new TimeoutException("Import or sort did not finish");
                Thread.Sleep(2);
            }
        }

        public static void Run()
        {
            App app = new App();
            Renderer r = Field<Renderer>(app, "r");
            r.Width = 1280; r.Height = 720; r.VramBudget = 512L << 20;
            Loader loader = new Loader(IntPtr.Zero, 0);
            typeof(App).GetField("loader", Flags).SetValue(app, loader);
            List<Item> items = Field<List<Item>>(app, "items");
            string prefix = Path.Combine(Path.GetTempPath(), "image-canvas-" + Guid.NewGuid().ToString("N"));
            string a = prefix + "-2.png", b = prefix + "-10.png";
            try
            {
                using (Bitmap image = new Bitmap(41, 29)) { image.Save(a, ImageFormat.Png); image.Save(b, ImageFormat.Png); }
                File.SetLastWriteTimeUtc(b, DateTime.UtcNow.AddDays(-1));
                string[] many = new string[130];
                for (int i = 0; i < many.Length; i++) many[i] = a;
                object first = Call(app, "Prepare", many, 0, true);
                object second = Call(app, "Prepare", new string[] { b, prefix + "-missing.png" }, 0, true);
                WaitUntil(delegate { return Field<bool>(first, "published") && Field<bool>(second, "published"); });
                Call(app, "TakeBatches");
                Check(items.Count == 128 && Pending(app), "First group should be visible while later imports wait");
                WaitUntil(delegate { Call(app, "TakeBatches"); return !Pending(app); });
                Check(items.Count == 131 && items[129].path == a && items[130].path == b, "Import order changed");
                Check(Field<int>(app, "ImportFailures") == 1, "Missing header failure count");

                Item last = items[130];
                Call(app, "FitOne", last);
                double target = Field<View>(app, "tgt").x;
                Call(app, "Remove", items[0]);
                Check(Field<View>(app, "tgt").x > target, "Removing a predecessor lost the fitted target");
                string[] hover = { a };
                object batch = Call(app, "Prepare", hover, 0, false);
                typeof(App).GetField("ahead", Flags).SetValue(app, batch);
                WaitUntil(delegate { Call(app, "TakeBatches"); return Field<bool>(batch, "ready"); });
                Item warmed = Field<List<Item>>(batch, "items")[0];
                Call(app, "DropFiles", (object)hover);
                Check(items[0] == warmed && !Pending(app), "Drop failed to reuse the prepared item");
                Check(Field<View>(app, "tgt").x == target, "Insertion failed to restore the fitted target");

                Call(app, "Sort", 2);
                WaitUntil(delegate { Call(app, "TakeBatches"); return Field<object>(app, "sorting") == null; });
                Check(items[0] == last, "Modified date sort failed");
                Call(app, "Sort", 1);
                WaitUntil(delegate { Call(app, "TakeBatches"); return Field<object>(app, "sorting") == null; });
                Check(items[130] == last, "Natural filename sort failed");
                Call(app, "Sort", 2);
                Call(app, "Remove", last);
                WaitUntil(delegate { Call(app, "TakeBatches"); return Field<object>(app, "sorting") == null; });
                Check(items.Count == 130 && !items.Contains(last), "A stale sort reinserted a removed image");

                // Changing the look of the canvas has nothing to do with a running sort.
                Call(app, "Clear");
                Call(app, "Prepare", new string[] { a, b }, 0, true);
                WaitUntil(delegate { Call(app, "TakeBatches"); return !Pending(app); });
                Call(app, "Sort", 2);
                Call(app, "Layout");
                WaitUntil(delegate { Call(app, "TakeBatches"); return Field<object>(app, "sorting") == null; });
                Check(items[0].path == b, "A layout change cancelled the sort");

                // A sort requested while files are still arriving covers all of them in the end.
                Call(app, "Clear");
                object early = Call(app, "Prepare", many, int.MaxValue, true);
                Call(app, "Prepare", new string[] { b }, int.MaxValue, true);
                WaitUntil(delegate { return Field<bool>(early, "published"); });
                Call(app, "TakeBatches");
                Check(items.Count == 128 && Pending(app), "Expected a running import");
                Call(app, "Sort", 2);
                WaitUntil(delegate { Call(app, "TakeBatches"); return !Pending(app) && Field<object>(app, "sorting") == null; });
                Check(items.Count == 131 && items[0].path == b, "Sorting during an import was lost");

                object queued = Call(app, "Prepare", many, 0, true);
                WaitUntil(delegate { return Field<bool>(queued, "published"); });
                Call(app, "Clear");
                Call(app, "TakeBatches");
                Check(Field<bool>(queued, "cancelled") && !Pending(app) && items.Count == 0, "Clear allowed a pending import to return");
            }
            finally { loader.Stop(); File.Delete(a); File.Delete(b); }
        }
    }
}
