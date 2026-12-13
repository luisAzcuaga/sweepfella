using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Sweepfella
{
    /// <summary>
    /// The figures among the Health checks (free space, disks, how long a start takes, where the memory is) while
    /// they need nothing done. Plain "name: value" lines to read, the way dxdiag lays a system out, instead of rows
    /// to go through; every check that looks for problems stays in the Findings list. Not selectable: it is a
    /// read-out, not a document.
    /// </summary>
    sealed class HealthSummaryPage : UserControl
    {
        readonly HealthPage page;
        readonly RichTextBox text = new ReadOut { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = Theme.Surface, DetectUrls = false };
        readonly HealthCharts charts = new HealthCharts();
        readonly Label status = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Text = L.T("health.checking") };
        readonly Button check;
        readonly CheckBox live = new CheckBox { AutoSize = true, Anchor = AnchorStyles.Right, Checked = Settings.Get("health.live") == "1", Text = L.T("health.chart.live"), Margin = new Padding(3, 3, 12, 3) };
        readonly Timer timer = new Timer { Interval = 5000 };
        bool updating;
        List<HealthFinding> latest;   // the last scan's findings; it may end before this tab is first shown
        bool loaded;

        public HealthSummaryPage(HealthPage page)
        {
            this.page = page;
            Dock = DockStyle.Fill;
            check = Ui.MakeButton(L.T("health.check_again"), (s, e) => page.CheckAgain());

            var bottom = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 3, Margin = new Padding(0) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.Controls.Add(status, 0, 0);
            bottom.Controls.Add(live, 1, 0);
            bottom.Controls.Add(check, 2, 0);
            live.CheckedChanged += (s, e) => Settings.Set("health.live", live.Checked ? "1" : null);   // off unless the user asks; back to off leaves nothing saved
            timer.Tick += async (s, e) => await UpdateCharts();
            timer.Start();
            Disposed += (s, e) => timer.Dispose();

            var frame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 8, 4, 4), BackColor = Theme.Surface, Margin = new Padding(3) };
            frame.Controls.Add(text);
            frame.Controls.Add(charts);   // added after the text so it docks above it

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(8) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.Controls.Add(frame, 0, 0);
            root.Controls.Add(bottom, 0, 1);
            Controls.Add(root);

            page.ScanStarted += () =>
            {
                check.Enabled = false;
                status.Text = L.T("health.checking");
            };
            page.Scanned += (findings, summary) =>
            {
                check.Enabled = true;
                status.Text = summary;
                if (findings == null) return;
                latest = findings;
                if (loaded) Render(findings);
            };
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            loaded = true;
            if (latest != null) Render(latest);   // scanned while another Health tab was showing
            else text.Text = L.T("health.checking");
            page.EnsureScanned();   // this tab may be the first one opened
        }

        /// <summary>
        /// Redraws the disks and the memory bar as they are now, while this tab is the one showing and the box is
        /// ticked. The text below is the scan's and only changes with "Check again".
        /// </summary>
        async System.Threading.Tasks.Task UpdateCharts()
        {
            if (updating || !live.Checked || latest == null || !Visible || page.IsBusy) return;
            var form = FindForm();
            if (form == null || form.WindowState == FormWindowState.Minimized) return;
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
            charts.Show(findings.Where(f => f.Id == "resource_use" && f.Bytes > 0).OrderByDescending(f => f.Bytes)
                                .Select(f => new KeyValuePair<string, long>(f.Subject, f.Bytes)).ToList());
            float scale = Ui.DpiScale(this);
            int indent = (int)(14 * scale), column = (int)(270 * scale);
            var bold = new Font(text.Font, FontStyle.Bold);
            text.Clear();

            int toReview = findings.Count(f => f.Status != HealthStatus.Ok);
            Paragraph(0, 0);
            RichText.Append(text, L.T(toReview == 0 ? "health.summary.intro_none" : "health.summary.intro", toReview) + "\n", null, Theme.Subtle);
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
