// Toolbar, labels and messages. Drawn once into small textures and only redrawn when their content changes.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Threading;

namespace ImageCanvas
{
    sealed class Painting { public int w, h; public Action<Graphics> paint; }

    // A small texture whose content is painted on a background thread. The frame loop only ever swaps in finished
    // textures, so text rendering can not delay a frame; until the new version is ready the old one stays visible.
    sealed unsafe class UiTex
    {
        static readonly Queue<UiTex> queue = new Queue<UiTex>(); static Thread painter; public static IntPtr Window;
        public static readonly object Gdi = new object(); // GDI+ fonts must not be used by two threads at once

        public IntPtr srv; public int w, h; public object Tag;
        string key; int gen; bool queued;
        Func<Painting> job; object jobTag; IntPtr device;
        IntPtr newSrv; int newW, newH; object newTag;

        public void Request(Renderer r, string wanted, object tag, Func<Painting> make)
        {
            if (key == wanted) return;
            key = wanted;
            lock (this)
            {
                job = make; jobTag = tag;
                if (device == IntPtr.Zero) { device = (IntPtr)r.device; Com.AddRef(r.device); }
                if (queued) return;
                queued = true;
            }
            lock (queue)
            {
                if (painter == null) { painter = new Thread(Work); painter.IsBackground = true; painter.Name = "Text"; painter.Start(); }
                queue.Enqueue(this); Monitor.Pulse(queue);
            }
        }

        static void Work()
        {
            while (true)
            {
                UiTex t;
                lock (queue) { while (queue.Count == 0) Monitor.Wait(queue); t = queue.Dequeue(); }
                try { t.Paint(); } catch (Exception) { } // only possible while the graphics device is being replaced
            }
        }

        void Paint()
        {
            Func<Painting> make; object tag; int g; IntPtr dev;
            lock (this) { queued = false; make = job; tag = jobTag; g = gen; dev = device; if (make == null || dev == IntPtr.Zero) return; Com.AddRef((void*)dev); }
            IntPtr made = IntPtr.Zero; int mw, mh;
            try
            {
                lock (Gdi)
                {
                    Painting p = make(); mw = Math.Max(1, p.w); mh = Math.Max(1, p.h);
                    using (Bitmap b = new Bitmap(mw, mh, PixelFormat.Format32bppPArgb))
                    {
                        using (Graphics gr = Graphics.FromImage(b))
                        {
                            gr.SmoothingMode = SmoothingMode.AntiAlias; gr.TextRenderingHint = TextRenderingHint.AntiAliasGridFit; gr.PixelOffsetMode = PixelOffsetMode.Half;
                            p.paint(gr);
                        }
                        BitmapData d = b.LockBits(new Rectangle(0, 0, mw, mh), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                        try { SubData s = new SubData(); s.mem = (void*)d.Scan0; s.pitch = (uint)d.Stride; made = Renderer.CreateTexture((void*)dev, mw, mh, 1, &s); }
                        finally { b.UnlockBits(d); }
                    }
                }
            }
            finally { Com.Release((void*)dev); }
            lock (this)
            {
                IntPtr drop = made;
                if (g == gen) { drop = newSrv; newSrv = made; newW = mw; newH = mh; newTag = tag; }
                Com.Release((void*)drop);
            }
            Win.PostMessageW(Window, Win.WM_APP_LOADED, IntPtr.Zero, IntPtr.Zero);
        }

        // Takes over a finished painting, if there is one. Returns false while there is nothing to show yet.
        public bool Ready()
        {
            if (Volatile.Read(ref newSrv) != IntPtr.Zero)
                lock (this) { Com.Release((void*)srv); srv = newSrv; w = newW; h = newH; Tag = newTag; newSrv = IntPtr.Zero; }
            return srv != IntPtr.Zero;
        }

        public void Reset()
        {
            lock (this)
            {
                gen++; key = null; job = null; Tag = null;
                Com.Release((void*)srv); Com.Release((void*)newSrv); Com.Release((void*)device); srv = newSrv = device = IntPtr.Zero;
            }
        }
        public void Show(Renderer r, double x, double y, float alpha)
        {
            r.Sprite(srv, (float)Math.Round(x), (float)Math.Round(y), w, h, 0, 0, 1, 1, Color4.White(alpha));
        }
    }
    enum Cmd { None, Open, Horizontal, Vertical, Match, Gap, Sort, FitAll, Actual, Filter, ChipClose, ChipGrip }

