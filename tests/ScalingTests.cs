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
                a.CheckEnlargement(it);
                a.CheckReduction(it);
            }
            finally { Free(it); a.r.CloseTestTarget(); Tiler.Trim(); }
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
            // Offset by a quarter pixel so that no sample falls on a nearest-neighbour tie.
            r.Filter = Upscale.Nearest;
            byte[,] point = RenderPatch(it, 1.5, 960, -.25);
            for (int y = 0; y < 48; y++) for (int x = 0; x < 48; x++)
                Check(point[y, x] == TestGray(16 + (int)((x + .75) / 1.5), (int)((y + .75) / 1.5)),
                    "Nearest changed a source pixel at fractional zoom");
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
