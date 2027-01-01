using System;

namespace ImageCanvas
{
    // Use the normal D3D pipeline with a small render target in place of a window.
    sealed unsafe partial class Renderer
    {
        void* testTarget, staging;

        internal void OpenTestTarget(int side)
        {
            Width = Height = side;
            CreateDevice();
            CreatePipeline();
            TexDesc d = new TexDesc { w = (uint)side, h = (uint)side, mips = 1, array = 1,
                samples = 1, format = BGRA8, bind = 32 }; // D3D11_BIND_RENDER_TARGET
            void* p;
            Com.Check(Com.Call(device, 5, &d, null, &p), "Test render target"); testTarget = p;
            Com.Check(Com.Call(device, 9, testTarget, null, &p), "Test target view"); rtv = p;
            d.bind = 0; d.usage = 3; d.cpu = 0x20000; // STAGING, CPU_ACCESS_READ
            Com.Check(Com.Call(device, 5, &d, null, &p), "Test staging texture"); staging = p;
        }

        internal void CloseTestTarget()
        {
            Com.Release(ref staging); Com.Release(ref testTarget); Dispose();
        }

        internal byte[,] ReadGray(int side)
        {
            if (side < 1 || side > Width || side > Height) throw new ArgumentOutOfRangeException("side");
            if (!Submit()) throw new Exception("Offscreen draw failed");
            Com.Call(ctx, 33, null, null, null); // unbind before CopyResource
            Com.Call(ctx, 47, staging, testTarget);
            byte* map = stackalloc byte[16];
            Com.Check(Com.Call(ctx, 14, staging, null, (void*)1, null, map), "Read test pixels");
            try
            {
                byte[,] pixels = new byte[side, side];
                for (int y = 0; y < side; y++)
                {
                    byte* row = *(byte**)map + y * *(int*)(map + 8);
                    for (int x = 0; x < side; x++) pixels[y, x] = row[4 * x];
                }
                return pixels;
            }
            finally { Com.Call(ctx, 15, staging, null); }
        }
    }

    sealed unsafe partial class App
    {
        // Repeat a checkerboard and a medium-contrast edge every 32 pixels. The same
        // patch appears within a tile at x=32 and across the tile boundary at x=960.
        static int TestGray(int x, int y)
        {
            if (y < 16) return ((x + y) & 1) * 255;
            return (x & 16) == 0 ? 64 : 192;
        }

        byte[,] RenderPatch(Item it, double scale, int center, double shift)
        {
            r.Begin(); r.SetView(0, 0, 32, 0, 1);
            r.Solid(0, 0, r.Width, r.Height, new Color4(0x252525, 1));
            double x = (16 - center) * scale + shift;
            DrawItem(it, new Rc { x0 = x, y0 = shift, x1 = x + it.srcW * scale, y1 = shift + it.srcH * scale }, 1);
            return r.ReadGray((int)(32 * scale));
        }

        static void MatchPatch(byte[,] a, byte[,] b, string label)
        {
            for (int y = 0; y < a.GetLength(0); y++)
                for (int x = 0; x < a.GetLength(1); x++)
                    if (Math.Abs(a[y, x] - b[y, x]) > 1)
                        throw new Exception(label + " differs at (" + x + ", " + y + ")");
        }

        internal static void CheckScalingPixels()
        {
            App a = new App();
            Item it = new Item { srcW = 992, dispW = 992, srcH = 32, dispH = 32, orient = 1,
                previewIsFull = true, previewFade = 1 };
            try
            {
                a.r.OpenTestTarget(128);
                uint[] gray = new uint[it.srcW * it.srcH];
                for (int i = 0; i < gray.Length; i++)
                    gray[i] = 0xff000000u + 0x10101u * (uint)TestGray(i % it.srcW, i / it.srcW);
                fixed (uint* p = gray) it.preview = Tiler.Build(a.r.device, (byte*)p, it.srcW, it.srcH, 1);
                a.CheckLateFilters();
                a.CheckEnlargement(it);
                a.CheckPixelBlocks(it);
                a.CheckReduction(it);
                a.CheckEvenReduction();
            }
            finally { Free(it); a.r.CloseTestTarget(); Tiler.Trim(); }
        }

        // Filters are compiled after the first picture. Until then the basic shader has to step in.
        void CheckLateFilters()
        {
            IntPtr[] blobs = (IntPtr[])typeof(Renderer).GetField("blobs", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).GetValue(null);
            IntPtr area = blobs[(int)Ps.Area];
            try
            {
                blobs[(int)Ps.Area] = IntPtr.Zero;
                Check(r.Available(Ps.Area) == Ps.Image && r.Available(Ps.Grid) == Ps.Grid, "A missing filter must fall back to the basic shader");
            }
            finally { blobs[(int)Ps.Area] = area; }
            Check(r.Available(Ps.Area) == Ps.Area, "A filter that became ready is not used");
        }

        // Nearest draws even pixel blocks: each screen pixel shows the source pixels it covers, by their share. This also
        // holds when screen pixels lie exactly between two source pixels, where picking just one tore the image apart
        // along the diagonal between the two triangles of a quad.
        void CheckPixelBlocks(Item it)
        {
            r.Filter = Upscale.Nearest; r.ReductionFilter = Downscale.Auto;
            double[,] cases = { { 1.5, -.25 }, { 2, .5 }, { 2, 0 }, { 3, .5 }, { 4, 0 } };
            for (int c = 0; c < cases.GetLength(0); c++)
            {
                double scale = cases[c, 0], shift = cases[c, 1];
                byte[,] patch = RenderPatch(it, scale, 960, shift);
                for (int y = 1; y < patch.GetLength(0); y++) for (int x = 1; x < patch.GetLength(1); x++)
                {
                    double sum = 0; const int Parts = 24;
                    for (int v = 0; v < Parts; v++) for (int u = 0; u < Parts; u++)
                        sum += TestGray(16 + (int)((x + (u + .5) / Parts - shift) / scale), (int)((y + (v + .5) / Parts - shift) / scale));
                    Check(Math.Abs(patch[y, x] - sum / (Parts * Parts)) <= 2, "Uneven pixel blocks at " + scale + "x, offset " + shift + ", pixel " + x + ", " + y);
                }
            }
        }

