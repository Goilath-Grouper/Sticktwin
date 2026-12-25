using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace StickTwin
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool fresh;
            using (var one = new Mutex(true, "StickTwin.SingleInstance", out fresh))
            {
                if (!fresh && Array.IndexOf(args, "--updated") >= 0)
                {
                    // Started by the version being replaced: give it a moment to close.
                    try { fresh = one.WaitOne(15000); } catch (AbandonedMutexException) { fresh = true; }
                }
                if (!fresh) { MessageBox.Show("StickTwin is already open.", "StickTwin"); return; }
                Updater.CleanUp(Application.ExecutablePath);
                Install.SyncVersion(Application.ExecutablePath);
                Application.Run(new MainForm(new WindowsDrives()));
            }
        }
    }

    public enum Mode { Clone, Save, Write }

    /// <summary>The copy job itself, kept apart from the window.</summary>
    public static class Job
    {
        public static CloneResult Run(IDriveProvider p, Mode mode, UsbDrive from, UsbDrive to, string file, bool compress,
            CloneOptions opt, IProgress<Progress> progress, CancellationToken cancel, out bool sourceInUse)
        {
            sourceInUse = false;
            if (mode == Mode.Save)
            {
                CheckRoom(file, from.Size, compress, opt.SkipEmptyEnd);
                using (var src = p.OpenSource(from, out sourceInUse))
                using (var dst = new ImageTarget(file, compress))
                {
                    var r = Cloner.Run(src, Cloner.ReadHead(src), dst, opt, progress, cancel);
                    dst.Keep();
                    return r;
                }
            }
            if (mode == Mode.Clone)
            {
                using (var src = p.OpenSource(from, out sourceInUse))
                {
                    if (from.SectorSize != to.SectorSize)
                        throw new CloneException("These two drives use different sector sizes, so a direct clone wouldn't work. Nothing was erased.");
                    var head = Cloner.ReadHead(src);
                    using (var dst = p.OpenTarget(to)) return Cloner.Run(src, head, dst, opt, progress, cancel);
                }
            }
            bool gz = Streams.IsGz(file);
            long len = gz ? Streams.MeasureGz(file, progress, cancel) : new FileInfo(file).Length;
            Func<ISource> open = () => gz ? (ISource)new GzImageSource(file, len, to.SectorSize) : new RawImageSource(file, to.SectorSize);
            byte[] h;
            using (var s = open()) h = Cloner.ReadHead(s);
            using (var src = open())
            using (var dst = p.OpenTarget(to)) return Cloner.Run(src, h, dst, opt, progress, cancel);
        }

        static void CheckRoom(string file, long size, bool compress, bool trim)
        {
            string root = Path.GetPathRoot(Path.GetFullPath(file));
            if (root.StartsWith(@"\\") || compress || trim) return;   // final size isn't known up front
            DriveInfo d;
            try { d = new DriveInfo(root); if (!d.IsReady) return; } catch (ArgumentException) { return; }
            if (d.DriveFormat == "FAT32" && size > 4294967295L)
                throw new CloneException("The drive you're saving to is formatted as FAT32, which can't hold files over 4 GB. Pick another drive.");
            if (d.AvailableFreeSpace < size)
                throw new CloneException("Not enough room for the image. It needs " + Text.Size(size) + " and " + root + " has " + Text.Size(d.AvailableFreeSpace) + " free. Try the smaller-file option or another drive.");
        }
    }

    static class Theme
    {
        public static readonly Color Back = Color.FromArgb(243, 245, 247), Card = Color.White, Line = Color.FromArgb(214, 220, 226),
            Ink = Color.FromArgb(27, 36, 46), Soft = Color.FromArgb(91, 103, 116), Accent = Color.FromArgb(11, 107, 117),
            AccentDark = Color.FromArgb(8, 82, 90), Danger = Color.FromArgb(176, 42, 36), Good = Color.FromArgb(24, 112, 62);
    }

    class Bar : Control
    {
        double v;
        public Bar() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true); }
        public double Value { get { return v; } set { v = Math.Max(0, Math.Min(1, value)); Invalidate(); } }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Color.FromArgb(222, 228, 233));
            using (var b = new SolidBrush(Theme.Accent)) e.Graphics.FillRectangle(b, 0, 0, (int)(Width * v), Height);
        }
    }

    public class MainForm : Form
    {
        const int WM_DEVICECHANGE = 0x219;
        readonly IDriveProvider drives;
        readonly Button[] tabs = new Button[3];
        readonly Label fromTitle, toTitle, fromFile, toFile, status, detail, hint;
        readonly ComboBox fromDrive, toDrive;
        readonly Button fromBrowse, toBrowse, start, refresh;
        readonly CheckBox verify, skip, compress, external;
        readonly Bar bar;
        readonly System.Windows.Forms.Timer settle = new System.Windows.Forms.Timer { Interval = 900 };
        List<UsbDrive> found = new List<UsbDrive>();
        Mode mode = Mode.Clone;
        string imageIn, imageOut;
        readonly LinkLabel update;
        readonly Updater updater = new Updater();
        UpdateInfo available;
        bool updating;
        CancellationTokenSource running;
        bool closeWhenDone;

        public MainForm(IDriveProvider provider)
        {
            drives = provider;
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi;
            Text = "StickTwin – USB cloner"; Font = new Font("Segoe UI", 9.75f); BackColor = Theme.Back; ForeColor = Theme.Ink;
            ClientSize = new Size(620, 590); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { }

            string[] names = { "Clone USB to USB", "Save USB to a file", "Write file to USB" };
            for (int i = 0; i < 3; i++)
            {
                var m = (Mode)i;
                tabs[i] = Flat(names[i], 20 + i * 195, 18, 190, 42);
                tabs[i].Click += (s, e) => SetMode(m);
            }

            var a = Card(76, 100); fromTitle = Title(a, "Copy from");
            fromDrive = Combo(a); fromFile = FileLabel(a); fromBrowse = Browse(a); fromBrowse.Click += (s, e) => PickInput();
            var b = Card(188, 100); toTitle = Title(b, "Copy to");
            toDrive = Combo(b); toFile = FileLabel(b); toBrowse = Browse(b); toBrowse.Click += (s, e) => PickOutput();

            external = Check("Also show external hard drives and SSDs", 20, 300, 340); external.CheckedChanged += (s, e) => Fill();
            refresh = Flat("Refresh list", 480, 296, 120, 32); refresh.Click += (s, e) => Reload();
            verify = Check("Check the copy when it's done (takes longer, recommended)", 20, 328, 560); verify.Checked = true;
            skip = Check("Skip empty space after the last partition (faster)", 20, 356, 560);
            compress = Check("Make the file smaller (.img.gz)", 20, 384, 560);
            compress.CheckedChanged += (s, e) => { if (imageOut != null) { imageOut = FixExtension(imageOut); Sync(); } };

            start = Flat("Start", 440, 420, 160, 46); start.Font = new Font(Font.FontFamily, 11f, FontStyle.Bold);
            start.Click += (s, e) => { if (running != null) AskCancel(); else Begin(); };
            hint = new Label { Location = new Point(20, 422), Size = new Size(405, 44), ForeColor = Theme.Soft, TextAlign = ContentAlignment.MiddleLeft };
            bar = new Bar { Location = new Point(20, 480), Size = new Size(580, 10) };
            status = new Label { Location = new Point(18, 496), Size = new Size(584, 22), Font = new Font(Font, FontStyle.Bold), AutoEllipsis = true };
            detail = new Label { Location = new Point(18, 518), Size = new Size(584, 38), ForeColor = Theme.Soft };
            update = new LinkLabel { Location = new Point(18, 560), Size = new Size(584, 22), LinkColor = Theme.Accent, ActiveLinkColor = Theme.AccentDark, LinkBehavior = LinkBehavior.HoverUnderline };
            update.LinkClicked += (s, e) => { if (available != null) InstallUpdate(); else CheckForUpdate(true); };
            ShowUpdateLink();
            Controls.AddRange(new Control[] { update, hint, bar, status, detail });

            fromDrive.SelectedIndexChanged += (s, e) => Sync(); toDrive.SelectedIndexChanged += (s, e) => Sync();
            settle.Tick += (s, e) => { settle.Stop(); if (running == null) Reload(); };
            ResumeLayout(false); PerformAutoScale();
            SetMode(Mode.Clone);
            Load += (s, e) => { Reload(); CheckForUpdate(false); };
            FormClosing += OnClosingForm;
            AllowDrop = true;
            DragEnter += (s, e) => { if (running == null && e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            DragDrop += (s, e) => { var f = (string[])e.Data.GetData(DataFormats.FileDrop); if (f.Length > 0 && File.Exists(f[0])) UseInput(f[0]); };
        }

        // ---- building blocks
        Button Flat(string t, int x, int y, int w, int h)
        {
            var b = new Button { Text = t, Location = new Point(x, y), Size = new Size(w, h), FlatStyle = FlatStyle.Flat, BackColor = Theme.Card, ForeColor = Theme.Ink, UseVisualStyleBackColor = false };
            b.FlatAppearance.BorderColor = Theme.Line; Controls.Add(b); return b;
        }
        Panel Card(int y, int h)
        {
            var p = new Panel { Location = new Point(20, y), Size = new Size(580, h), BackColor = Theme.Card };
            p.Paint += (s, e) => { using (var pen = new Pen(Theme.Line)) e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1); };
            Controls.Add(p); return p;
        }
        Label Title(Panel p, string t)
        {
            var l = new Label { Text = t, Location = new Point(14, 12), Size = new Size(550, 24), Font = new Font(Font.FontFamily, 11f, FontStyle.Bold) };
            p.Controls.Add(l); return l;
        }
        ComboBox Combo(Panel p)
        {
            var c = new ComboBox { Location = new Point(16, 48), Size = new Size(548, 30), DropDownStyle = ComboBoxStyle.DropDownList };
            p.Controls.Add(c); return c;
        }
        Label FileLabel(Panel p)
        {
            var l = new Label { Location = new Point(14, 46), Size = new Size(430, 34), AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
            p.Controls.Add(l); return l;
        }
        Button Browse(Panel p) { var b = Flat("Choose file", 454, 46, 110, 34); Controls.Remove(b); p.Controls.Add(b); return b; }
        CheckBox Check(string t, int x, int y, int w)
        {
            var c = new CheckBox { Text = t, Location = new Point(x, y), Size = new Size(w, 26) }; Controls.Add(c); return c;
        }

        // ---- state
        public void SetMode(Mode m)
        {
            if (running != null || updating) return;
            mode = m;
            for (int i = 0; i < 3; i++)
            {
                bool on = i == (int)m;
                tabs[i].BackColor = on ? Theme.Accent : Theme.Card; tabs[i].ForeColor = on ? Color.White : Theme.Ink;
                tabs[i].FlatAppearance.BorderColor = on ? Theme.Accent : Theme.Line;
            }
            fromDrive.Visible = m != Mode.Write; fromFile.Visible = fromBrowse.Visible = m == Mode.Write;
            toDrive.Visible = m != Mode.Save; toFile.Visible = toBrowse.Visible = m == Mode.Save;
            fromTitle.Text = m == Mode.Write ? "Copy from this image file" : "Copy from this USB";
            toTitle.Text = m == Mode.Save ? "Save as" : "Copy to this USB (everything on it is erased)";
            toTitle.ForeColor = m == Mode.Save ? Theme.Ink : Theme.Danger;
            compress.Visible = m == Mode.Save;
            Fill(); Say("", "", Theme.Ink); bar.Value = 0;
        }

        void Reload()
        {
            try { found = drives.List(); }
            catch (Exception e) { found = new List<UsbDrive>(); Say("Couldn't list drives", e.Message, Theme.Danger); }
            Fill();
        }

        void Fill()
        {
            var shown = found.Where(d => d.Removable || external.Checked).ToList();
            foreach (var c in new[] { fromDrive, toDrive })
            {
                var was = c.SelectedItem as UsbDrive;
                c.BeginUpdate(); c.Items.Clear();
                foreach (var d in shown) c.Items.Add(d);
                int keep = was == null ? -1 : shown.FindIndex(d => d.SameAs(was));
                // Pre-pick only a source. The drive to erase is always the person's own choice.
                if (keep < 0 && c == fromDrive && shown.Count > 0) keep = 0;
                c.SelectedIndex = keep; c.EndUpdate();
            }
            Sync();
        }

        UsbDrive From { get { return mode == Mode.Write ? null : fromDrive.SelectedItem as UsbDrive; } }
        UsbDrive To { get { return mode == Mode.Save ? null : toDrive.SelectedItem as UsbDrive; } }

        string Missing()
        {
            if (mode == Mode.Write && imageIn == null) return "Choose the image file to write.";
            if (mode != Mode.Write && From == null) return "Plug in the USB you want to copy.";
            if (mode == Mode.Save && imageOut == null) return "Choose where to save the image.";
            if (mode != Mode.Save && To == null)
                return toDrive.Items.Count < (mode == Mode.Clone ? 2 : 1) ? "Plug in the USB you want to copy to." : "Pick the USB to copy to.";
            if (mode == Mode.Clone && From.Number == To.Number) return "Pick two different USBs.";
            return null;
        }

        void Sync()
        {
            bool busy = running != null || updating;
            fromFile.Text = imageIn ?? "No file chosen"; toFile.Text = imageOut ?? "No file chosen";
            string miss = Missing();
            hint.Text = updating ? "Updating StickTwin…" : busy ? "Leave both drives plugged in." : miss ?? "Ready.";
            foreach (Control c in new Control[] { fromDrive, toDrive, fromBrowse, toBrowse, external, refresh, verify, skip, compress, update }) c.Enabled = !busy;
            start.Enabled = running != null || (!updating && miss == null);
            start.Text = running != null ? "Cancel" : "Start";
            bool solid = !busy && miss == null;
            start.BackColor = solid ? Theme.Accent : Theme.Card; start.ForeColor = solid ? Color.White : Theme.Ink;
            start.FlatAppearance.BorderColor = solid ? Theme.AccentDark : Theme.Line;
        }

        void Say(string s, string d, Color c) { status.Text = s; status.ForeColor = c; detail.Text = d; }

        string FixExtension(string f)
        {
            if (f.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) f = f.Substring(0, f.Length - 3);
            if (!f.EndsWith(".img", StringComparison.OrdinalIgnoreCase)) f += ".img";
            return compress.Checked ? f + ".gz" : f;
        }
        void PickOutput()
        {
            using (var d = new SaveFileDialog { Title = "Save the USB image", FileName = "usb-backup.img", Filter = "Disk image|*.img;*.img.gz|All files|*.*", OverwritePrompt = false })
                if (d.ShowDialog(this) == DialogResult.OK) { imageOut = FixExtension(d.FileName); Sync(); }
        }
        void PickInput()
        {
            using (var d = new OpenFileDialog { Title = "Choose an image", Filter = "Disk images|*.img;*.iso;*.bin;*.dd;*.raw;*.gz|All files|*.*" })
                if (d.ShowDialog(this) == DialogResult.OK) UseInput(d.FileName);
        }
        void UseInput(string f) { if (running != null || updating) return; if (mode != Mode.Write) SetMode(Mode.Write); imageIn = f; Sync(); }

        /// <summary>For tests: puts the window in a given state.</summary>
        internal void Preset(string input, string output, int target) { imageIn = input; imageOut = output; if (target >= 0) toDrive.SelectedIndex = target; Sync(); }

        // ---- updates
        void ShowUpdateLink()
        {
            string v = "StickTwin " + Updater.Current + (Install.IsInstalled(Application.ExecutablePath) ? "" : " portable") + "   ";
            string link = available != null ? "Update to " + available.version : "Check for updates";
            update.Text = v + link; update.LinkArea = new LinkArea(v.Length, link.Length);
        }

        async void CheckForUpdate(bool asked)
        {
            if (asked) Say("Checking for updates…", "", Theme.Ink);
            string head, more = "";
            try
            {
                available = await Task.Run(() => updater.Check());
                if (IsDisposed) return;
                ShowUpdateLink();
                head = available == null ? "You have the newest version." : "Version " + available.version + " is ready";
                if (available != null) more = "Click “Update to " + available.version + "” below to install it.";
            }
            catch (Exception e) { head = "Couldn't check for updates"; more = e.Message; available = null; if (!asked) return; }
            if (IsDisposed || running != null || updating) return;
            if (asked || (available != null && status.Text == "")) Say(head, more, Theme.Ink);
        }

        async void InstallUpdate()
        {
            if (running != null || updating) return;
            string notes = string.IsNullOrEmpty(available.notes) ? "" : "What's new: " + available.notes + "\n\n";
            if (MessageBox.Show(this, notes + "StickTwin will close and reopen as version " + available.version + ".", "Install the update?", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
            string exe = Application.ExecutablePath, fresh = exe + ".new";
            updating = true; Sync();
            var progress = new Progress<Progress>(Show);
            try
            {
                await Task.Run(() => updater.Download(available, fresh, progress));
                if (IsDisposed) return;
                Updater.Swap(exe, fresh);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--updated") { UseShellExecute = false });
                Close();
            }
            catch (Exception e)
            {
                if (IsDisposed) return;
                updating = false; Sync(); bar.Value = 0; Say("The update didn't install", e.Message, Theme.Danger);
            }
        }

        // ---- running
        bool Confirm()
        {
            string file = mode == Mode.Save ? imageOut : imageIn;
            if (mode == Mode.Write && !File.Exists(file)) { MessageBox.Show(this, "That image file isn't there any more.", "StickTwin"); return false; }
            int disk = mode == Mode.Save ? From.Number : To.Number;
            if (mode != Mode.Clone && drives.DisksOf(Path.GetDirectoryName(Path.GetFullPath(file))).Contains(disk))
            {
                MessageBox.Show(this, "The image file is on the same USB. Keep it on a different drive.", "StickTwin", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            if (mode == Mode.Save)
                return !File.Exists(file) || MessageBox.Show(this, Path.GetFileName(file) + " already exists. Replace it?", "StickTwin", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

            if (mode == Mode.Write && !Streams.IsGz(file))
            {
                StickTwin.Layout l;
                using (var s = new RawImageSource(file)) { if (s.Length == 0) { MessageBox.Show(this, "That image file is empty.", "StickTwin"); return false; } var h = Cloner.ReadHead(s); l = StickTwin.Layout.Parse(h, h.Length, 512, s.Length); }
                if (l.IsIso && !l.HasBootCode && MessageBox.Show(this, "This ISO isn't made to start from a USB when copied directly. Windows install ISOs are like this: use Microsoft's Media Creation Tool or Rufus for those.\n\nWrite it anyway?",
                    "This probably won't start up", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
            }
            string big = To.Removable ? "" : "This is an external hard drive or SSD, not a small stick.\n\n";
            return MessageBox.Show(this, "Everything on this drive will be permanently erased:\n\n" + To + "\n\n" + big + "Erase it and copy?", "Erase this drive?",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        async void Begin()
        {
            if (Missing() != null) return;
            try { if (!Confirm()) return; }
            catch (Exception e) { Say("Couldn't start", e.Message, Theme.Danger); return; }
            await RunJob();
        }

        internal async Task RunJob()
        {
            var m = mode; var from = From; var to = To; string file = m == Mode.Save ? imageOut : imageIn;
            bool gz = compress.Checked; var opt = new CloneOptions { Verify = verify.Checked, SkipEmptyEnd = skip.Checked };
            running = new CancellationTokenSource(); var token = running.Token;
            Sync(); Say("Getting ready…", "", Theme.Ink); bar.Value = 0;
            var progress = new Progress<Progress>(Show);
            drives.KeepAwake(true);
            string head, more; Color color; bool inUse = false;
            try
            {
                var r = await Task.Run(() => Job.Run(drives, m, from, to, file, gz, opt, progress, token, out inUse));
                head = r.Verified ? "Done. The copy matches the original." : "Done.";
                more = Text_(r); color = Theme.Good;
                if (r.BadSectors > 0)
                {
                    head = "Finished, but part of the source couldn't be read"; color = Theme.Danger;
                    more = r.BadSectors + " damaged sectors were filled with zeros, so some files may be broken. ";
                }
                else if (inUse) more += " The source was in use while copying, so any file being changed may be incomplete.";
                else if (m == Mode.Clone) more += " Unplug one before using the other.";
                bar.Value = 1;
            }
            catch (OperationCanceledException) { head = "Cancelled"; more = m == Mode.Save ? "The unfinished file was removed." : "The target USB may be blank or incomplete. Copy again or format it."; color = Theme.Ink; bar.Value = 0; }
            catch (CloneException e) { head = "It didn't work"; more = e.Message; color = Theme.Danger; }
            catch (Exception e) { head = "It didn't work"; more = e.Message; color = Theme.Danger; }
            drives.KeepAwake(false);
            running.Dispose(); running = null;
            if (IsDisposed) return;
            if (closeWhenDone) { Close(); return; }
            Reload(); Say(head, more, color);
        }

        static string Text_(CloneResult r)
        {
            return "Copied " + StickTwin.Text.Size(r.Bytes) + " in " + StickTwin.Text.Time(r.Elapsed) + "." + (r.Trimmed ? " Empty space at the end was left out." : "");
        }

        void Show(Progress p)
        {
            if (!updating && (running == null || running.IsCancellationRequested)) return;
            double f = p.Total > 0 ? (double)p.Done / p.Total : 0;
            bar.Value = f;
            Say(p.Phase + "  " + (int)(f * 100) + "%", StickTwin.Text.Size(p.Done) + " of " + StickTwin.Text.Size(p.Total)
                + (p.BytesPerSecond > 0 ? "  ·  " + StickTwin.Text.Size((long)p.BytesPerSecond) + "/s" : "")
                + (p.Left.HasValue ? "  ·  about " + StickTwin.Text.Time(p.Left.Value) + " left" : ""), Theme.Ink);
        }

        bool AskCancel()
        {
            string q = mode == Mode.Save ? "Stop and discard the unfinished file?" : "Stop now? The target USB will be left blank or incomplete.";
            if (MessageBox.Show(this, q, "Stop copying?", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
            if (running != null) { running.Cancel(); Say("Stopping…", "", Theme.Ink); }
            return true;
        }

        void OnClosingForm(object s, FormClosingEventArgs e)
        {
            if (running == null) return;
            e.Cancel = true;
            if (AskCancel()) { if (running == null) BeginInvoke((Action)Close); else closeWhenDone = true; }
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == WM_DEVICECHANGE && running == null) { settle.Stop(); settle.Start(); }
        }
    }
}
