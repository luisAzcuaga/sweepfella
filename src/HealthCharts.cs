using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace Sweepfella
{
    /// <summary>
    /// The two pictures at the top of the Health summary, drawn with GDI+ (nothing to ship): a pie of used and free
    /// space per disk, the way a drive's Properties showed it in Windows 95, and a bar of the PC's memory split
    /// among the programs using the most, everything else, and what is free.
    /// </summary>
    sealed class HealthCharts : Control
    {
        public const int MaxPrograms = 5;
        const int MaxDrives = 3;

        sealed class Drive
        {
            public string Name;
            public long Total, Free;
        }

        sealed class Slice
        {
            public string Name;
            public long Bytes;
            public Color Color;
            public bool Outline;   // free memory: an empty box, not a color
        }

        // Windows 95's own pair for the pie; its outline and labels say which is which, not the color alone.
        static readonly Color UsedColor = Color.FromArgb(0, 0, 255), FreeColor = Color.FromArgb(255, 0, 255);

        // One color per program, always in this order: a sequence checked to stay apart for color-blind readers.
        static readonly Color[] LightSeries = { Hex(0x257de0), Hex(0xf47230), Hex(0x00b894), Hex(0xf2a600), Hex(0xee7fac) };
        static readonly Color[] DarkSeries = { Hex(0x338ced), Hex(0xe76624), Hex(0x00a888), Hex(0xd28e05), Hex(0xe24d8b) };

        readonly List<Drive> drives = new List<Drive>();
        readonly List<Slice> memory = new List<Slice>();
        long memoryTotal, memoryUsed;
        int headerReserve;

        /// <summary>Pixels kept clear at the right end of the memory's title line, for controls the owner puts there.</summary>
        public int HeaderReserve
        {
            get { return headerReserve; }
            set { if (headerReserve == value) return; headerReserve = value; Invalidate(); }
        }

        public HealthCharts()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Dock = DockStyle.Top;
            BackColor = Theme.Surface;
            Height = 0;   // nothing to show until the first scan ends
        }

        static Color Hex(int rgb) { return Color.FromArgb(255, Color.FromArgb(rgb)); }

        /// <summary>Reads the disks and the memory as they are now; which programs use the most is given, largest first.</summary>
        public void Show(List<KeyValuePair<string, long>> programs)
        {
            drives.Clear();
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.DriveType == DriveType.Fixed && d.IsReady && d.TotalSize > 0 && drives.Count < MaxDrives)
                        drives.Add(new Drive { Name = d.Name.TrimEnd('\\'), Total = d.TotalSize, Free = d.TotalFreeSpace });
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            memory.Clear();
            memoryTotal = memoryUsed = 0;
            try
            {
                var info = new Microsoft.VisualBasic.Devices.ComputerInfo();
                memoryTotal = (long)info.TotalPhysicalMemory;
                memoryUsed = memoryTotal - (long)info.AvailablePhysicalMemory;
            }
            catch (System.ComponentModel.Win32Exception) { }
            if (memoryTotal > 0)
            {
                var series = Theme.IsDark ? DarkSeries : LightSeries;
                long left = memoryUsed;
                foreach (var program in programs.Take(MaxPrograms))
                {
                    // A program's processes share some memory, so their sum can run past what is really in use.
                    long bytes = Math.Min(program.Value, left);
                    if (bytes <= 0) break;
                    memory.Add(new Slice { Name = program.Key, Bytes = bytes, Color = series[memory.Count] });
                    left -= bytes;
                }
                if (left > 0) memory.Add(new Slice { Name = L.T("health.chart.rest"), Bytes = left, Color = Blend(Theme.Subtle, Theme.Surface, 0.45) });
                memory.Add(new Slice { Name = L.T("health.chart.free"), Bytes = memoryTotal - memoryUsed, Color = Theme.Surface, Outline = true });
            }
            Height = drives.Count == 0 && memory.Count == 0 ? 0 : (int)(164 * Scale());
            Invalidate();
        }

        float Scale() { return Ui.DpiScale(this); }

        static Color Blend(Color a, Color b, double share)
        {
            return Color.FromArgb((int)(a.R * share + b.R * (1 - share)), (int)(a.G * share + b.G * (1 - share)), (int)(a.B * share + b.B * (1 - share)));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            if (Height == 0) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float s = Scale();
            using (var bold = new Font(Font, FontStyle.Bold))
            {
                int x = (int)(4 * s);
                foreach (var d in drives)
                {
                    DrawDrive(g, d, x, s, bold);
                    x += (int)(168 * s);
                }
                if (memory.Count > 0) DrawMemory(g, x + (int)(8 * s), s, bold);
            }
            using (var pen = new Pen(Theme.Border)) g.DrawLine(pen, 0, Height - 1, Width, Height - 1);
        }

        void DrawDrive(Graphics g, Drive d, int x, float s, Font bold)
        {
            int titleWidth = TextRenderer.MeasureText(g, d.Name, bold, Size.Empty, TextFormatFlags.NoPadding).Width;
            Write(g, d.Name, bold, Theme.Text, x, 0, (int)(160 * s));
            Write(g, Bytes.Format(d.Total), Font, Theme.Subtle, x + titleWidth + (int)(8 * s), 0, (int)(120 * s));

            var top = new Rectangle(x + (int)(4 * s), (int)(26 * s), (int)(116 * s), (int)(54 * s));
            int depth = (int)(11 * s);
            float free = d.Total > 0 ? 360f * d.Free / d.Total : 0;
            // The free slice starts at the right and comes round the front, where the pie's thickness shows.
            for (int i = depth; i >= 1; i--)
            {
                var layer = new Rectangle(top.X, top.Y + i, top.Width, top.Height);
                Pie(g, layer, ControlPaint.Dark(FreeColor, 0.25f), 0, free);
                Pie(g, layer, ControlPaint.Dark(UsedColor, 0.25f), free, 360 - free);
            }
            Pie(g, top, FreeColor, 0, free);
            Pie(g, top, UsedColor, free, 360 - free);
            using (var pen = new Pen(Color.Black, 1))
            {
                g.DrawEllipse(pen, top);
                g.DrawArc(pen, top.X, top.Y + depth, top.Width, top.Height, 0, 180);
                g.DrawLine(pen, top.X, top.Y + top.Height / 2, top.X, top.Y + top.Height / 2 + depth);
                g.DrawLine(pen, top.Right, top.Y + top.Height / 2, top.Right, top.Y + top.Height / 2 + depth);
                if (free > 0.5f && free < 359.5f) { g.DrawPie(pen, top, 0, free); }
            }

            int y = top.Bottom + depth + (int)(10 * s), line = (int)(18 * s), width = (int)(156 * s);
            int percent = d.Total > 0 ? (int)Math.Round(100.0 * (d.Total - d.Free) / d.Total) : 0;
            Legend(g, UsedColor, false, L.T("health.chart.used", Bytes.Format(d.Total - d.Free), percent), x, y, width, s);
            Legend(g, FreeColor, false, L.T("health.chart.free_space", Bytes.Format(d.Free)), x, y + line, width, s);
        }

        static void Pie(Graphics g, Rectangle r, Color color, float start, float sweep)
        {
            if (sweep <= 0) return;
            using (var brush = new SolidBrush(color))
            {
                if (sweep >= 360) g.FillEllipse(brush, r);
                else g.FillPie(brush, r, start, sweep);
            }
        }

        void DrawMemory(Graphics g, int x, float s, Font bold)
        {
            int width = Width - x - (int)(10 * s);
            if (width < 120 * s) return;
            string title = L.T("health.chart.memory");
            int titleWidth = TextRenderer.MeasureText(g, title, bold, Size.Empty, TextFormatFlags.NoPadding).Width;
            Write(g, title, bold, Theme.Text, x, 0, width);
            Write(g, L.T("health.chart.memory_use", Bytes.Format(memoryUsed), Bytes.Format(memoryTotal)), Font, Theme.Subtle, x + titleWidth + (int)(8 * s), 0, width - titleWidth - (int)(8 * s) - headerReserve);

            // One bar for all the memory; a sliver of background between parts keeps neighbours apart.
            var bar = new Rectangle(x, (int)(26 * s), width, (int)(22 * s));
            int gap = Math.Max(2, (int)(2 * s));
            float at = bar.X;
            g.SmoothingMode = SmoothingMode.None;
            foreach (var part in memory)
            {
                float w = (float)((double)bar.Width * part.Bytes / memoryTotal);
                var r = new RectangleF(at, bar.Y, Math.Max(1, w - gap), bar.Height);
                if (part.Outline)
                    using (var pen = new Pen(Theme.Border)) g.DrawRectangle(pen, r.X, r.Y, Math.Max(1, bar.Right - r.X - 1), r.Height - 1);
                else
                    using (var brush = new SolidBrush(part.Color)) g.FillRectangle(brush, r);
                at += w;
            }
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // The legend names every part, with its share and its size, in two columns.
            int line = (int)(18 * s), rows = (memory.Count + 1) / 2, column = width / 2, y0 = bar.Bottom + (int)(8 * s);
            Write(g, L.T("health.chart.memory_by"), Font, Theme.Subtle, x, y0, width);
            y0 += line + (int)(2 * s);
            for (int i = 0; i < memory.Count; i++)
            {
                var part = memory[i];
                double share = 100.0 * part.Bytes / memoryTotal;
                string text = L.T("health.chart.share", part.Name, share.ToString(share < 10 ? "0.#" : "0", L.Culture), Bytes.Format(part.Bytes));
                Legend(g, part.Color, part.Outline, text, x + (i / rows) * column, y0 + (i % rows) * line, column - (int)(8 * s), s);
            }
        }

        /// <summary>A color box and what it stands for; the text keeps the text color, the box carries the identity.</summary>
        void Legend(Graphics g, Color color, bool outline, string text, int x, int y, int width, float s)
        {
            int box = (int)(10 * s);
            var r = new Rectangle(x, y + (int)(3 * s), box, box);
            if (outline)
                using (var pen = new Pen(Theme.Border)) g.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
            else
                using (var brush = new SolidBrush(color)) g.FillRectangle(brush, r);
            Write(g, text, Font, Theme.Text, x + box + (int)(6 * s), y, width - box - (int)(6 * s));
        }

        void Write(Graphics g, string text, Font font, Color color, int x, int y, int width)
        {
            TextRenderer.DrawText(g, text, font, new Rectangle(x, y, Math.Max(1, width), font.Height + 2), color,
                                  TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }
}