        // Crossing 50 % and 25 % changes the mip levels in use. That must not be visible as a jump.
        void CheckEvenReduction()
        {
            Item noise = new Item { srcW = 512, dispW = 512, srcH = 512, dispH = 512, orient = 1, previewIsFull = true, previewFade = 1 };
            uint[] gray = new uint[512 * 512]; uint seed = 1;
            for (int i = 0; i < gray.Length; i++) { seed = seed * 1664525 + 1013904223; gray[i] = 0xff000000u + 0x10101u * (seed >> 24); }
            try
            {
                fixed (uint* p = gray) noise.preview = Tiler.Build(r.device, (byte*)p, 512, 512, 1);
                r.ReductionFilter = Downscale.Area;
                foreach (double limit in new double[] { .5, .25 })
                {
                    byte[,] above = RenderNoise(noise, limit * 1.0002), below = RenderNoise(noise, limit * .9998);
                    double change = 0;
                    for (int y = 0; y < 100; y++) for (int x = 0; x < 100; x++) change += Math.Abs(above[y, x] - below[y, x]) / 10000.0;
                    Check(change < 2, "Area averaging jumps by " + change.ToString("F1") + " levels at " + limit);
                }
            }
            finally { Free(noise); }
        }
        byte[,] RenderNoise(Item it, double scale)
        {
            r.Begin(); r.SetView(0, 0, 32, 0, 1);
            double at = 50.3 - 256 * scale;
            DrawItem(it, new Rc { x0 = at, y0 = at, x1 = at + 512 * scale, y1 = at + 512 * scale }, 1);
            return r.ReadGray(100);
        }

        void CheckEnlargement(Item it)
        {
            int[] edgeMin = new int[FilterNames.Length];
            foreach (Upscale filter in Enum.GetValues(typeof(Upscale)))
            {
                r.Filter = filter;
                byte[,] native = RenderPatch(it, 1, 960, 0);
                for (int y = 0; y < 32; y++) for (int x = 0; x < 32; x++)
                    Check(native[y, x] == TestGray(16 + x, y), "1:1 pixels changed");

                byte[,] large = RenderPatch(it, 4, 32, 0);
                MatchPatch(large, RenderPatch(it, 4, 960, 0), filter + " tile edge");
                int lo = 255, hi = 0;
                for (int x = 0; x < 128; x++) { lo = Math.Min(lo, large[96, x]); hi = Math.Max(hi, large[96, x]); }
                edgeMin[(int)filter] = lo;
                if (filter == Upscale.Auto) Check(large[96, 63] == 192, "Automatic did not sharpen at 400%");
                if (filter == Upscale.Bilinear) Check(Math.Abs(large[96, 63] - 144) <= 1, "Bilinear edge changed");
                if (filter == Upscale.Lanczos) Check(lo < 64 && hi > 192, "Unrestricted Lanczos lost its edge response");
                if (filter == Upscale.LanczosLimited) Check(lo == 64 && hi == 192, "Limited Lanczos produced a halo");
            }
            Check(64 > edgeMin[(int)Upscale.Mitchell] && edgeMin[(int)Upscale.Mitchell] > edgeMin[(int)Upscale.Bicubic]
                && edgeMin[(int)Upscale.Bicubic] > edgeMin[(int)Upscale.Lanczos], "Unexpected order of edge overshoot");
            r.Filter = Upscale.Nearest;
            byte[,] point = RenderPatch(it, 1.5, 960, -.25);
            r.ReductionFilter = Downscale.Area;
            MatchPatch(point, RenderPatch(it, 1.5, 960, -.25), "Reduction setting affected enlargement");
        }

        void CheckReduction(Item it)
        {
            byte[,] automatic = null;
            foreach (Downscale filter in Enum.GetValues(typeof(Downscale)))
            {
                r.ReductionFilter = filter;
                r.Filter = Upscale.Nearest;
                byte[,] small = RenderPatch(it, .625, 32, 0);
                r.Filter = Upscale.Lanczos;
                MatchPatch(small, RenderPatch(it, .625, 960, 0), filter + " reduction across tiles and enlargement settings");
                if (filter == Downscale.Auto) automatic = small;
                if (filter == Downscale.Trilinear)
                {
                    int delta = 0;
                    for (int y = 1; y < 9; y++) for (int x = 0; x < 20; x++)
                        delta = Math.Max(delta, Math.Abs(automatic[y, x] - small[y, x]));
                    Check(delta > 2, "Trilinear did not change the reduced checkerboard");
                }
                if (filter != Downscale.Area) continue;
                // At 5/8 scale, one output pixel covers 8x8 fifths of a source pixel.
                for (int y = 0; y < 20; y++) for (int x = 0; x < 20; x++)
                {
                    int sum = 0;
                    for (int v = 0; v < 8; v++) for (int u = 0; u < 8; u++)
                        sum += TestGray(16 + (8 * x + u) / 5, (8 * y + v) / 5);
                    Check(Math.Abs(small[y, x] - sum / 64.0) <= 1, "Incorrect fractional area coverage");
                }
            }
        }
    }
}
