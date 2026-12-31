using System;
using System.Collections.Generic;
using System.Reflection;

namespace ImageCanvas
{
    static class GraphicsTests
    {
        const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic;
        static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

        public static void Run()
        {
            // Each padded 32x32 block and its five smaller mip levels total 5,460 bytes.
            Check(Tiler.Estimate(1, 1) == 5460, "Small texture padding");
            Check(Tiler.Estimate(960, 960) == 30 * 30 * 5460, "Single tile payload");
            Check(Tiler.Estimate(961, 1) == 33 * 5460, "Horizontal gutter and padding");
            Check(Tiler.Estimate(1, 961) == 33 * 5460, "Vertical gutter and padding");
            Check(Tiler.Estimate(int.MaxValue, int.MaxValue) == long.MaxValue, "Texture size overflow");

            // Inspect the grant directly so a busy machine cannot make a timing assertion flaky.
            FieldInfo tokens = typeof(UploadGate).GetField("tokens", Flags);
            FieldInfo typical = typeof(UploadGate).GetField("typical", Flags);
            FieldInfo rate = typeof(UploadGate).GetField("rate", Flags);
            object initialRate = rate.GetValue(null);
            try
            {
                UploadGate.Idle();
                UploadGate.SetRefresh(1.0 / 60);
                lock (UploadGate.Turn) for (int i = 0; i < 128; i++) UploadGate.Take(4L << 20);
                UploadGate.Frame(1.0 / 60);
                long grant = (long)tokens.GetValue(null);
                Check(grant > 0 && grant <= 64000000, "Idle uploads consumed the first moving frame");
                lock (UploadGate.Turn) UploadGate.Take(4096);
                Check((long)tokens.GetValue(null) == grant - 4096, "Moving upload escaped the budget");

                for (int i = 0; i < 64; i++) UploadGate.Frame(1.0 / 144);
                Check((double)typical.GetValue(null) < .008, "Missed the faster secondary display");
                double before = (double)rate.GetValue(null);
                UploadGate.Frame(3.0 / 144);
                Check((double)rate.GetValue(null) < before, "Late frame did not reduce the upload rate");
                for (int i = 0; i < 32; i++) UploadGate.Frame(1.0 / 60);
                Check((double)typical.GetValue(null) > .016, "Missed the slower display");
            }
            finally { UploadGate.Idle(); UploadGate.SetRefresh(1.0 / 60); rate.SetValue(null, initialRate); }
        }

        // A real D3D11 upload exercises the full-size center tile and partial edges without a window.
        public static unsafe void RunDevice()
        {
            Renderer renderer = new Renderer();
            try
            {
                renderer.CreateDevice();
                const int w = 1921, h = 1921;
                fixed (byte* pixels = new byte[w * h * 4])
                {
                    TexSet tex = Tiler.Build(renderer.device, pixels, w, h, 2);
                    try { Check(tex.bytes == Tiler.Estimate(w, h), "Uploaded bytes differed from reservation"); }
                    finally { tex.Release(); }
                }
                Stack<IntPtr> pool = (Stack<IntPtr>)typeof(Tiler).GetField("buffers", Flags).GetValue(null);
                Check(pool.Count > 0 && pool.Count <= 8, "Unexpected scratch buffer retention");
                Tiler.Trim();
                Check(pool.Count == 0, "Trim retained scratch buffers");
            }
            finally { Tiler.Trim(); renderer.Dispose(); }
        }
    }
}
