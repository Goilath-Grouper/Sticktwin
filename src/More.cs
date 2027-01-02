// Pages for recovering files and removing programs, the grouped sidebar, and the AI's explanation of a failure.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace StickTwin
{
    public partial class MainForm
    {
        // ---------------------------------------------------------------- sidebar: one group open at a time
        string section, openSection = "USB"; readonly List<Button> heads = new List<Button>();
        void BuildNav(Panel side)
        {
            foreach (var g in pages.Select(p => p.Section).Distinct())
            {
                string name = g; var b = new GroupBtn { Text = name, Tag = "nav", AccessibleName = name, FlatStyle = FlatStyle.Flat, Font = new Font(Font, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(18, 0, 0, 0), Size = new Size(172, 32), UseMnemonic = false };
                b.FlatAppearance.BorderSize = 0; b.Click += (s, e) => { openSection = openSection == name ? null : name; PlaceNav(); }; heads.Add(b); side.Controls.Add(b);
            }
            foreach (var x in pages)
            {
                var p = x; var b = new Btn { Text = p.Name, Tag = "nav", FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(16, 0, 0, 0), Size = new Size(172, 32) };
                b.FlatAppearance.BorderSize = 0; b.Click += (s, e) => ShowPage(p); nav.Add(b); side.Controls.Add(b); Controls.Add(p.Body);
            }
        }
        void PlaceNav()
        {
            float k = ClientSize.Width / 812f; float y = 54; int x = (int)(8 * k); Action<Button, bool, float> put = (b, on, h) => { b.TabStop = on; b.Location = new Point(on ? x : -5000, (int)(y * k)); if (on) y += h; };
            foreach (var h in heads)
            {
                bool mine = h.AccessibleName == openSection; ((GroupBtn)h).Open = mine; put(h, squeeze == null, 34);
                for (int i = 0; i < pages.Count; i++) if (pages[i].Section == h.AccessibleName) put(nav[i], squeeze != null ? pages[i].Name == "Compress" : mine, 33); if (mine) y += 4;
            }
        }

        // ---------------------------------------------------------------- recover deleted files
        Picker lostDrive; Label lostFile; string lostImage; RadioButton lostUsb;
        void BuildRecover()
        {
            var p = NewPage("Recover files", "Recover deleted files", "Finds deleted photos, videos and documents on a USB or in a backup. It only reads, so nothing on the USB changes.", "Search");
            Head(p, "Where to look"); lostUsb = Radio(p, "This USB", true); lostDrive = Pick(p); var fromFile = Radio(p, "A backup file"); lostFile = FileRow(p, "Choose file", () => { var f = OpenImage(); if (f != null) { lostImage = f; fromFile.Checked = true; Sync(); } });
            lostUsb.CheckedChanged += (s, e) => Sync(); p.Y += 4; Head(p, "How to look"); var deep = Check(p, "Also search the empty space (finds more, but can take an hour on a big USB)", true); External(p); p.Y += 8;
            Add(p, new Label { Tag = "soft", Text = "Don't save anything to the USB until you have your files back, because new files can land on top of deleted ones. Files found in the empty space have lost their names.\n\nA backup made with “Leave out empty space” has no deleted files in it. Neither does a USB after a full format or a health test that erases." }, 110);
            p.Missing = () => lostUsb.Checked ? lostDrive.Drive == null ? "Plug in the USB to search." : null : lostImage == null ? "Choose the backup to search." : null;
            p.Prepare = () =>
            {
                var d = lostUsb.Checked ? lostDrive.Drive : null; string f = lostImage, pw = null, temp = null; bool all = deep.Checked; var kind = ImageKind.Raw;
                if (d == null) { if (!File.Exists(f)) { Tell("That file isn't there any more."); return null; } kind = ImageFile.KindOf(f); if (kind == ImageKind.Locked && (pw = Ask.Password(this, false)) == null) return null; }
                return (pr, c) =>
                {
                    try
                    {
                        if (kind != ImageKind.Raw) { temp = Path.Combine(Path.GetTempPath(), "sticktwin-open-" + Guid.NewGuid().ToString("N") + ".img"); ImageFile.Measure(f, pw, pr, c, temp); }
                        bool busy; using (ISource s = d != null ? drives.OpenSource(d, out busy) : new RawImageSource(temp ?? f))
                        {
                            var raw = s as RawDisk; if (raw != null) raw.MaxBad = 200000; var got = new List<Lost>(); bool early = false;
                            try { Recovery.Scan(s, all, got, pr, c); } catch (OperationCanceledException) { if (got.Count == 0) throw; early = true; }
                            if (got.Count == 0) return new Outcome { Head = "No deleted files were found", More = all ? "They may have been written over, or the USB was wiped." : "Tick the search of the empty space to look deeper." };
                            Log.Info("Found " + got.Count + " deleted files" + (early ? " before it was stopped" : "")); int saved = 0;
                            Func<string, bool> ok = to => d == null || !OnSameDrive(Path.Combine(to, "x"), new[] { d });
                            Invoke((Action)(() => { using (var w = new RecoverForm(got, new DiskReader(s), ok, early)) { w.ShowDialog(this); saved = w.Saved; } }));
                            return saved == 0 ? new Outcome { Head = "Found " + got.Count + " deleted files, none saved", Quiet = true } : new Outcome { Head = "Recovered " + saved + (saved == 1 ? " file" : " files"), More = "Check that they open before you use the USB again." };
                        }
                    }
                    finally { if (temp != null) try { File.Delete(temp); } catch (IOException) { } }
                };
            };
        }

        // ---------------------------------------------------------------- uninstall
        ListView apps; TextBox appFind; List<InstalledApp> installed = new List<InstalledApp>(); bool loadingApps;
        void BuildUninstall()
        {
            var p = NewPage("Uninstall", "Uninstall programs", "Removes programs from this PC, including stubborn ones such as Microsoft Edge.", "Uninstall"); p.Y = 80;
            int y = p.Y; appFind = Add(p, new TextBox { AccessibleName = "Search programs" }, 28, 8, L, 450); SmallButton(p, "Refresh", 468, y - 2, 120, LoadApps); appFind.TextChanged += (s, e) => ShowApps();
            apps = Add(p, new ListView { View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false, BorderStyle = BorderStyle.FixedSingle, ShowItemToolTips = true, AccessibleName = "Programs" }, 288, 8); apps.Columns.Add("Program", 290); apps.Columns.Add("Version", 110); apps.Columns.Add("Made by", 160); apps.SelectedIndexChanged += (s, e) => Sync();
            var normal = Radio(p, "Uninstall: runs the program's own uninstaller", true); var force = Radio(p, "Force remove: also deletes what it leaves behind, for programs that won't go"); force.CheckedChanged += (s, e) => Sync();
            p.Missing = () => { p.Action = force.Checked ? "Force remove" : "Uninstall"; return loadingApps ? "Listing your programs…" : apps.SelectedItems.Count == 0 ? "Pick a program." : null; };
            p.Prepare = () =>
            {
                var a = (InstalledApp)apps.SelectedItems[0].Tag; Log.Info("Chosen program: " + a.Name + " " + a.Version + "\n  key " + a.RegPath + "\n  folder " + a.Location + "\n  uninstaller " + a.Uninstall);
                if (a.IsEdge) { if (!Yes("Remove Microsoft Edge?\n\nLinks that open in Edge will need another browser, so have one installed first. StickTwin allows the removal in a Windows settings file, runs Edge's own uninstaller, then puts the file back.", "Remove Microsoft Edge?")) return null; return (pr, c) => Uninstaller.Force(a, new RemovePlan(), pr, c); }
                if (!force.Checked) { if (a.Shielded && !Yes(a.Name + " is used by other programs and by Windows. Uninstall it anyway?", "Uninstall it?")) return null; return (pr, c) => Uninstaller.Normal(a, pr, c); }
                var all = installed.ToList();
                return (pr, c) =>
                {
                    pr.Report(new Progress { Phase = "Looking at what would be removed" }); var q = Uninstaller.Plan(a, all); if (q.Blocked != null) throw new CloneException(q.Blocked); bool go = false;
                    string t = "Force remove " + a.Name + "?\n\n1. Its registry entry is saved as a backup.\n2. Its own uninstaller gets one try.\n" + (q.Folder != null ? "3. This folder is deleted for good:\n     " + q.Folder + "\n     " + q.Files.ToString("N0") + " files, " + StickTwin.Text.Size(q.Size) + " (" + q.How + ")\n" : "3. No folder is deleted, because StickTwin couldn't find one that's safely its own.\n") + "4. " + (q.Shortcuts.Count == 0 ? "" : q.Shortcuts.Count + (q.Shortcuts.Count == 1 ? " shortcut is removed, and it" : " shortcuts are removed, and it") + "'s taken off the list.");
                    if (q.Shortcuts.Count == 0) t += "It's taken off the list."; if (q.Others.Count > 0) t += "\n\nWatch out: these are in the same folder and would be deleted too:\n" + string.Join("\n", q.Others.Take(8).ToArray());
                    t += "\n\nFiles you saved inside that folder are deleted too."; if (q.Folder == null) t = t.Substring(0, t.LastIndexOf("\n\n")); Invoke((Action)(() => go = Yes(t, "Force remove this program?"))); if (!go) return new Outcome { Head = "Nothing was removed", Quiet = true }; return Uninstaller.Force(a, q, pr, c);
                };
            };
        }
        async void LoadApps()
        {
            if (loadingApps || test && installed.Count > 0) return; loadingApps = true; Sync(); List<InstalledApp> l = null; try { l = await Task.Run(() => Uninstaller.List()); } catch (Exception e) { Log.Error("Couldn't list programs", e); } loadingApps = false; if (IsDisposed) return; installed = l ?? installed; ShowApps();
        }
        void ShowApps()
        {
            string was = apps.SelectedItems.Count > 0 ? ((InstalledApp)apps.SelectedItems[0].Tag).RegPath : null, f = appFind.Text.Trim(); apps.BeginUpdate(); apps.Items.Clear();
            foreach (var a in installed.Where(a => f == "" || a.Name.IndexOf(f, StringComparison.CurrentCultureIgnoreCase) >= 0 || a.Publisher.IndexOf(f, StringComparison.CurrentCultureIgnoreCase) >= 0)) { var i = new ListViewItem(new[] { a.Name, a.Version, a.Publisher }) { Tag = a, ToolTipText = a.Location }; apps.Items.Add(i); if (a.RegPath == was) i.Selected = true; }
            apps.EndUpdate(); Sync();
        }

        // ---------------------------------------------------------------- "what went wrong?"
        Button explain; string lastJob, lastProblem; DateTime lastBegan;
        async void Explain()
        {
            string server = settings.AiServer ?? LocalAi.Default, job = lastJob, problem = lastProblem; Log.Click("Asked the AI what went wrong");
            string log = Log.On ? Log.Clean(Log.Bundle("", 9000, 1)) : "(the log is off)"; if (log.Length > 7000) log = log.Substring(log.Length - 7000);
            using (var w = new TextForm("What went wrong?", "Asking the AI on your PC… The first answer can take a minute."))
            {
                var t = Task.Run(() => LocalAi.Explain(server, job, problem, log)); var show = w.ShowOver(this);
                try { string a = await t; Log.Info("AI explained:\n" + a); w.Put(a + "\n\n(Written by the AI on your PC, which can be wrong.)"); } catch (Exception e) { Log.Error("Asking the AI", e); w.Put(e.Message); }
                await show;
            }
        }
    }

    /// <summary>A sidebar heading with an arrow that shows whether its pages are open.</summary>
    class GroupBtn : Btn
    {
        bool open; public bool Open { get { return open; } set { open = value; AccessibleDescription = value ? "Open" : "Closed"; Invalidate(); } }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e); float u = Height / 32f, x = 11 * u, y = Height / 2f; e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var p = open ? new[] { new PointF(x - 4 * u, y - 2 * u), new PointF(x + 4 * u, y - 2 * u), new PointF(x, y + 3 * u) } : new[] { new PointF(x - 2 * u, y - 4 * u), new PointF(x + 3 * u, y), new PointF(x - 2 * u, y + 4 * u) }; using (var b = new SolidBrush(ForeColor)) e.Graphics.FillPolygon(b, p);
        }
    }

    /// <summary>A small window with text to read and copy.</summary>
    class TextForm : Form
    {
        readonly TextBox box = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, Location = new Point(18, 16), Size = new Size(484, 250), TabStop = false }; readonly Button copy, close; readonly TaskCompletionSource<bool> done = new TaskCompletionSource<bool>();
        public TextForm(string title, string text)
        {
            Text = title; Font = new Font("Segoe UI", 10.5f); AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi; ClientSize = new Size(520, 330); FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = ShowInTaskbar = false; StartPosition = FormStartPosition.CenterParent;
            copy = new Btn { Text = "Copy", Location = new Point(310, 282), Size = new Size(90, 32), Enabled = false }; close = new Btn { Text = "Close", Location = new Point(412, 282), Size = new Size(90, 32) };
            copy.Click += (s, e) => { try { Clipboard.SetText(box.Text); } catch (Exception) { } }; close.Click += (s, e) => Close(); CancelButton = close; Controls.AddRange(new Control[] { box, copy, close }); Theme.Apply(this); box.BackColor = Theme.Back; Theme.TitleBar(this); box.Text = text; FormClosed += (s, e) => done.TrySetResult(true);
        }
        public void Put(string t) { if (IsDisposed || !Visible) return; box.Text = t.Replace("\r", "").Replace("\n", "\r\n"); copy.Enabled = true; }
        public Task ShowOver(Form f) { f.BeginInvoke((Action)(() => ShowDialog(f))); return done.Task; }
    }

    /// <summary>Lists what was found and saves the ticked files somewhere else.</summary>
    class RecoverForm : Form
    {
        const int Most = 5000;
        readonly ListView list = new ListView { View = View.Details, FullRowSelect = true, CheckBoxes = true, Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, ShowItemToolTips = true }; readonly ComboBox kind = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, FlatStyle = FlatStyle.Flat }; readonly TextBox find = new TextBox { Dock = DockStyle.Fill, AccessibleName = "Search by name" };
        readonly Button all, save; readonly Label note = new Label { Dock = DockStyle.Bottom, Height = 30, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 0, 0, 0), AutoEllipsis = true }; readonly List<Lost> found; readonly DiskReader r; readonly Func<string, bool> mayUse; bool busy, filling; CancellationTokenSource stop; List<Lost> shown = new List<Lost>(); readonly System.Windows.Forms.Timer wait = new System.Windows.Forms.Timer { Interval = 350 };
        public int Saved;

        public RecoverForm(List<Lost> found, DiskReader r, Func<string, bool> mayUse, bool early)
        {
            this.found = found; this.r = r; this.mayUse = mayUse; Text = "Deleted files found" + (early ? " (stopped early)" : ""); Font = new Font("Segoe UI", 9.75f); AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi; ClientSize = new Size(780, 520); StartPosition = FormStartPosition.CenterParent; ShowInTaskbar = MinimizeBox = false;
            all = new Btn { Text = "Tick all", Dock = DockStyle.Fill }; save = new Btn { Text = "Save ticked files…", Dock = DockStyle.Fill }; var t = new TableLayoutPanel { Dock = DockStyle.Top, Height = 44, ColumnCount = 4, Padding = new Padding(6, 5, 6, 5) };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190)); t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110)); t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170)); t.Controls.Add(kind, 0, 0); t.Controls.Add(find, 1, 0); t.Controls.Add(all, 2, 0); t.Controls.Add(save, 3, 0);
            list.Columns.Add("Name", 250); list.Columns.Add("Chances", 110); list.Columns.Add("Size", 80, HorizontalAlignment.Right); list.Columns.Add("Changed", 120); list.Columns.Add("Was in", 190); Controls.Add(list); Controls.Add(t); Controls.Add(note);
            string[] k = { "Photos", "Videos", "Documents", "Music", "Other files" }; kind.Items.Add("Everything (" + found.Count + ")"); for (int i = 0; i < 5; i++) { int n = i; kind.Items.Add(k[i] + " (" + found.Count(x => x.Kind == n) + ")"); }
            kind.SelectedIndexChanged += (s, e) => Fill(); wait.Tick += (s, e) => { wait.Stop(); Fill(); }; find.TextChanged += (s, e) => { wait.Stop(); wait.Start(); };
            list.ItemChecked += (s, e) => { if (filling) return; ((Lost)e.Item.Tag).Tick = e.Item.Checked; Count(); }; all.Click += (s, e) => { bool on = !shown.All(x => x.Tick); foreach (var x in shown) x.Tick = on; Fill(); };
            save.Click += (s, e) => { if (busy) stop.Cancel(); else SaveFiles(); }; FormClosing += (s, e) => { if (busy) { stop.Cancel(); e.Cancel = true; } }; Theme.Apply(this); Theme.TitleBar(this);
            Load += (s, e) => { float z = ClientSize.Width / 780f; foreach (ColumnHeader c in list.Columns) c.Width = (int)(c.Width * z); kind.SelectedIndex = 0; };
        }
        static readonly string[] chance = { "Good", "Maybe", "Poor" };
        void Fill()
        {
            string f = find.Text.Trim(); int k = kind.SelectedIndex - 1; shown = found.Where(x => (k < 0 || x.Kind == k) && (f == "" || x.Name.IndexOf(f, StringComparison.CurrentCultureIgnoreCase) >= 0)).OrderBy(x => x.State).ThenBy(x => x.Folder, StringComparer.CurrentCultureIgnoreCase).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList(); filling = true; list.BeginUpdate(); list.Items.Clear();
            list.Items.AddRange(shown.Take(Most).Select(x => new ListViewItem(new[] { x.Name, chance[(int)x.State], StickTwin.Text.Size(x.Size), x.Modified.HasValue ? x.Modified.Value.ToString("g") : "", x.Folder == "" ? "\\" : x.Folder }) { Tag = x, Checked = x.Tick, ForeColor = x.State == Health.Poor ? Theme.Soft : Theme.Ink }).ToArray()); list.EndUpdate(); filling = false; Count();
        }
        void Count()
        {
            var t = found.Where(x => x.Tick).ToList(); note.Text = (t.Count == 0 ? "Tick the files you want back." : t.Count + " ticked, " + StickTwin.Text.Size(t.Sum(x => x.Size)) + ".") + (shown.Count > Most ? " Showing the first " + Most + " of " + shown.Count + ". Search or pick a kind to see the rest." : "") + " “Poor” means something else was written over it."; save.Enabled = busy || t.Count > 0; all.Enabled = !busy && shown.Count > 0; all.Text = shown.Count > 0 && shown.All(x => x.Tick) ? "Untick all" : "Tick all";
        }
        async void SaveFiles()
        {
            string to; using (var d = new FolderBrowserDialog { Description = "Where should the files go? Pick a different drive." }) { if (d.ShowDialog(this) != DialogResult.OK) return; to = d.SelectedPath; } if (!mayUse(to)) return;
            var items = found.Where(x => x.Tick).ToList(); stop = new CancellationTokenSource(); var token = stop.Token; busy = true; save.Text = "Stop"; list.Enabled = kind.Enabled = find.Enabled = all.Enabled = false; var p = new Progress<string>(s => { if (busy) note.Text = s; }); var bad = new List<string>(); int n = 0; string msg;
            try { await Task.Run(() => n = Recovery.SaveAll(items, r, to, bad, p, token)); Saved += n; msg = n + (n == 1 ? " file saved." : " files saved."); if (items.Any(x => x.State != Health.Good)) msg += " Some of them may not open."; }
            catch (OperationCanceledException) { Saved++; msg = "Stopped. Files saved so far were kept."; } catch (Exception e) { Log.Error("Saving recovered files", e); msg = e is CloneException ? e.Message : "Couldn't save the files: " + e.Message; }
            busy = false; save.Text = "Save ticked files…"; list.Enabled = kind.Enabled = find.Enabled = true; Count(); if (bad.Count > 0) msg += "\n\n" + bad.Count + " couldn't be saved:\n" + string.Join("\n", bad.Take(8).ToArray()); MessageBox.Show(this, msg, "StickTwin");
        }
    }
}