    sealed class Ui
    {
        sealed class Btn { public Cmd id; public string label, icon; public float x, w; public bool lineBefore; }

        public float S = 1;
        readonly List<Btn> btns = new List<Btn>();
        readonly UiTex bar = new UiTex(), digits = new UiTex(), chip = new UiTex(), hint = new UiTex(), toast = new UiTex();
        Font font, small, big;
        StringFormat fmt, elide;
        float digitW, barW; int zoomX;
        static readonly Color Text = Color.FromArgb(232, 232, 236), Dim = Color.FromArgb(160, 160, 170), Accent = Color.FromArgb(64, 132, 246);

        // Screen rectangles from the last frame, used for hit testing
        public RectangleF BarRect, ChipRect;

        public Ui()
        {
            fmt = new StringFormat(StringFormat.GenericTypographic);
            fmt.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces; fmt.LineAlignment = StringAlignment.Center;
            elide = new StringFormat(fmt); elide.Trimming = StringTrimming.EllipsisCharacter;
        }

        void Add(Cmd id, string label, string icon, bool line)
        {
            Btn b = new Btn(); b.id = id; b.label = label; b.icon = icon; b.lineBefore = line; btns.Add(b);
        }

        public void SetScale(float s) { lock (UiTex.Gdi) Rescale(s); }
        void Rescale(float s)
        {
            S = s; Reset();
            font = new Font("Segoe UI", 13 * s, FontStyle.Regular, GraphicsUnit.Pixel);
            small = new Font("Segoe UI", 12 * s, FontStyle.Regular, GraphicsUnit.Pixel);
            big = new Font("Segoe UI", 22 * s, FontStyle.Regular, GraphicsUnit.Pixel);
            btns.Clear();
            Add(Cmd.Open, "Open", "+", false);
            Add(Cmd.Horizontal, "Horizontal", "h", true); Add(Cmd.Vertical, "Vertical", "v", false);
            Add(Cmd.Match, "Match size", null, true); Add(Cmd.Gap, "Gap", null, false); Add(Cmd.Sort, "Sort", null, false);
            Add(Cmd.FitAll, "Fit", null, true); Add(Cmd.Actual, "1:1", null, false); Add(Cmd.Filter, "Upscale", null, false);
            float x = 6 * s;
            foreach (Btn b in btns)
            {
                if (b.lineBefore) x += 9 * s;
                b.x = (float)Math.Round(x);
                b.w = (float)Math.Ceiling(Measure(b.label, font) + (b.icon != null ? 22 * s : 0) + 20 * s);
                x = b.x + b.w + 2 * s;
            }
            zoomX = (int)(x + 6 * s); digitW = (float)Math.Ceiling(Measure("0", font) + 1);
            barW = zoomX + digitW * 5 + 12 * s;
        }

        // Forget all textures, for example after the graphics device was recreated.
        public void Reset()
        {
            bar.Reset(); digits.Reset(); chip.Reset(); hint.Reset(); toast.Reset();
        }

        static readonly Bitmap scratch = new Bitmap(1, 1);
        float Measure(string t, Font f)
        {
            using (Graphics g = Graphics.FromImage(scratch))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                return g.MeasureString(t, f, PointF.Empty, fmt).Width;
            }
        }

        static GraphicsPath Round(RectangleF r, float rad)
        {
            GraphicsPath p = new GraphicsPath(); float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90); p.CloseFigure();
            return p;
        }
        static void Fill(Graphics g, Color c, RectangleF r, float rad)
        {
            using (GraphicsPath p = Round(r, rad)) using (Brush b = new SolidBrush(c)) g.FillPath(b, p);
        }
        void Panel(Graphics g, float w, float h, float rad)
        {
            Fill(g, Color.FromArgb(240, 32, 32, 37), new RectangleF(0, 0, w, h), rad);
            using (GraphicsPath p = Round(new RectangleF(.5f, .5f, w - 1, h - 1), rad)) using (Pen pen = new Pen(Color.FromArgb(70, 255, 255, 255))) g.DrawPath(pen, p);
        }
        void Str(Graphics g, string t, Font f, Color c, float x, float y, float w, float h, StringFormat sf)
        {
            using (Brush b = new SolidBrush(c)) g.DrawString(t, f, b, new RectangleF(x, y, w, h), sf);
        }

