using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Sweepfella
{
    /// <summary>
    /// The first tab: the PC at a glance. Two pictures (disk space, memory), then, once "Analyze everything" is
    /// pressed, one line per tab saying what there is to do in it, with a link to go there, and the figures among
    /// the Health checks (free space, disks, how long a start takes) as plain "name: value" lines, the way dxdiag
    /// lays a system out. It runs each tab's own scan, so the tabs are already filled in when a link is followed;
    /// nothing is changed or deleted from here.
    /// </summary>
    sealed class SummaryPage : UserControl
    {
        sealed class TabLine
        {
            public Label Result;
        }

        readonly CleanerPage cleaner;
        readonly LeftoversPage leftovers;
        readonly HealthPage health;
        readonly RepairsPage repairs;
        readonly RichTextBox text = new ReadOut { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = Theme.Surface, DetectUrls = false };
        readonly HealthCharts charts = new HealthCharts();
        readonly TableLayoutPanel overview = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, BackColor = Theme.Surface, Padding = new Padding(0, 8, 0, 8) };
        readonly Label status = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Text = L.T("summary.start") };
        readonly Button analyze;
        readonly CheckBox live = new CheckBox { AutoSize = true, Checked = Settings.Get("health.live") == "1", Text = L.T("health.chart.live"), Margin = new Padding(0, 0, 10, 0), Padding = new Padding(0) };
        readonly LinkLabel refresh = new LinkLabel { AutoSize = true, Text = L.T("health.chart.refresh"), Margin = new Padding(0, 1, 0, 0) };
        readonly Timer timer = new Timer { Interval = 5000 };
        readonly TabLine cleanupRow, leftoversRow, healthRow, registryRow;
        bool updating, analyzing, loaded;

        /// <param name="go">Shows another tab: its index, and the index of the sub-tab inside it (-1 if it has none).</param>
        public SummaryPage(CleanerPage cleaner, LeftoversPage leftovers, HealthPage health, RepairsPage repairs, Action<int, int> go)
        {
            this.cleaner = cleaner;
            this.leftovers = leftovers;
            this.health = health;
            this.repairs = repairs;
            Dock = DockStyle.Fill;
            analyze = Ui.MakeButton(L.T("summary.analyze_all"), async (s, e) => await AnalyzeAll());

            overview.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            overview.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            overview.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            cleanupRow = AddRow(L.T("main.tab.cleanup"), L.T("summary.go", L.T("main.tab.cleanup")), () => go(1, -1));
            leftoversRow = AddRow(L.T("main.tab.leftovers"), L.T("summary.go", L.T("main.tab.leftovers")), () => go(2, 1));
            healthRow = AddRow(L.T("main.tab.health"), L.T("summary.go", L.T("health.tab.findings")), () => go(3, 0));
            registryRow = AddRow(L.T("health.tab.registry"), L.T("summary.go", L.T("health.tab.registry")), () => go(3, 1));

            var bottom = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2, Margin = new Padding(0) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.Controls.Add(status, 0, 0);
            bottom.Controls.Add(analyze, 1, 0);

            // What refreshes the pictures sits on them, at the end of the memory's title line: the button below is
            // for the analysis, which is another thing.
            var tools = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = Theme.Surface, Margin = new Padding(0), Padding = new Padding(0) };
            tools.Controls.Add(live);
            tools.Controls.Add(refresh);
            charts.Controls.Add(tools);
            EventHandler place = (s, e) =>
            {
                tools.Location = new Point(charts.Width - tools.Width - (int)(10 * Ui.DpiScale(this)), 0);
                charts.HeaderReserve = tools.Width + (int)(12 * Ui.DpiScale(this));
            };
            charts.SizeChanged += place;
            tools.SizeChanged += place;
            refresh.LinkClicked += async (s, e) => await UpdateCharts(true);
            live.CheckedChanged += (s, e) => Settings.Set("health.live", live.Checked ? "1" : null);   // off unless the user asks; back to off leaves nothing saved
            timer.Tick += async (s, e) => { if (live.Checked) await UpdateCharts(false); };
            timer.Start();
            Disposed += (s, e) => timer.Dispose();

            // Docked from the last one added: the pictures on top, the lines per tab under them, the figures in what is left.
            var frame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 8, 4, 4), BackColor = Theme.Surface, Margin = new Padding(3) };
            frame.Controls.Add(text);
            frame.Controls.Add(overview);
            frame.Controls.Add(charts);

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(8) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.Controls.Add(frame, 0, 0);
            root.Controls.Add(bottom, 0, 1);
            Controls.Add(root);

            // Health checks itself when the window opens, as it always has: its line fills in alone.
            health.Scanned += (findings, summary) => { if (IsDisposed || !loaded) return; if (findings != null) Render(findings); ShowRows(); };
            repairs.Scanned += () => { if (!IsDisposed && loaded) ShowRows(); };
            VisibleChanged += (s, e) => { if (Visible && loaded) ShowRows(); };   // a tab may have been analyzed from its own page meanwhile
        }

        TabLine AddRow(string name, string linkText, Action go)
        {
            int row = overview.RowCount++;
            overview.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var title = new Label { AutoSize = true, Text = name, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 3, 16, 3), Anchor = AnchorStyles.Left };
            var result = new Label { AutoSize = true, Text = L.T("summary.not_yet"), ForeColor = Theme.Subtle, Margin = new Padding(0, 3, 8, 3), Anchor = AnchorStyles.Left };
            var link = new LinkLabel { AutoSize = true, Text = linkText, Margin = new Padding(0, 3, 8, 3), Anchor = AnchorStyles.Right };
            link.LinkClicked += (s, e) => go();
            overview.Controls.Add(title, 0, row);
            overview.Controls.Add(result, 1, row);
            overview.Controls.Add(link, 2, row);
            return new TabLine { Result = result };
        }

        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            loaded = true;
            text.Text = L.T("summary.hint");
            if (health.Latest != null) Render(health.Latest);
            ShowRows();
            await UpdateCharts(true);   // the pictures need no analysis: the disks and the memory are read in an instant
        }

        /// <summary>
        /// Runs every tab's read-only scan at once and fills each line in as its scan ends. Leftovers is the slow
        /// one, which is why this waits for the button instead of running when the app opens.
        /// </summary>
        async System.Threading.Tasks.Task AnalyzeAll()
        {
            if (analyzing) return;
            analyzing = true;
            analyze.Enabled = false;
            status.Text = L.T("summary.analyzing");
            try
            {
                var work = new[] { Track(cleaner.AnalyzeAsync()), Track(leftovers.FindAsync()), Track(health.CheckAsync()), Track(repairs.CheckAsync()) };
                ShowRows();   // each scan has started by now: its line says so
                await System.Threading.Tasks.Task.WhenAll(work);
            }
            finally
            {
                analyzing = false;
                if (!IsDisposed)
                {
                    analyze.Enabled = true;
                    status.Text = L.T("summary.done");
                    ShowRows();
                }
            }
        }

        async System.Threading.Tasks.Task Track(System.Threading.Tasks.Task scan)
        {
            try { await scan; }
            catch (Exception) { }   // one scan failing mustn't stop the others; its line stays as it was
            if (!IsDisposed) ShowRows();
        }

        /// <summary>Says on each line what its tab has to offer, from that tab's own last scan.</summary>
        void ShowRows()
        {
            long? bytes = cleaner.RecommendedBytes;
            Set(cleanupRow, cleaner.IsBusy, bytes == null ? null : bytes.Value == 0 ? L.T("cleaner.status.nothing") : L.T("summary.cleanup", Bytes.Format(bytes.Value)), bytes > 0);

            var folders = leftovers.Leftovers;
            Set(leftoversRow, leftovers.IsBusy, folders == null ? null : folders.Count == 0 ? L.T("leftovers.none")
                : L.T("leftovers.found", folders.Count, Bytes.Format(folders.Sum(f => Math.Max(0, f.RemovableBytes)))), folders != null && folders.Count > 0);

            var findings = health.Latest;
            int attention = findings == null ? 0 : findings.Count(f => f.Status == HealthStatus.Attention), notes = findings == null ? 0 : findings.Count(f => f.Status == HealthStatus.Note);
            Set(healthRow, health.IsBusy, findings == null ? null : attention + notes == 0 ? L.T("summary.health_ok") : L.T("summary.health", attention, notes), attention + notes > 0);

            var settings = repairs.Latest;
            int changed = settings == null ? 0 : settings.Count(f => f.Status == RepairStatus.Changed), unusual = settings == null ? 0 : settings.Count(f => f.Status == RepairStatus.Unusual);
            Set(registryRow, repairs.IsBusy, settings == null ? null : changed + unusual == 0 ? L.T("summary.registry_ok") : L.T("summary.registry", changed, unusual), changed + unusual > 0);
        }

        /// <param name="found">What the tab's last scan came to; null if it has never been scanned.</param>
        static void Set(TabLine row, bool busy, string found, bool somethingToDo)
        {
            row.Result.Text = busy ? L.T("summary.working") : found ?? L.T("summary.not_yet");
            row.Result.ForeColor = !busy && found != null && somethingToDo ? Theme.Text : Theme.Subtle;
        }

        /// <summary>
        /// Redraws the disks and the memory bar as they are now. On a timer it only runs while this tab is the one
        /// showing and the box is ticked; the lines and figures below only change with an analysis.
        /// </summary>
        async System.Threading.Tasks.Task UpdateCharts(bool always)
        {
            if (updating) return;
            var form = FindForm();
            if (!always && (!Visible || form == null || form.WindowState == FormWindowState.Minimized)) return;
            updating = true;
            try
            {
                var programs = await System.Threading.Tasks.Task.Run(() => HealthScanner.MemoryByProgram(HealthCharts.MaxPrograms));
                if (!IsDisposed) charts.Show(programs);
            }
            catch (Exception) { }   // processes come and go while they are counted; the next round tries again
            finally { updating = false; }
        }

        void Render(List<HealthFinding> findings)
        {
            float scale = Ui.DpiScale(this);
            int indent = (int)(14 * scale), column = (int)(270 * scale);
            var bold = new Font(text.Font, FontStyle.Bold);
            text.Clear();

            Paragraph(0, 0);
            // Otherwise the lines that say "only readable as administrator" look like something still to come.
            if (!Elevation.IsAdmin()) RichText.Append(text, L.T("health.summary.not_admin") + "\n", null, Theme.Warning);

            foreach (var area in HealthScanner.Areas)
            {
                var items = findings.Where(f => f.Area == area && f.InSummary && f.Id != "resource_use").ToList();   // what uses the most is the bar's to show
                if (items.Count == 0) continue;
                string title = L.T("health.area." + area);
                Paragraph(0, 0);
                RichText.Append(text, "\n" + title + "\n", new Font(text.Font.FontFamily, text.Font.Size + 1, FontStyle.Bold), null);

                // What has something to say first, then the checks that found nothing.
                foreach (var check in items.GroupBy(f => f.Id).OrderBy(g => g.All(f => f.Empty) ? 1 : 0))
                {
                    string name = L.T("health." + check.Key + ".name");
                    foreach (var f in check.Where(f => f.Subject == null)) Row(name, f, indent, column);
                    var about = check.Where(f => f.Subject != null).ToList();
                    if (about.Count == 0) continue;
                    // A check named like its area ("Starts with Windows") would only repeat the heading.
                    bool nested = name != title;
                    if (nested)
                    {
                        Paragraph(indent, 0);
                        RichText.Append(text, name + "\n", null, Theme.Subtle);
                    }
                    foreach (var f in about) Row(f.Subject, f, nested ? indent * 2 : indent, column);
                }
            }
            text.SelectionStart = 0;
            text.ScrollToCaret();
        }

        /// <summary>One "name   value" line, the value in its own column and wrapping inside it.</summary>
        void Row(string label, HealthFinding f, int indent, int column)
        {
            Color? valueColor = f.Empty ? (Color?)Theme.Subtle : null;
            bool fits = TextRenderer.MeasureText(label, text.Font).Width + indent < column - 6;
            if (fits)
            {
                Paragraph(indent, column - indent);
                RichText.Append(text, label + "\t", null, Theme.Subtle);
            }
            else
            {
                // Too long for its column: the value goes on the line below, still in the value column.
                Paragraph(indent, 0);
                RichText.Append(text, label + "\n", null, Theme.Subtle);
                Paragraph(column, 0);
            }
            RichText.Append(text, f.Found + "\n", null, valueColor);
            if (!f.DetailsInSummary) return;
            Paragraph(column, 0);
            foreach (var line in f.Details) RichText.Append(text, line + "\n", null, Theme.Subtle);
        }

        /// <summary>A rich text box that only shows: no caret, no selection, an arrow for a pointer. The wheel and the scroll bar still work.</summary>
        sealed class ReadOut : RichTextBox
        {
            public ReadOut() { TabStop = false; }

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            static extern bool HideCaret(IntPtr window);

            protected override void WndProc(ref Message m)
            {
                switch (m.Msg)
                {
                    case 0x0201: case 0x0203: case 0x0204: case 0x0206: case 0x0207: case 0x0209:   // mouse buttons down and double-clicks
                        return;
                    case 0x0020:   // WM_SETCURSOR, over the text only: the scroll bar keeps its own
                        if ((m.LParam.ToInt64() & 0xFFFF) == 1 /* HTCLIENT */) { Cursor.Current = Cursors.Default; m.Result = (IntPtr)1; return; }
                        break;
                }
                base.WndProc(ref m);
                if (m.Msg == 0x0007 /* WM_SETFOCUS */) HideCaret(Handle);
            }
        }

        /// <summary>Sets how the paragraph about to be written is laid out: where it starts, and how far its wrapped lines are pushed in.</summary>
        void Paragraph(int indent, int hanging)
        {
            text.SelectionStart = text.TextLength;
            text.SelectionLength = 0;
            text.SelectionIndent = indent;
            text.SelectionHangingIndent = hanging;
            text.SelectionTabs = new[] { indent + hanging };
        }
    }
}
