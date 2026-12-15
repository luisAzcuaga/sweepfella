using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Sweepfella
{
    /// <summary>
    /// What ages a Windows installation: remnants that still load, startup programs, repeated failures and build-up.
    /// Lists what the checks that look for problems found, each with its explanation and its fix; figures that
    /// only inform go to the Summary tab, which shares this page's scan.
    /// </summary>
    sealed class HealthPage : UserControl
    {
        readonly TreeListView list = new TreeListView { MultiSelect = false, ShowItemToolTips = true, HeaderStyle = ColumnHeaderStyle.Nonclickable };
        readonly Label intro = new Label { AutoSize = true, Padding = new Padding(0, 0, 0, 8), ForeColor = Theme.Subtle, Text = L.T("health.intro") };
        readonly RichTextBox details = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = Theme.Surface, DetectUrls = false };
        readonly SplitContainer split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        readonly Label status = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Text = L.T("health.checking") };
        readonly LinkLabel webSearch = new LinkLabel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(0, 4, 0, 2), Visible = false };
        readonly Button check;
        readonly Button act;
        /// <summary>Asks for a program (by its registry path) to be shown in the Programs tab.</summary>
        public event Action<string> ShowProgram;
        /// <summary>A scan began, and ended with these findings (null if it failed) and this one-line summary.</summary>
        public event Action ScanStarted;
        public event Action<List<HealthFinding>, string> Scanned;

        readonly bool isAdmin;   // without it the tab is read-only: everything is reported, nothing can be ticked or fixed
        bool busy;
        bool loaded, scanStarted;
        List<HealthFinding> waiting;   // scanned for the summary before this page was ever shown

        /// <summary>A finding's row. One made of several parts expands into a row per part, each with its own checkbox.</summary>
        sealed class Node
        {
            public HealthFinding Finding;
            public int Order;
            public ListViewItem Item;
            public bool Expanded;
            public bool[] Picked = new bool[0];
            public readonly List<ListViewItem> Children = new List<ListViewItem>();
            public HealthAction Action { get { return Finding.Action; } }
            public int Parts { get { return Action == null ? 0 : Action.PartCount; } }
            public List<int> PickedParts { get { return Enumerable.Range(0, Parts).Where(i => Picked[i] && Pickable(i)).ToList(); } }
            public int Actionable { get { return Enumerable.Range(0, Parts).Count(Pickable); } }
            /// <summary>Whether the part gets a checkbox. Where the action takes one part at a time, none does: the selected row is the choice.</summary>
            public bool Pickable(int i) { return Action.PartCanAct(i) && !Action.OnePart; }
        }

        sealed class Part
        {
            public Node Node;
            public int Index;
        }

        /// <summary>Keeps each part right under its finding: a grouped list otherwise shows rows in the order they were added.</summary>
        sealed class RowOrder : System.Collections.IComparer
        {
            public int Compare(object x, object y)
            {
                return Rank(((ListViewItem)x).Tag).CompareTo(Rank(((ListViewItem)y).Tag));
            }

            static int Rank(object tag)
            {
                var part = tag as Part;
                return part != null ? part.Node.Order * 1000 + 1 + part.Index : ((Node)tag).Order * 1000;
            }
        }

        readonly List<Node> nodes = new List<Node>();
        readonly HashSet<string> expanded = new HashSet<string>();   // findings left expanded, kept across re-checks

        public HealthPage(bool isAdmin)
        {
            this.isAdmin = isAdmin;
            Dock = DockStyle.Fill;
            list.Columns.Add(L.T("health.col.check"), 280);
            list.Columns.Add(L.T("health.col.status"), 130);   // the longest status, in bold, has to fit
            list.Columns.Add(L.T("health.col.found"), 360);
            list.SelectedIndexChanged += (s, e) => ShowDetails();
            list.Resize += (s, e) => Ui.FillColumn(list);
            list.ToggleRequested = ToggleCheck;
            list.ExpandRequested = item => { var n = item.Tag as Node; if (n != null && n.Parts > 0) SetExpanded(n, !n.Expanded); };
            list.ParentOf = item => { var part = item.Tag as Part; return part == null ? null : part.Node.Item; };
            list.StatesReady = () => { foreach (var n in nodes) UpdateMarks(n); };
            list.ListViewItemSorter = new RowOrder();

            check = Ui.MakeButton(L.T("health.check_again"), async (s, e) => await ScanAsync());

            act = Ui.MakeButton("", async (s, e) => await ActAsync());
            act.Visible = false;

            var bottom = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 3, Margin = new Padding(0) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.Controls.Add(status, 0, 0);
            bottom.Controls.Add(act, 1, 0);
            bottom.Controls.Add(check, 2, 0);

            details.Text = L.T("health.details.hint");
            split.Panel1.Controls.Add(list);
            split.Panel2.Controls.Add(details);
            split.Panel2.Controls.Add(webSearch);
            webSearch.LinkClicked += (s, e) =>
            {
                string term = SearchTerm();
                if (term == null) return;
                var f = SelectedNode().Finding;
                string hint = f.Id.StartsWith("driver") ? "driver" : f.Id == "task_missing" ? "scheduled task"
                            : f.Id.StartsWith("service") ? "service" : f.Id.StartsWith("startup") ? "startup" : "";
                try { using (System.Diagnostics.Process.Start("https://duckduckgo.com/?q=" + Uri.EscapeDataString(("\"" + term + "\" " + hint).Trim()))) { } }
                catch (System.ComponentModel.Win32Exception) { }
            };
            split.Panel2.Padding = new Padding(4, 8, 4, 0);

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(8) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.Controls.Add(intro, 0, 0);
            root.Controls.Add(split, 0, 1);
            root.Controls.Add(bottom, 0, 2);
            root.Resize += (s, e) => intro.MaximumSize = new Size(Math.Max(100, root.ClientSize.Width - root.Padding.Horizontal - 6), 0);
            Controls.Add(root);
        }

        public bool IsBusy { get { return busy; } }

        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Ui.ScaleColumns(list);
            Ui.FillColumn(list);
            Ui.DockDetailsPane(split, 210);
            loaded = true;
            if (waiting != null) Fill(waiting);
            waiting = null;
            if (!scanStarted) await ScanAsync();   // a few seconds: event logs and the driver store
        }

        /// <summary>Checks again, as the button does (the Summary tab runs it too). Does nothing while busy.</summary>
        public async Task CheckAsync()
        {
            if (!busy) await ScanAsync();
        }

        /// <summary>The last scan's findings; null until one has finished.</summary>
        public List<HealthFinding> Latest { get; private set; }

        async Task ScanAsync()
        {
            busy = scanStarted = true;
            check.Enabled = act.Enabled = false;
            status.Text = L.T("health.checking");
            if (ScanStarted != null) ScanStarted();
            List<HealthFinding> findings = null;
            try { findings = await Task.Run(() => HealthScanner.Scan()); }
            finally
            {
                busy = false;
                check.Enabled = true;
                if (findings == null && Scanned != null && !IsDisposed) Scanned(null, "");
            }
            if (IsDisposed) return;
            Latest = findings;
            if (loaded) Fill(findings); else waiting = findings;
            int changed = findings.Count(f => f.Status == HealthStatus.Attention), unusual = findings.Count(f => f.Status == HealthStatus.Note);
            status.Text = changed + unusual == 0 ? L.T("health.summary_ok", findings.Count) : L.T("health.summary", changed, unusual, findings.Count);
            if (Scanned != null) Scanned(findings, status.Text);
        }

        /// <summary>Lists the results of every check that looks for problems; plain figures are the summary's.</summary>
        void Fill(List<HealthFinding> all)
        {
            var findings = all.Where(f => !f.InSummary).ToList();
            var selected = SelectedNode() != null ? Key(SelectedNode().Finding) : null;
            int scrolled = GetScrollPos(list.Handle, 1 /* SB_VERT */);   // refilling would jump back to the top
            list.SaveGroupStates();
            list.BeginUpdate();
            list.Items.Clear();
            list.Groups.Clear();
            nodes.Clear();
            var groups = HealthScanner.Areas.ToDictionary(a => a, a => list.Groups.Add(a, L.T("health.area." + a)));
            // Within each area, what needs attention first; otherwise the order the checks run in.
            foreach (var f in findings.Select((f, i) => new { f, i }).OrderByDescending(x => x.f.Status).ThenBy(x => x.i).Select(x => x.f))
            {
                var n = new Node { Finding = f, Order = nodes.Count };
                n.Picked = Enumerable.Range(0, n.Parts).Select(i => f.Action.PickedByDefault && f.Action.PartCanAct(i)).ToArray();
                // A check named like its area ("Starts with Windows") would only repeat the heading on every row.
                string check = L.T("health." + f.Id + ".name");
                string name = f.Subject == null ? check : check == L.T("health.area." + f.Area) ? f.Subject : check + ": " + f.Subject;
                var item = new ListViewItem(name, groups[f.Area]) { Tag = n, UseItemStyleForSubItems = false, ImageIndex = n.Parts > 0 ? TreeListView.Collapsed : TreeListView.NoArrow };
                var state = item.SubItems.Add(L.T("health.status." + f.Status.ToString().ToLowerInvariant()));
                item.SubItems.Add(f.Found);
                if (f.Status == HealthStatus.Attention) { state.ForeColor = Theme.Warning; state.Font = new Font(list.Font, FontStyle.Bold); }
                else if (f.Status == HealthStatus.Note) state.ForeColor = Theme.Warning;
                else state.ForeColor = Theme.Subtle;
                item.SubItems[2].ForeColor = f.Status == HealthStatus.Ok ? Theme.Subtle : Theme.Text;
                n.Item = item;
                nodes.Add(n);
                list.Items.Add(item);
                if (Key(f) == selected) item.Selected = true;
            }
            foreach (var g in groups.Values.Where(g => g.Items.Count == 0).ToList()) list.Groups.Remove(g);
            foreach (var n in nodes)
            {
                if (n.Parts > 0 && expanded.Contains(Key(n.Finding))) SetExpanded(n, true);
                UpdateMarks(n);
            }
            list.EndUpdate();
            list.MakeGroupsCollapsible();
            if (scrolled > 0)
                BeginInvoke((Action)(() =>
                {
                    if (!list.IsDisposed) Native.SendMessage(list.Handle, 0x1014 /* LVM_SCROLL */, IntPtr.Zero, new IntPtr(scrolled - GetScrollPos(list.Handle, 1)));
                }));
            ShowDetails();
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern int GetScrollPos(IntPtr window, int bar);

        // ---- Findings made of parts: expanding them and choosing which parts to act on ----

        void SetExpanded(Node n, bool expand)
        {
            if (n.Expanded == expand) return;
            n.Expanded = expand;
            n.Item.ImageIndex = expand ? TreeListView.Expanded : TreeListView.Collapsed;
            if (expand) expanded.Add(Key(n.Finding)); else expanded.Remove(Key(n.Finding));
            list.BeginUpdate();
            foreach (var child in n.Children) list.Items.Remove(child);
            n.Children.Clear();
            if (expand)
                for (int i = 0; i < n.Parts; i++)
                {
                    bool can = n.Action.PartCanAct(i);
                    var item = new ListViewItem(n.Action.PartName(i), n.Item.Group)
                    {
                        Tag = new Part { Node = n, Index = i }, IndentCount = 1, ImageIndex = TreeListView.NoArrow, UseItemStyleForSubItems = false,
                    };
                    item.SubItems.Add("");
                    item.SubItems.Add(n.Action.PartInfo(i)).ForeColor = Theme.Subtle;
                    if (!can && n.Action.IsFix) item.ForeColor = Theme.Subtle;   // in a list that is only there to be read, no row is the lesser one
                    list.Items.Add(item);
                    n.Children.Add(item);
                }
            list.Sort();
            if (n.Children.Count > 0)
            {
                n.Children[Math.Min(n.Children.Count, 8) - 1].EnsureVisible();   // bring the first parts into view...
                n.Item.EnsureVisible();                                          // ...without losing the finding itself
            }
            UpdateMarks(n);
            list.EndUpdate();
            UpdateAction();
        }

        /// <summary>Shows each checkbox as it should be: none for rows with nothing to choose, mixed for a partly selected finding.</summary>
        void UpdateMarks(Node n)
        {
            if (!isAdmin)
            {
                list.HideCheckBox(n.Item);
                foreach (var child in n.Children) list.HideCheckBox(child);
                return;
            }
            if (n.Parts == 0 || n.Actionable == 0) list.HideCheckBox(n.Item);
            else
            {
                int picked = n.PickedParts.Count;
                n.Item.Checked = picked > 0;
                list.SetMark(n.Item, picked == 0 ? TreeListView.Unchecked : picked == n.Actionable ? TreeListView.Checked : TreeListView.Mixed);
            }
            foreach (var child in n.Children)
            {
                var part = (Part)child.Tag;
                if (n.Pickable(part.Index)) child.Checked = n.Picked[part.Index];
                else list.HideCheckBox(child);
            }
        }

        /// <summary>A click or Space on a checkbox: a part flips; a finding selects all its parts, or none if all were selected.</summary>
        void ToggleCheck(ListViewItem item)
        {
            if (busy || !isAdmin) return;
            var part = item.Tag as Part;
            var n = part != null ? part.Node : item.Tag as Node;
            if (n == null || n.Actionable == 0) return;
            if (part != null)
            {
                if (!n.Action.PartCanAct(part.Index)) return;
                n.Picked[part.Index] = !n.Picked[part.Index];
            }
            else
            {
                bool all = n.PickedParts.Count == n.Actionable;
                for (int i = 0; i < n.Parts; i++) n.Picked[i] = !all && n.Action.PartCanAct(i);
            }
            UpdateMarks(n);
            UpdateAction();
        }

        /// <summary>
        /// What to look up for the selected row: the part's own name (a driver's .inf, a startup item) or the finding's
        /// subject (a task, a driver, a program). Findings about the PC as a whole have nothing to search for.
        /// </summary>
        string SearchTerm()
        {
            if (list.SelectedItems.Count == 0) return null;
            var part = list.SelectedItems[0].Tag as Part;
            if (part != null) return part.Node.Action.IsFix && !part.Node.Action.OnePart ? part.Node.Action.PartName(part.Index) : null;   // a folder in a list to read is nothing to look up
            var f = ((Node)list.SelectedItems[0].Tag).Finding;
            if (f.Subject == null || f.Area == "basics") return null;
            // A task's name is the last part of its path; a COM class id means nothing to a search engine.
            string term = f.Id == "task_missing" ? f.Subject.Substring(f.Subject.LastIndexOf('\\') + 1) : f.Subject;
            return term.StartsWith("{") ? null : term;
        }

        /// <summary>The findings whose ticked parts go together with this one's: those offering the same kind of action.</summary>
        IEnumerable<Node> Peers(Node n)
        {
            return nodes.Where(p => p.Action != null && p.Action.PartCount > 0 && p.Action.Kind == n.Action.Kind);
        }

        Node SelectedNode()
        {
            if (list.SelectedItems.Count == 0) return null;
            var part = list.SelectedItems[0].Tag as Part;
            return part != null ? part.Node : list.SelectedItems[0].Tag as Node;
        }

        /// <summary>The action button follows the selected finding; for one made of parts it says how many are selected.</summary>
        void UpdateAction()
        {
            var n = SelectedNode();
            int one;
            var action = SelectedAction(out one);
            act.Visible = action != null && (action.PartCount == 0 || n.Actionable > 0 || !action.IsFix || one >= 0);
            if (action == null) return;
            bool locked = action.IsFix && !isAdmin;   // shortcuts to Windows tools need no rights
            act.Enabled = !busy && !locked;
            act.Text = L.T("health.action." + action.Label).TrimEnd('…')
                     + (locked ? "  ·  " + L.T("common.requires_admin") : action.PartCount > 0 && action.IsFix && one < 0 ? "…  (" + Peers(n).Sum(p => p.PickedParts.Count) + ")" : action.IsFix ? "…" : "");
        }

        /// <summary>
        /// What the button does for the selected row. Where the finding's action takes one part at a time, that is
        /// the selected part if it can be acted on (its index comes back in <paramref name="part"/>), and otherwise
        /// the finding's fallback: the Windows tool.
        /// </summary>
        HealthAction SelectedAction(out int part)
        {
            part = -1;
            var n = SelectedNode();
            if (n == null || n.Action == null || !n.Action.OnePart) return n == null ? null : n.Action;
            var selected = list.SelectedItems[0].Tag as Part;
            if (selected == null || !n.Action.PartCanAct(selected.Index)) return n.Action.Fallback;
            part = selected.Index;
            return n.Action;
        }

        static string Key(HealthFinding f) { return f.Id + "|" + f.Subject; }

        void ShowDetails()
        {
            details.Clear();
            UpdateAction();
            string term = SearchTerm();
            webSearch.Visible = term != null;
            if (term != null) webSearch.Text = L.T("leftovers.search_web", term);
            if (SelectedNode() == null)
            {
                details.Text = L.T(nodes.Count == 0 && !busy && scanStarted ? "health.details.nothing" : "health.details.hint");
                return;
            }
            var f = SelectedNode().Finding;
            RichText.Title(details, L.T("health." + f.Id + ".name") + (f.Subject != null ? ": " + f.Subject : ""));
            Color? statusColor = f.Status == HealthStatus.Ok ? (Color?)Theme.Subtle : Theme.Warning;
            RichText.Append(details, L.T("health.status." + f.Status.ToString().ToLowerInvariant()) + "\n\n", null, statusColor);
            RichText.Section(details, L.T("health.details.what"), L.T("health." + f.Id + ".about"), null);
            RichText.Section(details, L.T("health.details.found"), f.Found, f.Status == HealthStatus.Ok ? (Color?)null : Theme.Warning);
            RichText.Section(details, L.T("health.details.next"), f.Advice ?? L.T(f.Status == HealthStatus.Ok ? "health.next.ok" : "health." + f.Id + ".next"), null);
            if (f.Details.Count > 0) RichText.Section(details, L.T("health.details.more"), string.Join("\n", f.Details), Theme.Subtle);
            details.SelectionStart = 0;
            details.ScrollToCaret();
        }

        // ---- Acting on the selected finding ----

        async Task ActAsync()
        {
            var n = SelectedNode();
            int one;
            var action = SelectedAction(out one);
            if (busy || n == null || action == null || (action.IsFix && !isAdmin)) return;
            var f = n.Finding;
            string name = L.T("health." + f.Id + ".name") + (f.Subject != null ? ": " + f.Subject : "");

            if (action.Kind == HealthActionKind.ShowProgram)
            {
                if (ShowProgram != null) ShowProgram(action.Target);
                return;
            }
            if (action.Kind == HealthActionKind.Open)
            {
                var start = new System.Diagnostics.ProcessStartInfo(action.Target, action.Arguments) { UseShellExecute = true };
                if (action.Elevated && !isAdmin) start.Verb = "runas";   // Windows asks; started from here as it is, the tool would open read-only
                try { using (System.Diagnostics.Process.Start(start)) { } }
                catch (System.ComponentModel.Win32Exception) { }   // not there, or the question was answered with No
                return;
            }
            // Ticks count wherever they are: every finding of this kind with something ticked is acted on together.
            var work = new List<KeyValuePair<HealthAction, List<int>>>();
            string subject = f.Subject ?? "";
            if (one >= 0)
            {
                work.Add(new KeyValuePair<HealthAction, List<int>>(action, new List<int> { one }));
                subject = action.Parts[one].Confirm ?? action.PartName(one);
            }
            else if (action.PartCount > 0)
            {
                foreach (var peer in Peers(n))
                    if (peer.PickedParts.Count > 0) work.Add(new KeyValuePair<HealthAction, List<int>>(peer.Action, peer.PickedParts));
                if (work.Count == 0)
                {
                    SetExpanded(n, true);   // show what there is to choose from
                    status.Text = L.T("health.fix.pick_first");
                    return;
                }
                var names = work.SelectMany(w => w.Value.Select(i => w.Key.PartName(i))).ToList();
                subject = string.Join("\n", names.Take(15).Select(x => "•  " + x)) + (names.Count > 15 ? "\n…" : "");
                if (work.Count > 1 || work[0].Key != action) name = L.T("health." + f.Id + ".name");
            }
            else work.Add(new KeyValuePair<HealthAction, List<int>>(action, null));
            string question = L.T("health.fix.confirm." + action.Label, subject, HealthFixer.BackupFolder);
            if (action.Irreversible ? !Ui.ConfirmWithWarning(this, name, question, L.T("health.fix.irreversible"))
                : MessageBox.Show(this, question, name, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

            var result = new FixResult();
            try
            {
                await Task.Run(() =>
                {
                    foreach (var w in work)
                    {
                        FixResult r;
                        try { r = HealthFixer.Apply(w.Key, w.Value); }
                        catch (UnauthorizedAccessException) { result.NeedAdmin += w.Value == null ? 1 : w.Value.Count; continue; }
                        result.Done += r.Done;
                        result.NeedAdmin += r.NeedAdmin;
                        result.Freed += r.Freed;
                        result.RestartNeeded |= r.RestartNeeded;
                        result.Backup = r.Backup ?? result.Backup;
                    }
                    if (result.Done == 0 && result.NeedAdmin > 0) throw new UnauthorizedAccessException();
                });
            }
            catch (Exception ex)
            {
                bool needsAdmin = ex is UnauthorizedAccessException || ex is System.Security.SecurityException;
                MessageBox.Show(this, needsAdmin ? L.T("health.fix.need_admin") : L.T("health.fix.failed", ex.Message), name,
                                MessageBoxButtons.OK, needsAdmin ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                return;
            }
            if (IsDisposed) return;
            await ScanAsync();
            if (IsDisposed) return;
            string done = L.T(action.Kind == HealthActionKind.DisableStartup ? "health.fix.disabled" : action.Kind == HealthActionKind.ManualService ? "health.fix.manual" : "health.fix.done", result.Done);
            if (result.Freed > 0) done += " " + L.T("health.fix.freed", Bytes.Format(result.Freed));
            if (result.RestartNeeded) done += " " + L.T("health.fix.restart");
            if (result.Backup != null) done += " " + L.T("health.fix.backup", result.Backup);
            if (result.NeedAdmin > 0) done += " " + L.T("health.fix.some_need_admin", result.NeedAdmin);
            status.Text = done;
        }
    }
}