        public Cmd HitBar(float x, float y)
        {
            foreach (Btn b in btns)
                if (x >= BarRect.X + b.x && x < BarRect.X + b.x + b.w) return b.id;
            return Cmd.None;
        }

        public void DrawBar(Renderer r, Cmd hover, bool horizontal, bool match, bool gap, int zoomPercent)
        {
            int h = (int)(44 * S), w = (int)barW;
            BarRect = new RectangleF((float)Math.Round((r.Width - w) / 2.0), (float)Math.Round(r.Height - h - 14 * S), w, h);
            bar.Request(r, hover + "|" + horizontal + match + gap, null, delegate
            {
                Painting pt = new Painting(); pt.w = w; pt.h = h;
                pt.paint = delegate(Graphics g)
                {
                    Panel(g, w, h, 11 * S);
                    foreach (Btn b in btns)
                    {
                        bool on = (b.id == Cmd.Horizontal && horizontal) || (b.id == Cmd.Vertical && !horizontal) || (b.id == Cmd.Match && match) || (b.id == Cmd.Gap && gap);
                        RectangleF rc = new RectangleF(b.x, 6 * S, b.w, h - 12 * S);
                        if (on) Fill(g, Accent, rc, 7 * S);
                        else if (b.id == hover) Fill(g, Color.FromArgb(38, 255, 255, 255), rc, 7 * S);
                        if (b.lineBefore) using (Brush l = new SolidBrush(Color.FromArgb(46, 255, 255, 255))) g.FillRectangle(l, (float)Math.Round(b.x - 6 * S), 12 * S, Math.Max(1, (float)Math.Floor(S)), h - 24 * S);
                        float tx = b.x + 10 * S;
                        Color c = on ? Color.White : Text;
                        if (b.icon != null) { Icon(g, b.icon, tx, (h - 16 * S) / 2, c); tx += 22 * S; }
                        Str(g, b.label, font, c, tx, 0, b.w, h - S, fmt);
                    }
                    using (Brush l = new SolidBrush(Color.FromArgb(46, 255, 255, 255))) g.FillRectangle(l, zoomX - 4 * S, 12 * S, Math.Max(1, (float)Math.Floor(S)), h - 24 * S);
                };
                return pt;
            });
            if (!bar.Ready()) return;
            bar.Show(r, BarRect.X, BarRect.Y, 1);
            if (zoomPercent <= 0) return;
            // The zoom figure changes every frame while zooming, so it is composed from a digit strip instead of being redrawn.
            digits.Request(r, "digits", null, delegate
            {
                Painting pt = new Painting(); pt.w = (int)(digitW * 12); pt.h = h;
                pt.paint = delegate(Graphics g)
                {
                    for (int i = 0; i < 10; i++) Str(g, i.ToString(), font, Text, i * digitW, 0, digitW * 2, h - S, fmt);
                    Str(g, "%", font, Text, 10 * digitW, 0, digitW * 2, h - S, fmt);
                };
                return pt;
            });
            if (!digits.Ready()) return;
            int n = zoomPercent, len = 1; while (n >= 10) { n /= 10; len++; }
            float x = (float)Math.Round(BarRect.X + zoomX + (5 - len - 1) * digitW * .5f + 4 * S); n = zoomPercent;
            for (int i = len - 1; i >= 0; i--) { Digit(r, x + i * digitW, n % 10, 1); n /= 10; }
            Digit(r, x + len * digitW, 10, 2);
        }
        void Digit(Renderer r, float x, int cell, int cells)
        {
            r.Sprite(digits.srv, x, BarRect.Y, digitW * cells, digits.h, cell * digitW / digits.w, 0, (cell + cells) * digitW / digits.w, 1, Color4.White(1));
        }

        void Icon(Graphics g, string icon, float x, float y, Color c)
        {
            using (Brush b = new SolidBrush(c))
            {
                float u = S;
                if (icon == "+") { g.FillRectangle(b, x + 7 * u, y + 2 * u, 2 * u, 12 * u); g.FillRectangle(b, x + 2 * u, y + 7 * u, 12 * u, 2 * u); }
                for (int i = 0; i < 3; i++)
                {
                    if (icon == "h") Fill(g, c, new RectangleF(x + (0.5f + i * 5.2f) * u, y + 2 * u, 4.2f * u, 12 * u), 1 * u);
                    if (icon == "v") Fill(g, c, new RectangleF(x + 2 * u, y + (0.5f + i * 5.2f) * u, 12 * u, 4.2f * u), 1 * u);
                }
            }
        }

        // Label shown on the image under the pointer: a grip for reordering, the file name and a remove button.
        public void DrawChip(Renderer r, Item it, float x, float y, int maxW, Cmd hover)
        {
            int h = (int)(30 * S);
            int reduction = it.full != null && (it.full.w < it.srcW || it.full.h < it.srcH)
                ? Loader.Reduction(it, r.VramBudget) : 1;
            chip.Request(r, it.path + "|" + it.GetHashCode() + hover + maxW + "|" + reduction, it, delegate
            {
                string dims = it.dispW + " × " + it.dispH;
                if (reduction > 1) dims += "  ·  1/" + reduction + " resolution";
                float nameW = Measure(it.name, small) + 2, dimW = Measure(dims, small) + 2, fixedW = (26 + 30) * S;
                bool showDims = maxW > fixedW + dimW + 80 * S;
                float room = maxW - fixedW - (showDims ? dimW + 10 * S : 0);
                bool showName = room > 24 * S;
                nameW = showName ? Math.Min(nameW, room) : 0;
                int w = (int)Math.Ceiling(fixedW + nameW + (showDims ? dimW + 10 * S : 0));
                Painting pt = new Painting(); pt.w = w; pt.h = h;
                pt.paint = delegate(Graphics g)
                {
                    Panel(g, w, h, 8 * S);
                    if (hover == Cmd.ChipClose) Fill(g, Color.FromArgb(205, 60, 60), new RectangleF(w - 26 * S, 4 * S, 22 * S, h - 8 * S), 5 * S);
                    using (Brush b = new SolidBrush(hover == Cmd.ChipGrip ? Text : Dim))
                        for (int i = 0; i < 6; i++) g.FillEllipse(b, (9 + (i % 2) * 5) * S, h / 2f + ((i / 2) - 1) * 5 * S - 1.25f * S, 2.5f * S, 2.5f * S);
                    if (showName) Str(g, it.name, small, Text, 24 * S, 0, nameW, h - S, elide);
                    if (showDims) Str(g, dims, small, Dim, 24 * S + nameW + 10 * S, 0, dimW, h - S, fmt);
                    using (Pen p = new Pen(hover == Cmd.ChipClose ? Color.White : Dim, 1.4f * S))
                    {
                        float cx = w - 15 * S, cy = h / 2f, a = 3.6f * S;
                        g.DrawLine(p, cx - a, cy - a, cx + a, cy + a); g.DrawLine(p, cx - a, cy + a, cx + a, cy - a);
                    }
                };
                return pt;
            });
            if (!chip.Ready() || chip.Tag != it) { ChipRect = RectangleF.Empty; return; } // never show another image's label
            chip.Show(r, x, y, 1);
            ChipRect = new RectangleF(x, y, chip.w, chip.h);
        }

        public void DrawHint(Renderer r, string title, string sub)
        {
            hint.Request(r, title, null, delegate
            {
                Painting pt = new Painting(); int w = (int)Math.Ceiling(Math.Max(Measure(title, big), Measure(sub, font)) + 8 * S);
                pt.w = w; pt.h = (int)(74 * S);
                StringFormat c = new StringFormat(fmt); c.Alignment = StringAlignment.Center;
                pt.paint = delegate(Graphics g) { Str(g, title, big, Text, 0, 0, w, 40 * S, c); Str(g, sub, font, Dim, 0, 42 * S, w, 28 * S, c); };
                return pt;
            });
            if (hint.Ready()) hint.Show(r, (r.Width - hint.w) / 2.0, (r.Height - hint.h) / 2.0 - 20 * S, 1);
        }

        public void DrawToast(Renderer r, string text, float alpha)
        {
            float limit = r.Width - 40 * S;
            toast.Request(r, text, text, delegate
            {
                Painting pt = new Painting(); int w = (int)Math.Min(limit, Math.Ceiling(Measure(text, font) + 34 * S)), h = (int)(38 * S);
                pt.w = w; pt.h = h;
                pt.paint = delegate(Graphics g) { Panel(g, w, h, 9 * S); Str(g, text, font, Text, 16 * S, 0, w - 30 * S, h - S, elide); };
                return pt;
            });
            if (toast.Ready() && (string)toast.Tag == text) toast.Show(r, (r.Width - toast.w) / 2.0, 16 * S, alpha);
        }
    }
}
