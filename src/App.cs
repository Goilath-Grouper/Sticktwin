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
    static class Program
    {
        internal static string About = "";

        static void Watch(string exe, string[] args, Settings settings)
        {
            Log.SetFolder(Log.FolderFor(exe)); About = Log.About(exe, args); if (!settings.NoLog) Log.Start(About);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) =>
            {
                Log.Error("Unexpected problem in the window", e.Exception);
                MessageBox.Show("Something unexpected went wrong:\n\n" + e.Exception.Message + "\n\n" + (Log.On ? "It's in the log. Go to Settings and choose Save log for Claude." : "Turn on the log for Claude in Settings and try again, so there's a record of it."), "StickTwin", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error("StickTwin crashed", e.ExceptionObject as Exception ?? new Exception("unknown"));
            TaskScheduler.UnobservedTaskException += (s, e) => { Log.Error("Problem in the background", e.Exception); e.SetObserved(); };
        }

        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (SqueezeStart.Wanted(args))
            {
                var job = SqueezeStart.Gather(args); if (job == null) return;       // another copy of the app took these files
                string me = Application.ExecutablePath; var set = Settings.Load(me); set.LookOnly = true; Watch(me, args, set);
                using (var form = new MainForm(new NoUsb(), set, false, job)) Application.Run(form);
                Log.Stop(); return;
            }
            if (!Rights.Admin)
            {
                // Working with whole drives needs administrator rights, so ask Windows for them now.
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Application.ExecutablePath, string.Join(" ", args)) { UseShellExecute = true, Verb = "runas" }); }
                catch (System.ComponentModel.Win32Exception) { MessageBox.Show("StickTwin needs administrator rights to work with USB drives. Open it again and choose Yes.", "StickTwin"); }
                return;
            }
            bool fresh, tray = Array.IndexOf(args, "--tray") >= 0;
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, "StickTwin.Show"))
            using (var one = new Mutex(true, "StickTwin.SingleInstance", out fresh))
            {
                if (!fresh && Array.IndexOf(args, "--updated") >= 0)
                {
                    // Started by the version being replaced: give it a moment to close.
                    try { fresh = one.WaitOne(15000); } catch (AbandonedMutexException) { fresh = true; }
                }
                if (!fresh) { if (!tray) show.Set(); return; }        // bring up the one that's already running
                string exe = Application.ExecutablePath;
                Updater.CleanUp(exe); Install.SyncVersion(exe);
                try { foreach (var f in Directory.GetFiles(Path.GetTempPath(), "sticktwin-open-*.img")) File.Delete(f); } catch (Exception) { }
                var settings = Settings.Load(exe); if (settings.Stix == null && Install.WantsStix(exe)) settings.Stix = settings.StixSpeaks = true; FileLists.Home = Path.Combine(settings.Home, "StickTwin file lists"); Watch(exe, args, settings); ShellMenu.Follow(exe);
                using (var form = new MainForm(new WindowsDrives(), settings, tray))
                {
                    var wait = ThreadPool.RegisterWaitForSingleObject(show, (s, t) => { try { form.BeginInvoke((Action)form.Reveal); } catch (InvalidOperationException) { } }, null, -1, false);
                    Application.Run(form); wait.Unregister(null);
                }
                Log.Stop();
            }
        }
    }

    public class Outcome { public string Head, More = ""; public bool Ok = true, Quiet; }

    public partial class MainForm : Form
    {
        class Page
        {
            public string Name, Section; public Panel Body; public string Action;
            public Func<string> Missing = () => null;                        // what is still needed, or null when ready
            public Func<Func<IProgress<Progress>, CancellationToken, Outcome>> Prepare;   // asks questions; null means the person said no
            public int Y = 96;
        }

        const int WM_DEVICECHANGE = 0x219, L = 4, W = 584;
        readonly IDriveProvider drives; readonly Settings settings; readonly string exe = Application.ExecutablePath;
        readonly List<Page> pages = new List<Page>(); readonly List<Button> nav = new List<Button>(); Page page;
        readonly List<Picker> pickers = new List<Picker>(); readonly List<CheckedListBox> lists = new List<CheckedListBox>();
        readonly Label status, detail, hint; readonly Button start; readonly Bar bar; readonly LinkLabel update; readonly Button logLink; readonly NotifyIcon tray;
        readonly System.Windows.Forms.Timer settle = new System.Windows.Forms.Timer { Interval = 900 };
        readonly Updater updater = new Updater(); UpdateInfo available;
        List<UsbDrive> found = new List<UsbDrive>(); HashSet<string> present; readonly Queue<AutoBackup> due = new Queue<AutoBackup>();
        CancellationTokenSource running; bool updating, closeWhenDone, exiting, visibleOk, ready, big;

        public MainForm(IDriveProvider provider, Settings settings, bool startHidden = false, SqueezeStart squeeze = null)
        {
            this.squeeze = squeeze;
            drives = provider; this.settings = settings; visibleOk = !startHidden; Theme.Dark = settings.IsDark;
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi;
            Text = "StickTwin – USB cloner"; Font = new Font("Segoe UI", 9.75f);
            ClientSize = new Size(812, 668); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(exe); } catch (Exception) { }

            var side = new Panel { Location = new Point(0, 0), Size = new Size(188, 668), Tag = "side" }; Controls.Add(side);
            side.Controls.Add(new Label { Text = "StickTwin", Font = new Font(Font.FontFamily, 14f, FontStyle.Bold), Location = new Point(14, 14), Size = new Size(170, 32) });
            update = new LinkLabel { Location = new Point(14, 608), Size = new Size(170, 48), LinkBehavior = LinkBehavior.HoverUnderline };
            update.LinkClicked += (s, e) => { if (available != null) InstallUpdate(); else CheckForUpdate(true); }; side.Controls.Add(update);

            section = "USB"; BuildClone(); BuildSave(); BuildWrite(); BuildOpen(); BuildAuto(); BuildFormat(); BuildRecover(); BuildHealth(); BuildSpeed(); BuildCompare(); BuildMount();
            section = "Systems"; BuildGet(); BuildMulti(); section = "Files"; BuildSqueeze(); BuildVideo(); BuildWatch(); BuildFind(); section = "PC and settings"; BuildStix(); BuildUninstall(); BuildHistory(); BuildSettings(); BuildNav(side);
            hint = new Label { Location = new Point(208, 506), Size = new Size(400, 46), Tag = "soft", TextAlign = ContentAlignment.MiddleLeft };
            start = new Btn { Location = new Point(632, 506), Size = new Size(160, 46), Font = new Font(Font.FontFamily, 11f, FontStyle.Bold) };
            start.Click += (s, e) => { if (running != null) AskCancel(); else Begin(); };
            bar = new Bar { Location = new Point(208, 562), Size = new Size(584, 10) };
            logLink = new Btn { Text = "Save log for Claude", Location = new Point(642, 577), Size = new Size(150, 28), TabStop = false };
            logLink.Click += (s, e) => SaveLog(); explain = new Btn { Text = "Explain with AI", Location = new Point(642, 611), Size = new Size(150, 28), TabStop = false }; explain.Click += (s, e) => Explain();
            status = new Label { Location = new Point(206, 578), Size = new Size(434, 22), Font = new Font(Font, FontStyle.Bold), AutoEllipsis = true };
            detail = new Label { Location = new Point(206, 606), Size = new Size(588, 58), Tag = "soft", AutoEllipsis = true };
            Controls.AddRange(new Control[] { hint, start, bar, status, logLink, explain, detail });

            tray = new NotifyIcon { Text = "StickTwin", Icon = Icon, ContextMenuStrip = new ContextMenuStrip() };
            tray.ContextMenuStrip.Items.Add("Open StickTwin", null, (s, e) => Reveal()); tray.ContextMenuStrip.Items.Add("Exit", null, (s, e) => { exiting = true; Close(); });
            tray.DoubleClick += (s, e) => Reveal(); tray.BalloonTipClicked += (s, e) => Reveal();

            settle.Tick += (s, e) => { settle.Stop(); if (running == null && !updating) Reload(); };
            ResumeLayout(false); PerformAutoScale(); FixRows(); PlaceNav();
            Paint_(); ShowUpdateLink(); ShowPage(squeeze != null ? pages.First(p => p.Name == "Compress") : pages[0]); if (squeeze != null) { Text = "StickTwin – Compress"; update.Visible = false; }
            FormClosing += OnClosingForm; FormClosed += (s, e) => { tray.Visible = false; tray.Dispose(); };
            AllowDrop = true;
            DragEnter += (s, e) => { if (running == null && e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            DragDrop += (s, e) => { var f = (string[])e.Data.GetData(DataFormats.FileDrop); if (page.Name == "Compress") { AddSqueeze(f); return; } if (f.Length > 0 && File.Exists(f[0])) { imageIn = f[0]; ShowPage(pages.First(p => p.Name == "Restore")); Sync(); } };
        }

        protected override void SetVisibleCore(bool v)
        {
            if (!visibleOk) { v = false; if (!IsHandleCreated) CreateHandle(); }
            base.SetVisibleCore(v);
        }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e); Theme.TitleBar(this);
            if (ready) return; ready = true;
            BeginInvoke((Action)(() => { if (squeeze != null) { StartSqueeze(); return; } TrayState(); Reload(); CheckForUpdate(false); StartWatch(); }));
        }
        readonly SqueezeStart squeeze;       // set for the small Compress window
        public void Reveal() { visibleOk = true; Show(); if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal; Activate(); BringToFront(); }
        void TrayState() { tray.Visible = settings.Auto.Count > 0 || Watching; }

        // ---------------------------------------------------------------- building blocks
        Page NewPage(string name, string title, string about, string action)
        {
            var p = new Page { Name = name, Section = section, Action = action, Body = new Panel { Location = new Point(204, 12), Size = new Size(592, 490), Visible = false } };
            p.Body.Controls.Add(new Label { Text = title, Font = new Font(Font.FontFamily, 14f, FontStyle.Bold), Location = new Point(0, 0), Size = new Size(590, 32) });
            p.Body.Controls.Add(new Label { Text = about, Location = new Point(2, 34), Size = new Size(588, 44), Tag = "soft" });
            pages.Add(p); return p;
        }
        T Add<T>(Page p, T c, int h, int gap = 6, int x = L, int w = W) where T : Control { c.Location = new Point(x, p.Y); c.Size = new Size(w, h); p.Body.Controls.Add(c); p.Y += h + gap; return c; }
        Label Head(Page p, string t, bool danger = false) { return Add(p, new Label { Text = t, Font = new Font(Font, FontStyle.Bold), Tag = danger ? "danger" : null }, 22, 2, 2); }
        CheckBox Check(Page p, string t, bool on = false) { return Add<CheckBox>(p, new Chk { Text = t, Checked = on }, 26, 2); }
        RadioButton Radio(Page p, string t, bool on = false) { return Add<RadioButton>(p, new Rad { Text = t, Checked = on }, 26, 2); }
        Picker Pick(Page p, int w = W) { var c = Add(p, new Picker(), 30, 12, L, w); c.SelectedIndexChanged += (s, e) => Sync(); pickers.Add(c); return c; }
        CheckedListBox PickMany(Page p)
        {
            var c = Add(p, new CheckedListBox { CheckOnClick = true, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle }, 108, 10);
            c.ItemCheck += (s, e) => BeginInvoke((Action)Sync); lists.Add(c); return c;
        }
        Button SmallButton(Page p, string t, int x, int y, int w, Action a) { var b = new Btn { Text = t, Location = new Point(x, y), Size = new Size(w, 32) }; b.Click += (s, e) => a(); p.Body.Controls.Add(b); return b; }
        Label FileRow(Page p, string button, Action a)
        {
            int y = p.Y; var l = Add(p, new Label { AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft }, 34, 10, 2, 450);
            SmallButton(p, button, 468, y, 120, a); return l;
        }
        CheckBox External(Page p) { var c = Check(p, "Also show external hard drives and SSDs"); externals.Add(c); c.CheckedChanged += (s, e) => { big = c.Checked; foreach (var x in externals) x.Checked = big; Fill(); }; return c; }
        readonly List<CheckBox> externals = new List<CheckBox>();
        void FixRows() { float k = ClientSize.Width / 812f; foreach (var c in pickers) c.ItemHeight = (int)(22 * k); foreach (ColumnHeader c in history.Columns) c.Width = (int)(c.Width * k); foreach (ColumnHeader c in apps.Columns.Cast<ColumnHeader>().Concat(hits.Columns.Cast<ColumnHeader>()).Concat(diffs.Columns.Cast<ColumnHeader>())) c.Width = (int)(c.Width * k); }

        static List<UsbDrive> Ticked(CheckedListBox l) { return l.CheckedItems.Cast<UsbDrive>().ToList(); }
        string NeedTargets(CheckedListBox l) { return l.Items.Count == 0 ? "Plug in the USB you want to copy to." : l.CheckedItems.Count == 0 ? "Tick the USB to copy to. You can tick more than one." : null; }

        // ---------------------------------------------------------------- pages
        string imageIn, imageOut, openFile, autoFolder;
        Picker cloneFrom, saveFrom, formatDrive, healthDrive, speedDrive, autoDrive; CheckedListBox cloneTo, writeTo; Label writeFile, saveFile, openLabel, autoLabel, speedText;
        CheckBox compress, locked, changes, autoChanges; ListView history; ListBox autoList; NumericUpDown keep; ComboBox system; TextBox label;

        void BuildClone()
        {
            var p = NewPage("Clone", "Clone a USB", "Copies one USB onto one or more others, including start-up USBs. Everything on the targets is erased.", "Clone");
            Head(p, "Copy from"); cloneFrom = Pick(p); cloneFrom.SelectedIndexChanged += (s, e) => Fill();
            Head(p, "Copy to (these get erased)", true); cloneTo = PickMany(p);
            var used = Check(p, "Copy only the used space (much faster)", true); var grow = Check(p, "Use all the space if the new USB is bigger", true);
            var verify = Check(p, "Check the copy when it's done (recommended)", true); var eject = Check(p, "Eject the new USBs when done"); External(p);
            p.Missing = () => cloneFrom.Drive == null ? "Plug in the USB you want to copy." : NeedTargets(cloneTo);
            p.Prepare = () =>
            {
                var j = new JobSpec { Mode = Mode.Clone, From = cloneFrom.Drive, To = Ticked(cloneTo), Options = new CloneOptions { UsedOnly = used.Checked, Grow = grow.Checked, Verify = verify.Checked } };
                if (!Erase(j.To)) return null; bool out_ = eject.Checked;
                return (pr, c) => Copied(Job.Run(drives, j, pr, c), j, out_);
            };
        }

        void BuildSave()
        {
            var p = NewPage("Back up", "Back up a USB to a file", "Saves the whole USB as one file you can restore later. Nothing on the USB changes.", "Back up");
            Head(p, "Back up this USB"); saveFrom = Pick(p);
            Head(p, "Save as"); saveFile = FileRow(p, "Choose file", () =>
            {
                using (var d = new SaveFileDialog { Title = "Save the backup", FileName = "usb-backup", Filter = "USB backup|*.img;*.img.gz;*.stwin|All files|*.*", OverwritePrompt = false }) if (d.ShowDialog(this) == DialogResult.OK) { imageOut = FixExtension(d.FileName); Sync(); }
            });
            var used = Check(p, "Leave out empty space", true); compress = Check(p, "Make the file smaller (.img.gz)", true); locked = Check(p, "Lock it with a password (.stwin)");
            changes = Check(p, "Only save what changed since last time (.stset)");
            var verify = Check(p, "Check the backup when it's done (recommended)", true); External(p); Add(p, new Label { Tag = "soft", Text = "“Only save what changed” still reads the whole USB, but repeat backups of it take hardly any space. They share the “StickTwin pieces” folder next to them, so keep that." }, 44); changes.CheckedChanged += (s, e) => { if (changes.Checked) locked.Checked = false; locked.Enabled = !changes.Checked; };
            EventHandler ext = (s, e) => { compress.Enabled = !locked.Checked && !changes.Checked; if (imageOut != null) { imageOut = FixExtension(imageOut); Sync(); } }; compress.CheckedChanged += ext; locked.CheckedChanged += ext; changes.CheckedChanged += ext;
            p.Missing = () => saveFrom.Drive == null ? "Plug in the USB you want to back up." : imageOut == null ? "Choose where to save the backup." : null;
            p.Prepare = () =>
            {
                var j = new JobSpec { Mode = Mode.Save, From = saveFrom.Drive, File = imageOut, Compress = compress.Checked || locked.Checked, Changes = changes.Checked, Options = new CloneOptions { UsedOnly = used.Checked, Verify = verify.Checked } };
                if (OnSameDrive(j.File, new[] { j.From })) return null; if (j.Changes) j.File = Squeeze.Free(Path.GetDirectoryName(j.File), Path.GetFileNameWithoutExtension(j.File) + " " + DateTime.Now.ToString("yyyy-MM-dd HH.mm"), Sets.Ext);
                if (File.Exists(j.File) && !Yes(Path.GetFileName(j.File) + " already exists. Replace it?", "Replace the file?")) return null;
                if (locked.Checked && (j.Password = Ask.Password(this, true)) == null) return null;
                return (pr, c) => Copied(Job.Run(drives, j, pr, c), j, false);
            };
        }
        string FixExtension(string f)
        {
            foreach (var x in new[] { ".stwin", ".stset", ".gz", ".img" }) if (f.EndsWith(x, StringComparison.OrdinalIgnoreCase)) f = f.Substring(0, f.Length - x.Length);
            return f + (changes.Checked ? Sets.Ext : locked.Checked ? ".stwin" : compress.Checked ? ".img.gz" : ".img");
        }

        void BuildWrite()
        {
            var p = NewPage("Restore", "Write a file to USB", "Puts a backup or a disk image (.img, .iso) onto one or more USBs. Windows install ISOs are set up so they start properly.", "Write");
            Head(p, "File to write"); writeFile = FileRow(p, "Choose file", () => { var f = OpenImage(); if (f != null) { imageIn = f; Sync(); } });
            Head(p, "Copy to (these get erased)", true); writeTo = PickMany(p);
            var used = Check(p, "Copy only the used space (much faster)", true); var grow = Check(p, "Use all the space if the USB is bigger than the backup", true);
            var verify = Check(p, "Check the copy when it's done (recommended)", true); var eject = Check(p, "Eject the USBs when done"); External(p);
            p.Missing = () => imageIn == null ? "Choose the file to write." : NeedTargets(writeTo);
            p.Prepare = () =>
            {
                if (!File.Exists(imageIn)) { Tell("That file isn't there any more."); return null; }
                var j = new JobSpec { Mode = Mode.Write, File = imageIn, To = Ticked(writeTo), Options = new CloneOptions { UsedOnly = used.Checked, Grow = grow.Checked, Verify = verify.Checked } };
                if (OnSameDrive(j.File, j.To)) return null;
                bool windows = false, out_ = eject.Checked; var kind = ImageFile.KindOf(j.File);
                if (kind == ImageKind.Raw)
                {
                    Layout l; using (var s = new RawImageSource(j.File)) { if (s.Length == 0) { Tell("That file is empty."); return null; } var h = Cloner.ReadHead(s); l = StickTwin.Layout.Parse(h, h.Length, 512, s.Length); }
                    if (l.IsIso)
                    {
                        Cursor = Cursors.WaitCursor; try { windows = drives.IsWindowsIso(j.File); } catch (CloneException) { } finally { Cursor = Cursors.Default; }
                        if (!windows && !l.HasBootCode && !Yes("This ISO isn't made to start from a USB, so the copy probably won't start a computer.\n\nWrite it anyway?", "This probably won't start up")) return null;
                    }
                }
                if (kind == ImageKind.Locked && (j.Password = Ask.Password(this, false)) == null) return null;
                if (!Erase(j.To, windows ? "This will make a Windows install USB. It starts on PCs with UEFI, which is nearly every PC since 2012.\n\n" : "")) return null;
                if (!windows) return (pr, c) => Copied(Job.Run(drives, j, pr, c), j, out_);
                return (pr, c) =>
                {
                    var bad = new List<string>();
                    foreach (var d in j.To)
                        try { drives.MakeWindowsUsb(j.File, d, j.Options.Verify, pr, c); if (out_) { var why = drives.Eject(d); if (why != null) bad.Add(d + ": it's ready, but it couldn't be ejected"); } }
                        catch (CloneException e) { if (j.To.Count == 1) throw; bad.Add(d + ": " + e.Message); }
                    return new Outcome { Ok = bad.Count == 0, Head = bad.Count == 0 ? "Done. Your Windows install USB is ready." : "Finished, with problems", More = bad.Count == 0 ? "Start the other PC from this USB to install Windows." : string.Join("\n", bad.ToArray()) };
                };
            };
        }
        Outcome MacUsb(OsChoice o, string dmg, List<UsbDrive> to, bool check, bool drop, string folder, IProgress<Progress> pr, CancellationToken c)
        {
            if (to.Count == 0) return new Outcome { Head = "Downloaded " + o.Name + " recovery", More = "Apple's signature on it is right. Saved as " + Path.GetFileName(dmg) + "." };
            string part = Mac.Unpack(dmg, folder, pr, c); var bad = new List<string>();
            try { foreach (var d in to) try { using (var t = drives.OpenTarget(d)) Mac.Write(t, part, o.Name, check, pr, c); } catch (CloneException e) { if (to.Count == 1) throw; Log.Error("Writing macOS", e); bad.Add(d + ": " + e.Message); } }
            finally { try { Directory.Delete(Path.GetDirectoryName(part), true); } catch (Exception) { } }
            if (drop) try { File.Delete(dmg); } catch (IOException) { }
            return bad.Count > 0 ? new Outcome { Ok = false, Head = "Finished, with problems", More = string.Join("\n", bad.ToArray()) } : new Outcome { Head = "Done. Your " + o.Name + " USB is ready.", More = Mac.HowTo + " If Windows offers to format the USB, choose Cancel." };
        }
        string OpenImage() { using (var d = new OpenFileDialog { Title = "Choose a file", Filter = "Backups and disk images|*.img;*.iso;*.stset;*.stwin;*.bin;*.dd;*.raw;*.gz|All files|*.*" }) return d.ShowDialog(this) == DialogResult.OK ? d.FileName : null; }

        // ---- download a system and write it
        string getFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"); ComboBox getOs; CheckedListBox getTo; Label getLabel;
        void BuildGet()
        {
            var p = NewPage("Get an OS", "Download a system to a USB", "Gets the newest version from its official site, checks it, and makes a USB you can start a PC from to try or install it.", "Download and write");
            Head(p, "System"); getOs = Add(p, new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, MaxDropDownItems = 20 }, 30, 10); getOs.Items.AddRange(Catalog.All.ToArray()); getOs.SelectedIndex = 0;
            Head(p, "Save the download in"); getLabel = FileRow(p, "Change folder", () => { using (var d = new FolderBrowserDialog { Description = "Where should downloads go?", SelectedPath = getFolder }) if (d.ShowDialog(this) == DialogResult.OK) { getFolder = d.SelectedPath; Sync(); } });
            Head(p, "USB to write to (gets erased)", true); getTo = PickMany(p);
            var only = Check(p, "Only download the file, don't write a USB"); var keepIt = Check(p, "Keep the downloaded file afterwards", true); var verify = Check(p, "Check the USB when it's done (recommended)", true); External(p);
            only.CheckedChanged += (s, e) => { keepIt.Enabled = verify.Enabled = !only.Checked; Sync(); }; getOs.SelectedIndexChanged += (s, e) => Sync();
            Func<OsChoice> os = () => (OsChoice)getOs.SelectedItem;
            p.Missing = () => { bool win = os().Page != null; p.Action = win && only.Checked ? "Open page" : only.Checked ? "Download" : "Download and write"; return only.Checked ? null : NeedTargets(getTo); };
            p.Prepare = () =>
            {
                var o = os(); string folder = getFolder;
                if (o.Page != null && only.Checked)
                {
                    OpenPage(o); Say("Opened Microsoft's page in your browser", "Microsoft only gives out " + o.Name + " there. Choose the ISO download.", Theme.Ink); return null;
                }
                var to = only.Checked ? new List<UsbDrive>() : Ticked(getTo); bool drop = !keepIt.Checked, check = verify.Checked;
                if (to.Count > 0 && (OnSameDrive(Path.Combine(folder, "x"), to) || !Erase(to, (o.Mac ? "This is Apple's recovery system for Intel Macs. It won't start a PC, or a Mac with an Apple chip (M1 or newer).\n\n" : "") + (o.Page != null ? "Nothing is erased until " + o.Name + " has finished downloading.\n\n" : "StickTwin will download " + o.Name + " first, then write it. Nothing is erased until the download is checked.\n\n")))) return null;
                if (o.Page != null) return Windows(o, folder, to, check, drop);
                return (pr, c) =>
                {
                    pr.Report(new Progress { Phase = "Finding the newest " + o.Name }); var f = o.Find(); long size = Catalog.SizeOf(f);
                    foreach (var d in to) if (size > d.Size) throw new CloneException(o.Name + " needs " + StickTwin.Text.Size(size) + ", but " + d + " is too small. Nothing was erased.");
                    string iso = Catalog.Download(f, size, folder, pr, c);
                    if (o.Mac) return MacUsb(o, iso, to, check, drop, folder, pr, c);
                    if (to.Count == 0) return new Outcome { Head = "Downloaded " + o.Name, More = "It matches the official fingerprint. Saved as " + f.Name + "." };
                    var j = new JobSpec { Mode = Mode.Write, File = iso, To = to, Options = new CloneOptions { Verify = check } }; var r = Copied(Job.Run(drives, j, pr, c), j, false);
                    if (r.Ok) { r.Head = "Done. Your " + o.Name + " USB is ready."; r.More = "Restart the PC with it plugged in and pick the USB from the boot menu (often F12, F11, F8 or Esc)."; if (drop) try { File.Delete(iso); } catch (IOException) { } }
                    return r;
                };
            };
        }

        void OpenPage(OsChoice o) { System.Diagnostics.Process.Start("explorer.exe", "\"" + o.Page + "\""); }
        /// <summary>Asks how to get Windows. Null means cancelled, "" means the download page is open and the file is on its way.</summary>
        string AskWindows(OsChoice o, string folder)
        {
            string iso = Catalog.FindWindows(folder, o.Name);
            if (iso != null && !Yes("You already have " + Path.GetFileName(iso) + ". Use it?\n\nChoose No to download a new one.", "Use the ISO you have?")) iso = null;
            if (iso == null)
            {
                if (MessageBox.Show(this, "Microsoft only gives out Windows on its own page, so StickTwin will open it in your browser.\n\n1. On the page, choose the ISO download and pick your language. If it only offers the Media Creation Tool, run that and choose \"ISO file\".\n2. Save it in: " + folder + "\n\nLeave StickTwin open. It makes the USB by itself as soon as the download finishes.", "Download " + o.Name, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return null;
                OpenPage(o);
            }
            return iso ?? "";
        }
        Func<IProgress<Progress>, CancellationToken, Outcome> Windows(OsChoice o, string folder, List<UsbDrive> to, bool check, bool drop)
        {
            var before = Catalog.IsosIn(folder); string iso = AskWindows(o, folder); if (iso == null) return null; if (iso == "") iso = null;
            return (pr, c) =>
            {
                string f = iso ?? Catalog.WaitForIso(folder, before, pr, c); pr.Report(new Progress { Phase = "Checking the ISO" });
                if (!drives.IsWindowsIso(f)) throw new CloneException(Path.GetFileName(f) + " isn't a Windows install ISO. Nothing was erased.");
                var bad = new List<string>(); foreach (var d in to) try { drives.MakeWindowsUsb(f, d, check, pr, c); } catch (CloneException e) { if (to.Count == 1) throw; bad.Add(d + ": " + e.Message); }
                if (bad.Count > 0) return new Outcome { Ok = false, Head = "Finished, with problems", More = string.Join("\n", bad.ToArray()) };
                if (drop && iso == null) try { File.Delete(f); } catch (IOException) { }
                return new Outcome { Head = "Done. Your " + o.Name + " USB is ready.", More = "Restart the PC with it plugged in and pick the USB from the boot menu (often F12, F11, F8 or Esc)." };
            };
        }

        // ---- several systems on one USB
        class OwnIso { public string File; public override string ToString() { return Path.GetFileName(File) + " – your own file"; } }
        class OnStick { public FileInfo File; public override string ToString() { return File.Name + "  ·  " + StickTwin.Text.Size(File.Length); } }
        Picker multiDrive; Label multiState; ListBox multiHas; CheckedListBox multiAdd; Button multiRemove, multiUpdate; MultiInfo multi; bool multiKnown;
        void BuildMulti()
        {
            var p = NewPage("Multi-boot", "Several systems on one USB", "Start a PC from the USB and pick a system from a menu. Add or remove systems any time without erasing the rest. The menu is Ventoy, a free open-source tool.", "Put on USB");
            Head(p, "USB"); multiDrive = Pick(p); multiDrive.SelectedIndexChanged += (s, e) => ShowMulti();
            multiState = Head(p, "On this USB"); int y = p.Y; multiHas = Add(p, new ListBox { IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle }, 74, 8, L, 450); multiHas.SelectedIndexChanged += (s, e) => MultiButtons();
            multiRemove = SmallButton(p, "Remove", 468, y, 120, () =>
            {
                var x = multiHas.SelectedItem as OnStick; if (x == null || !Yes("Remove " + x.File.Name + " from this USB?", "Remove this system?")) return;
                Do("Multi-boot", () => { x.File.Delete(); return new Outcome { Head = "Removed " + x.File.Name }; });
            });
            multiUpdate = SmallButton(p, "Update menu", 468, y + 38, 120, async () => { var d = multiDrive.Drive; Log.Click("Pressed: Update menu"); await RunJob("Multi-boot", (pr, c) => { drives.SetUpMultiboot(d, true, pr, c); return new Outcome { Head = "The boot menu is up to date", More = "Version " + Multi.Version + ". Your systems were kept." }; }); if (!IsDisposed) ShowMulti(); });
            Head(p, "Systems to add"); y = p.Y; multiAdd = Add(p, new CheckedListBox { CheckOnClick = true, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle }, 118, 6, L, 450); multiAdd.Items.AddRange(Catalog.All.Where(x => !x.Mac).ToArray()); multiAdd.ItemCheck += (s, e) => BeginInvoke((Action)Sync);
            SmallButton(p, "Add my ISOs", 468, y, 120, () =>
            {
                using (var d = new OpenFileDialog { Title = "Choose ISO files", Filter = "ISO files|*.iso|All files|*.*", Multiselect = true }) if (d.ShowDialog(this) == DialogResult.OK)
                    foreach (var f in d.FileNames) if (!multiAdd.Items.OfType<OwnIso>().Any(x => x.File == f)) { multiAdd.Items.Insert(0, new OwnIso { File = f }); multiAdd.SetItemChecked(0, true); }
                Sync();
            });
            var verify = Check(p, "Check each system after copying (recommended)", true); External(p);
            p.Missing = () => multiDrive.Drive == null ? (multiDrive.Items.Count > 0 ? "Pick" : "Plug in") + " the USB you want to use." : multiAdd.CheckedItems.Count == 0 ? multi != null ? "Tick the systems to add." : "Tick the systems you want. You can add more later." : null;
            p.Prepare = () =>
            {
                var d = multiDrive.Drive; string folder = getFolder; var own = multiAdd.CheckedItems.OfType<OwnIso>().Select(x => x.File).ToList(); var os = multiAdd.CheckedItems.OfType<OsChoice>().ToList(); bool check = verify.Checked, fresh = multi == null;
                foreach (var f in own) if (!File.Exists(f)) { Tell(Path.GetFileName(f) + " isn't there any more."); return null; }
                if (fresh && (OnSameDrive(Path.Combine(folder, "x"), new[] { d }) || own.Any(f => OnSameDrive(f, new[] { d })) || !Erase(new List<UsbDrive> { d }, "This USB needs the boot menu first. That only happens once.\n\n"))) return null;
                return (pr, c) => AddSystems(d, own, os, folder, check, fresh, pr, c);
            };
        }

        Outcome AddSystems(UsbDrive d, List<string> own, List<OsChoice> os, string folder, bool check, bool fresh, IProgress<Progress> pr, CancellationToken c)
        {
            // Everything is looked up and measured before the USB is touched.
            var bad = new List<string>(); var files = own.ToDictionary(f => f, f => false); var web = new List<KeyValuePair<OsChoice, OsFile>>(); long need = own.Sum(f => new FileInfo(f).Length);
            foreach (var o in os.Where(x => x.Page == null))
                try { pr.Report(new Progress { Phase = "Finding the newest " + o.Name }); c.ThrowIfCancellationRequested(); var f = o.Find(); need += Catalog.SizeOf(f); web.Add(new KeyValuePair<OsChoice, OsFile>(o, f)); } catch (CloneException e) { bad.Add(o.Name + ": " + e.Message); }
            foreach (var o in os.Where(x => x.Page != null))
            {
                var before = Catalog.IsosIn(folder); string iso = null; Invoke((Action)(() => iso = AskWindows(o, folder))); if (iso == null) { bad.Add(o.Name + ": skipped"); continue; }
                bool made = iso == ""; if (made) iso = Catalog.WaitForIso(folder, before, pr, c); pr.Report(new Progress { Phase = "Checking the ISO" });
                if (!drives.IsWindowsIso(iso)) { bad.Add(o.Name + ": " + Path.GetFileName(iso) + " isn't a Windows install ISO"); continue; }
                files[iso] = made; need += new FileInfo(iso).Length;
            }
            if (files.Count + web.Count == 0) throw new CloneException(string.Join("\n", bad.ToArray()));
            long room = fresh ? d.Size - (200L << 20) : drives.Multiboot(d).Free; if (need > room) throw new CloneException("These need " + StickTwin.Text.Size(need) + ", but this USB has " + StickTwin.Text.Size(Math.Max(0, room)) + ". Untick some or use a bigger USB. " + (fresh ? "Nothing was erased." : "Nothing changed."));
            if (fresh) drives.SetUpMultiboot(d, false, pr, c);
            int good = 0;
            foreach (var f in files) try { drives.AddSystem(d, f.Key, check, pr, c); good++; } catch (CloneException e) { Log.Error("Couldn't add " + f.Key, e); bad.Add(Path.GetFileName(f.Key) + ": " + e.Message); }
            foreach (var w in web)
                try
                {
                    bool had = File.Exists(Path.Combine(folder, w.Value.Name)); string iso = Catalog.Download(w.Value, Catalog.SizeOf(w.Value), folder, pr, c); drives.AddSystem(d, iso, check, pr, c); good++;
                    if (!had) try { File.Delete(iso); } catch (IOException) { }      // it's on the stick now, so free the space on the PC
                }
                catch (CloneException e) { Log.Error("Couldn't add " + w.Key.Name, e); bad.Add(w.Key.Name + ": " + e.Message); }
            Invoke((Action)(() => { if (bad.Count == 0) for (int i = multiAdd.Items.Count - 1; i >= 0; i--) { multiAdd.SetItemChecked(i, false); if (multiAdd.Items[i] is OwnIso) multiAdd.Items.RemoveAt(i); } }));
            return bad.Count > 0 ? new Outcome { Ok = false, Head = good + " of " + (good + bad.Count) + " systems were added", More = string.Join("\n", bad.ToArray()) }
                : new Outcome { Head = "Done. " + (good == 1 ? "The system is" : "All " + good + " systems are") + " on the USB.", More = "Restart the PC with it plugged in, pick the USB from the boot menu (often F12, F11, F8 or Esc), then pick a system." };
        }

        void ShowMulti()
        {
            if (multiHas == null || page == null || page.Name != "Multi-boot" || running != null) return; var d = multiDrive.Drive; multi = null; multiKnown = false; multiHas.Items.Clear();
            if (d != null) try { Cursor = Cursors.WaitCursor; multi = drives.Multiboot(d); multiKnown = true; } catch (Exception e) { Log.Error("Couldn't look at the USB", e); } finally { Cursor = Cursors.Default; }
            if (multi != null) multiHas.Items.AddRange(multi.Systems.Select(f => new OnStick { File = f }).ToArray());
            multiState.Text = d == null || !multiKnown ? "On this USB" : multi == null ? "Not a multi-boot USB yet. It gets erased once to set it up." : multi.Systems.Count + (multi.Systems.Count == 1 ? " system" : " systems") + " on this USB, " + StickTwin.Text.Size(multi.Free) + " free";
            MultiButtons(); Sync();
        }
        void MultiButtons() { multiRemove.Enabled = multiHas.SelectedItem != null; multiUpdate.Enabled = multi != null; }

        // ---- mount ISOs and USBs
        Button mountIso; ListBox isoList; Picker mountDrive; ComboBox mountPart, letters; Button isoOff, partOn, partOff, partOpen, isoOpen; bool showing;
        void BuildMount()
        {
            var p = NewPage("Mount", "Mount ISOs and USBs", "Open an ISO as if it were a disc, or give a USB a drive letter or take it away. Nothing is erased.", null);
            Head(p, "ISO files"); int y = p.Y; isoList = Add(p, new ListBox { IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle }, 108, 18, L, 450); isoList.SelectedIndexChanged += (s, e) => MountButtons();
            mountIso = SmallButton(p, "Mount an ISO", 468, y, 120, () =>
            {
                string f; using (var d = new OpenFileDialog { Title = "Choose an ISO", Filter = "ISO files|*.iso|All files|*.*" }) { if (d.ShowDialog(this) != DialogResult.OK) return; f = d.FileName; }
                Do("Mount", () => { string at = drives.MountIso(f); return new Outcome { Head = "Mounted as " + at.Substring(0, 2), More = "Find it in File Explorer. It stays until you unmount it or restart the PC." }; });
            });
            isoOpen = SmallButton(p, "Open", 468, y + 38, 120, () => Explore(Letter(isoList.SelectedItem)));
            isoOff = SmallButton(p, "Unmount", 468, y + 76, 120, () => { string at = Letter(isoList.SelectedItem); if (at != null) Do("Unmount", () => { drives.UnmountIso(at); return new Outcome { Head = "Unmounted " + at.Substring(0, 2) }; }); });
            Head(p, "USB drives"); mountDrive = Pick(p); mountDrive.SelectedIndexChanged += (s, e) => ShowParts();
            mountPart = Add(p, new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat }, 30, 12); mountPart.SelectedIndexChanged += (s, e) => MountButtons();
            y = p.Y; p.Body.Controls.Add(new Label { Text = "Letter", Location = new Point(2, y + 5), Size = new Size(50, 24) });
            letters = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, Location = new Point(56, y + 2), Size = new Size(70, 28), AccessibleName = "Drive letter" }; p.Body.Controls.Add(letters);
            partOn = SmallButton(p, "Mount", 140, y, 120, () => { var x = (UsbPart)mountPart.SelectedItem; char l = ((string)letters.SelectedItem)[0]; Do("Mount", () => { drives.SetLetter(x, l); return new Outcome { Head = "Mounted as " + l + ":" }; }); });
            partOff = SmallButton(p, "Unmount", 268, y, 120, () => { var x = (UsbPart)mountPart.SelectedItem; Do("Unmount", () => { drives.RemoveLetter(x); return new Outcome { Head = "Unmounted " + x.Folder.Substring(0, 2), More = "Its files are hidden until you mount it again. To unplug the USB, use Eject in Settings." }; }); });
            partOpen = SmallButton(p, "Open", 396, y, 120, () => Explore(((UsbPart)mountPart.SelectedItem).Folder)); p.Y += 44; External(p);
        }
        static string Letter(object item) { return item == null ? null : ((string)item).Substring(0, 2) + "\\"; }
        void Explore(string at) { if (at != null) try { System.Diagnostics.Process.Start("explorer.exe", at); } catch (Exception e) { Tell("It couldn't be opened: " + e.Message); } }
        async void Do(string what, Func<Outcome> act) { if (running != null || updating) return; Log.Click("Pressed: " + what); await RunJob(what, (pr, c) => act()); if (!IsDisposed) { if (page.Name == "Mount") ShowMounts(); else ShowMulti(); } }
        void ShowMounts()
        {
            if (isoList == null || showing) return; showing = true;
            object was = isoList.SelectedItem; isoList.Items.Clear();
            foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.CDRom)) try { if (d.IsReady) isoList.Items.Add(d.Name.Substring(0, 2) + "  " + d.VolumeLabel + "  ·  " + StickTwin.Text.Size(d.TotalSize)); } catch (IOException) { }
            if (was != null && isoList.Items.Contains(was)) isoList.SelectedItem = was; else if (isoList.Items.Count > 0) isoList.SelectedIndex = 0;
            showing = false; ShowParts();
        }
        void ShowParts()
        {
            if (mountPart == null || letters == null || page == null || page.Name != "Mount" || showing) return; showing = true;
            int k = mountPart.SelectedIndex; mountPart.Items.Clear(); letters.Items.Clear();
            try { if (mountDrive.Drive != null) mountPart.Items.AddRange(drives.Parts(mountDrive.Drive).ToArray()); } catch (Exception e) { Log.Error("Couldn't list partitions", e); }
            if (mountPart.Items.Count > 0) mountPart.SelectedIndex = Math.Max(0, Math.Min(k, mountPart.Items.Count - 1));
            var used = DriveInfo.GetDrives().Select(x => char.ToUpperInvariant(x.Name[0])).ToList(); foreach (char l in "DEFGHIJKLMNOPQRSTUVWXYZ") if (!used.Contains(l)) letters.Items.Add(l + ":"); if (letters.Items.Count > 0) letters.SelectedIndex = 0;
            showing = false; MountButtons();
        }
        void MountButtons()
        {
            if (partOpen == null) return; var x = mountPart.SelectedItem as UsbPart; isoOff.Enabled = isoOpen.Enabled = isoList.SelectedItem != null;
            partOn.Enabled = x != null && letters.Items.Count > 0; partOn.Text = x != null && x.Folder != null ? "Change letter" : "Mount"; partOff.Enabled = partOpen.Enabled = x != null && x.Folder != null;
        }

        void BuildOpen()
        {
            var p = NewPage("Open a backup", "Open a backup", "Look inside a backup and save single files from it, without writing it to a USB. Works with FAT, exFAT and NTFS.", "Open");
            Head(p, "Backup file"); openLabel = FileRow(p, "Choose file", () => { var f = OpenImage(); if (f != null) { openFile = f; Sync(); } });
            Add(p, new Label { Tag = "soft", Text = "Compressed and locked backups are unpacked to a temporary file first, so they need free space on this PC. It's deleted when you close the backup." }, 44);
            p.Missing = () => openFile == null ? "Choose the backup to open." : null;
            p.Prepare = () =>
            {
                if (!File.Exists(openFile)) { Tell("That file isn't there any more."); return null; }
                string f = openFile, pw = null; var kind = ImageFile.KindOf(f);
                if (kind == ImageKind.Locked && (pw = Ask.Password(this, false)) == null) return null;
                return (pr, c) =>
                {
                    using (var back = new OpenBackup(f, pw, pr, c))
                    {
                            var vols = FileLists.Volumes(back.Source);
                            if (vols.Count == 0) throw new CloneException("There's nothing in this file that StickTwin can open. It only reads FAT, exFAT and NTFS.");
                            Invoke((Action)(() => { using (var b = new BrowseForm(Path.GetFileName(f), vols)) b.ShowDialog(this); }));
                        return new Outcome { Head = "Closed the backup", Quiet = true };
                    }
                };
            };
        }

        // ---- compress
        ListBox sqFiles; ComboBox sqMode, sqHow, sqHeight, sqCodec; NumericUpDown sqMB; Label sqMBText, sqTo, sqAiNote; CheckBox sqGpu, sqLock; TextBox sqWish; Button sqAsk, sqRemove; string sqFolder; static bool test = false;
        void BuildSqueeze()
        {
            var p = NewPage("Compress", "Make files smaller", "Shrinks videos, photos, music and PDFs, makes zip and 7z files, and extracts archives. Your originals are never changed or deleted.", "Compress"); p.Y = 82;
            Head(p, "Files"); int y = p.Y; sqFiles = Add(p, new ListBox { IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle, SelectionMode = SelectionMode.MultiExtended, HorizontalScrollbar = true }, 108, 8, L, 450);
            SmallButton(p, "Add files", 468, y, 120, () => { using (var d = new OpenFileDialog { Title = "Choose files", Multiselect = true, Filter = "All files|*.*" }) if (d.ShowDialog(this) == DialogResult.OK) AddSqueeze(d.FileNames); });
            SmallButton(p, "Add folder", 468, y + 38, 120, () => { using (var d = new FolderBrowserDialog { Description = "Choose a folder" }) if (d.ShowDialog(this) == DialogResult.OK) AddSqueeze(new[] { d.SelectedPath }); });
            sqRemove = SmallButton(p, "Remove", 468, y + 76, 120, () => { foreach (var x in (sqFiles.SelectedItems.Count > 0 ? sqFiles.SelectedItems : (System.Collections.IList)sqFiles.Items).Cast<object>().ToList()) sqFiles.Items.Remove(x); SqueezeState(); });
            Head(p, "What to make"); y = p.Y; Func<int, int, string, string[], ComboBox> combo = (x, w, n, items) => { var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, Location = new Point(x, y), Size = new Size(w, 30), AccessibleName = n }; c.Items.AddRange(items); c.SelectedIndex = 0; c.SelectedIndexChanged += (s, e) => SqueezeState(); p.Body.Controls.Add(c); return c; };
            sqMode = combo(L, 290, "What to make", new[] { "Smaller videos, photos, music, PDFs", "Zip file (opens anywhere)", "7z file (usually smallest)", "Extract archives" });
            sqHow = combo(304, 160, "How small", new[] { "High quality", "Balanced", "Smallest", "Fit a size" }); sqHow.SelectedIndex = 1; sqMB = new NumericUpDown { Minimum = 1, Maximum = 100000, Value = 10, Location = new Point(474, y + 1), Size = new Size(72, 26), AccessibleName = "Size in MB" }; sqMBText = new Label { Text = "MB", Location = new Point(550, y + 4), Size = new Size(38, 24) }; p.Body.Controls.Add(sqMB); p.Body.Controls.Add(sqMBText); y += 38;
            sqHeight = combo(L, 190, "Video size", new[] { "Keep video size", "1080p at most", "720p at most", "480p at most" }); sqCodec = combo(204, 200, "Video format", new[] { "H.264 (plays anywhere)", "H.265 (smaller, slower)" });
            sqGpu = new Chk { Text = "Use graphics card", Location = new Point(416, y + 2), Size = new Size(172, 26) }; p.Body.Controls.Add(sqGpu); sqLock = new Chk { Text = "Lock it with a password", Location = new Point(L, y + 2), Size = new Size(300, 26) }; p.Body.Controls.Add(sqLock); p.Y = y + 40;
            Head(p, "Save in"); sqTo = FileRow(p, "Change folder", () => { using (var d = new FolderBrowserDialog { Description = "Where should the new files go?" }) if (d.ShowDialog(this) == DialogResult.OK) { sqFolder = d.SelectedPath; SqueezeState(); } });
            Head(p, "Ask AI (optional)"); y = p.Y; sqWish = Add(p, new TextBox { MaxLength = 500, AccessibleName = "What you want" }, 28, 8, L, 450); sqAsk = SmallButton(p, "Ask", 468, y - 2, 120, AskSqueeze);
            sqWish.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter && sqAsk.Enabled) { e.SuppressKeyPress = true; AskSqueeze(); } };
            sqAiNote = Add(p, new Label { Tag = "soft", AutoEllipsis = true }, 42, 0, 2, 586);
            p.Missing = () => sqFiles.Items.Count == 0 ? "Add the files you want to compress." : sqMode.SelectedIndex == 3 && !sqFiles.Items.Cast<string>().Any(Squeeze.IsArchive) ? "Add a zip, 7z, rar or other archive." : null;
            p.Prepare = () =>
            {
                var j = new SqueezeJob { Files = sqFiles.Items.Cast<string>().ToList(), Mode = (SqueezeMode)sqMode.SelectedIndex, Quality = (Quality)sqHow.SelectedIndex, TargetMB = (int)sqMB.Value, Height = new[] { 0, 1080, 720, 480 }[sqHeight.SelectedIndex], H265 = sqCodec.SelectedIndex == 1, Gpu = sqGpu.Checked, Folder = sqFolder };
                if ((j.Mode == SqueezeMode.Zip || j.Mode == SqueezeMode.SevenZip) && sqLock.Checked && (j.Password = Ask.Password(this, true)) == null) return null;
                if (j.Password != null && Squeeze.PasswordProblem(j.Mode, j.Password) != null) { Tell(Squeeze.PasswordProblem(j.Mode, j.Password)); return null; }
                return (pr, c) => Squeezed(j, Squeeze.Run(j, pr, c, why => { string pw = null; Invoke((Action)(() => pw = Ask.Password(this, false, why))); return pw; }));
            };
            SqueezeState(); AiState();
        }
        Outcome Squeezed(SqueezeJob j, SqueezeResult r)
        {
            var o = new Outcome { Ok = r.Bad.Count == 0 }; var notes = r.Bad.Concat(r.Skipped.Take(3)).ToList(); if (r.Skipped.Count > 3) notes.Add("and " + (r.Skipped.Count - 3) + " more left alone");
            if (r.Made == 0) { o.Head = r.Bad.Count > 0 ? "It didn't work" : "Nothing needed doing"; o.More = string.Join(". ", notes.ToArray()); return o; }
            string where = r.Out.Count == 1 ? "Saved as " + Path.GetFileName(r.Out[0]) + "." : "Saved " + r.Out.Count + " files."; bool smaller = r.After < r.Before;
            o.Head = j.Mode == SqueezeMode.Extract ? "Extracted " + StickTwin.Text.Size(r.After) : "Done. " + StickTwin.Text.Size(r.Before) + " became " + StickTwin.Text.Size(r.After) + (smaller && r.Before > 0 ? ", " + (int)Math.Round(100 - 100.0 * r.After / r.Before) + "% smaller." : ".");
            if (r.Bad.Count > 0) o.Head = "Finished, but some files had problems"; o.More = where + (j.Mode != SqueezeMode.Extract && j.Mode != SqueezeMode.Smaller && r.After > r.Before * 0.95 ? " These files don't pack well. For videos and photos, use the first choice instead." : "") + (notes.Count > 0 ? " " + string.Join(". ", notes.ToArray()) + "." : "");
            string show = r.Out[0]; BeginInvoke((Action)(() => { try { if (squeeze != null && squeeze.Go) System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + show + "\""); } catch (Exception) { } })); return o;
        }
        void AddSqueeze(IEnumerable<string> f) { foreach (var x in f) if ((File.Exists(x) || Directory.Exists(x)) && !sqFiles.Items.Contains(x)) sqFiles.Items.Add(x); SqueezeState(); }
        void SqueezeState()
        {
            if (sqTo == null || sqLock == null) return; int m = sqMode.SelectedIndex; sqHeight.Visible = sqCodec.Visible = sqGpu.Visible = m == 0; sqLock.Visible = m == 1 || m == 2; sqHow.Visible = m != 3; sqMB.Visible = sqMBText.Visible = m == 0 && sqHow.SelectedIndex == 3;
            if (m != 0 && sqHow.SelectedIndex == 3) sqHow.SelectedIndex = 1; pages.First(x => x.Name == "Compress").Action = m == 3 ? "Extract" : "Compress"; sqTo.Text = sqFolder ?? (m == 3 ? "A new folder next to each archive" : "Next to the original files"); sqRemove.Enabled = sqFiles.Items.Count > 0; Sync();
        }
        void AiState() { if (sqAsk == null) return; sqAsk.Enabled = sqWish.Enabled = settings.Ai; sqAiNote.Text = settings.Ai ? "Say what you want, like “small enough for Discord”. The AI on this PC picks the settings above, and you check them before you start." : "Turn on LM Studio in Settings to ask in your own words, like “small enough for Discord”."; }
        async void AskSqueeze()
        {
            if (running != null) return; string server = settings.AiServer ?? LocalAi.Default, wish = sqWish.Text; var files = sqFiles.Items.Cast<string>().Select(f => Path.GetFileName(f) + (Directory.Exists(f) ? " (folder)" : File.Exists(f) ? " (" + StickTwin.Text.Size(new FileInfo(f).Length) + ")" : "")).ToList(); Log.Click("Asked the AI"); sqAsk.Enabled = false; sqAiNote.Text = "Thinking… The first answer can take a while if the model has to load.";
            try
            {
                var a = await Task.Run(() => LocalAi.Advise(server, wish, files)); if (IsDisposed) return;
                sqMode.SelectedIndex = (int)a.Mode; if (a.Mode != SqueezeMode.Extract) sqHow.SelectedIndex = a.Mode != SqueezeMode.Smaller && a.Quality == Quality.Fit ? 1 : (int)a.Quality; sqMB.Value = a.Quality == Quality.Fit ? a.SizeMB : sqMB.Value; sqHeight.SelectedIndex = Array.IndexOf(new[] { 0, 1080, 720, 480 }, a.Height); sqCodec.SelectedIndex = a.H265 ? 1 : 0; AiState(); sqAiNote.Text = "AI: " + a.Reply;
            }
            catch (Exception e) { if (IsDisposed) return; Log.Error("Asking the AI", e); AiState(); sqAiNote.Text = e.Message; }
        }
        void StartSqueeze() { AddSqueeze(squeeze.Files); sqMode.SelectedIndex = (int)squeeze.Mode; if (squeeze.Mode == SqueezeMode.Smaller && sqFiles.Items.Count > 0 && !sqFiles.Items.Cast<string>().Any(f => Directory.Exists(f) || Squeeze.IsMedia(f))) sqMode.SelectedIndex = 1; if (squeeze.Mode == SqueezeMode.SevenZip) sqHow.SelectedIndex = 2; if (squeeze.Go) Begin(); }

        void BuildFormat()
        {
            var p = NewPage("Format", "Format or repair a USB", "Turns any USB back into a normal empty one: full, broken, start-up or half-copied. Everything on it is erased.", "Format");
            Head(p, "USB to erase", true); formatDrive = Pick(p);
            Head(p, "Format"); system = Add(p, new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat }, 30, 12);
            system.Items.AddRange(new object[] { "exFAT – best for most sticks, any file size", "FAT32 – for TVs, cars and consoles, files up to 4 GB", "NTFS – for Windows PCs only" }); system.SelectedIndex = 0;
            Head(p, "Name (optional)"); label = Add(p, new TextBox { MaxLength = 11 }, 28, 12, L, 200); External(p);
            p.Missing = () => formatDrive.Drive == null ? (formatDrive.Items.Count > 0 ? "Pick" : "Plug in") + " the USB you want to format." : null;
            p.Prepare = () =>
            {
                var d = formatDrive.Drive; string fs = new[] { "exFAT", "FAT32", "NTFS" }[system.SelectedIndex], n = label.Text; if (!Erase(new List<UsbDrive> { d })) return null;
                return (pr, c) => { pr.Report(new Progress { Phase = "Formatting" }); drives.Format(d, fs, n); return new Outcome { Head = "Done. The USB is empty and ready to use.", More = "Formatted as " + fs + "." }; };
            };
        }

        void BuildHealth()
        {
            var p = NewPage("Health test", "Test a USB", "Finds worn-out spots and fake sticks that claim more space than they have.", "Test");
            Head(p, "USB to test"); healthDrive = Pick(p);
            Head(p, "Kind of test"); var read = Radio(p, "Read check: reads every spot. Your files stay.", true); var quick = Radio(p, "Quick size check: spots fake sticks in a few minutes. Erases everything."); var full = Radio(p, "Full test: writes and reads every spot, the most thorough. Erases everything.");
            p.Y += 6; Add(p, new Label { Tag = "soft", Text = "After a test that erases, a good stick is formatted so you can use it right away." }, 24); External(p);
            p.Missing = () => healthDrive.Drive == null ? (healthDrive.Items.Count > 0 ? "Pick" : "Plug in") + " the USB you want to test." : null;
            p.Prepare = () =>
            {
                var d = healthDrive.Drive; var m = read.Checked ? HealthMode.Read : quick.Checked ? HealthMode.Quick : HealthMode.Full;
                if (m != HealthMode.Read && !Erase(new List<UsbDrive> { d })) return null;
                return (pr, c) => Health(d, m, pr, c);
            };
        }
        Outcome Health(UsbDrive d, HealthMode m, IProgress<Progress> pr, CancellationToken c)
        {
            HealthResult r;
            if (m == HealthMode.Read)
            {
                bool busy; using (var s = drives.OpenSource(d, out busy)) { var raw = s as RawDisk; if (raw != null) raw.MaxBad = 200000; r = HealthTest.Read(s, pr, c); }
                return r.Passed ? new Outcome { Head = "Every spot can be read", More = "This doesn't rule out a fake size. Use the quick size check for that." }
                    : new Outcome { Ok = false, Head = "Some spots can't be read", More = StickTwin.Text.Size(r.Bad) + " is damaged. Copy your files off it soon and stop using it." };
            }
            using (var t = drives.OpenTarget(d)) r = HealthTest.Write(t, m == HealthMode.Full, pr, c);
            if (r.Fake) return new Outcome { Ok = false, Head = "This USB isn't the size it claims", More = "It says " + StickTwin.Text.Size(d.Size) + ", but only about " + StickTwin.Text.Size(r.RealSize) + " works. It's fake or failing. Don't trust it with files." };
            if (!r.Passed) return new Outcome { Ok = false, Head = "This USB has bad spots", More = StickTwin.Text.Size(r.Bad) + " didn't hold its data. Don't trust it with files." };
            string after = ""; try { drives.Format(d, d.Size < 32000000000 ? "FAT32" : "exFAT", ""); after = " It's been formatted and is ready to use."; } catch (CloneException) { after = " Use Format to set it up again."; }
            return new Outcome { Head = m == HealthMode.Full ? "Passed. Every spot works." : "Passed. The size is real.", More = "It has the full " + StickTwin.Text.Size(d.Size) + "." + after };
        }

        void BuildSpeed()
        {
            var p = NewPage("Speed test", "Test a USB's speed", "Measures how fast the USB reads and writes. It uses one temporary file and doesn't touch yours.", "Test speed");
            Head(p, "USB to test"); speedDrive = Pick(p); External(p); p.Y += 8;
            speedText = Add(p, new Label { Font = new Font("Segoe UI", 11f) }, 200);
            p.Missing = () => speedDrive.Drive == null ? "Plug in the USB you want to test." : null;
            p.Prepare = () =>
            {
                var d = speedDrive.Drive; speedText.Text = "";
                return (pr, c) =>
                {
                    string f = drives.Folder(d); if (f == null) throw new CloneException("Windows can't open this USB, so there's nowhere to put the test file. Format it first.");
                    var r = SpeedTest.Run(f, new DriveInfo(f).AvailableFreeSpace, pr, c);
                    string line = "Read " + SpeedResult.Rate(r.Read) + ", write " + SpeedResult.Rate(r.Write);
                    BeginInvoke((Action)(() => speedText.Text = Speed(r)));
                    return new Outcome { Head = line, More = r.Verdict() };
                };
            };
        }
        static string Speed(SpeedResult r)
        {
            return "Big files\n    Read:  " + SpeedResult.Rate(r.Read) + "\n    Write:  " + SpeedResult.Rate(r.Write) + "\n\nSmall files (4 KB, random)\n    Read:  " + SpeedResult.Rate(r.SmallRead) + "  (" + (r.SmallRead / 4096).ToString("N0") + " a second)\n    Write:  " + SpeedResult.Rate(r.SmallWrite) + "  (" + (r.SmallWrite / 4096).ToString("N0") + " a second)";
        }

        void BuildAuto()
        {
            var p = NewPage("Auto backup", "Back up when plugged in", "Pick a USB once, and StickTwin backs it up every time you plug it in. It has to be running, but it can wait in the corner near the clock.", null);
            Head(p, "USB"); autoDrive = Pick(p); Head(p, "Save backups in"); autoLabel = FileRow(p, "Choose folder", () => { using (var d = new FolderBrowserDialog { Description = "Where should the backups go?" }) if (d.ShowDialog(this) == DialogResult.OK) { autoFolder = d.SelectedPath; Sync(); } });
            int y = p.Y; p.Body.Controls.Add(new Label { Text = "Backups to keep", Location = new Point(2, y + 4), Size = new Size(120, 24) });
            keep = new NumericUpDown { Minimum = 1, Maximum = 50, Value = 3, Location = new Point(126, y + 2), Size = new Size(60, 26), AccessibleName = "Backups to keep" }; p.Body.Controls.Add(keep);
            autoAdd = SmallButton(p, "Turn on for this USB", 418, y, 170, AddAuto); p.Y += 40; autoChanges = Check(p, "Only save what changed (repeat backups take hardly any space)", true); p.Y += 4;
            Head(p, "Turned on for"); y = p.Y; autoList = Add(p, new ListBox { IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle }, 72, 6, L, 450);
            autoRemove = SmallButton(p, "Turn off", 468, y, 120, () => { int i = autoList.SelectedIndex; if (i < 0) return; settings.Auto.RemoveAt(i); settings.Save(); TrayState(); ShowAuto(); Say("Turned off", "Backups already made were kept.", Theme.Ink); });
            autoList.SelectedIndexChanged += (s, e) => autoRemove.Enabled = autoList.SelectedIndex >= 0;
            bool can = Startup.Allowed(exe); startUp = Check(p, "Start with Windows, in the background"); startUp.Enabled = can;
            if (!can) startUp.Text += " (needs the installed version)";
            startUp.Click += (s, e) => { try { if (!Startup.Set(exe, startUp.Checked)) { startUp.Checked = !startUp.Checked; Tell("Windows didn't accept the change."); } } catch (Exception x) { startUp.Checked = !startUp.Checked; Tell("That didn't work: " + x.Message); } };
        }
        Button autoAdd, autoRemove; CheckBox startUp;
        void AddAuto()
        {
            var d = autoDrive.Drive; if (d == null || autoFolder == null || OnSameDrive(Path.Combine(autoFolder, "x"), new[] { d })) return;
            settings.Auto.RemoveAll(a => a.Key == d.Key); var n = new AutoBackup { Key = d.Key, Name = d.Name, Folder = autoFolder, Keep = (int)keep.Value, Changes = autoChanges.Checked }; settings.Auto.Add(n); settings.Save();
            TrayState(); ShowAuto(); Say("Turned on for " + d.Name, "The first backup is starting now.", Theme.Ink); due.Enqueue(n); NextAuto();
        }
        void ShowAuto()
        {
            autoList.Items.Clear(); foreach (var a in settings.Auto) autoList.Items.Add(a.Name + " → " + a.Folder + "  (keeps " + a.Keep + (a.Last == default(DateTime) ? "" : ", last " + a.Last.ToString("g")) + ")"); autoRemove.Enabled = false;
        }
        void NextAuto()
        {
            if (running != null || updating || due.Count == 0) return;
            var a = due.Dequeue(); var d = found.FirstOrDefault(x => x.Key == a.Key); if (d == null || !settings.Auto.Contains(a)) { NextAuto(); return; }
            var ignore = RunJob("Auto backup", (pr, c) =>
            {
                Directory.CreateDirectory(a.Folder); string f = AutoRules.NewFile(a, DateTime.Now);
                var r = Job.Run(drives, new JobSpec { Mode = Mode.Save, From = d, File = f, Compress = true, Changes = a.Changes, Options = new CloneOptions { UsedOnly = true } }, pr, c);
                Invoke((Action)(() => { AutoRules.Finished(a, f, DateTime.Now); settings.Save(); ShowAuto(); }));
                return new Outcome { Ok = r.BadSectors == 0, Head = "Backed up " + d.Name, More = r.BadSectors > 0 ? r.BadSectors + " damaged sectors couldn't be read." : "Saved as " + Path.GetFileName(f) + "." };
            });
        }

        void BuildHistory()
        {
            var p = NewPage("History", "History", "What StickTwin has done on this PC or, for a portable copy, from this folder.", null);
            history = Add(p, new ListView { View = View.Details, FullRowSelect = true, BorderStyle = BorderStyle.FixedSingle, ShowItemToolTips = true }, 340);
            history.Columns.Add("When", 130); history.Columns.Add("What", 100); history.Columns.Add("Result", 330);
            SmallButton(p, "Clear history", L, p.Y, 120, () => { settings.History.Clear(); settings.Save(); ShowHistory(); });
        }
        void ShowHistory()
        {
            history.BeginUpdate(); history.Items.Clear();
            foreach (var h in settings.History) history.Items.Add(new ListViewItem(new[] { h.When.ToString("g"), h.What, h.Detail }) { ForeColor = h.Ok ? Theme.Ink : Theme.Danger, ToolTipText = h.Detail });
            history.EndUpdate();
        }

        void BuildSettings()
        {
            var p = NewPage("Settings", "Settings", "Changes are saved right away.", null);
            var dark = Check(p, "Dark theme", Theme.Dark); dark.CheckedChanged += (s, e) => { settings.Dark = dark.Checked; settings.Save(); Theme.Dark = dark.Checked; Theme.TitleBar(this); Paint_(); };
            var sound = Check(p, "Play a sound and show a message when a job finishes", !settings.Quiet); sound.CheckedChanged += (s, e) => { settings.Quiet = !sound.Checked; settings.Save(); };
            var menu = Check(p, "Add StickTwin to the right-click menu, for compressing and extracting", !test && ShellMenu.IsOn);
            menu.Click += (s, e) => { try { ShellMenu.Set(exe, menu.Checked); Say(menu.Checked ? "Added to the right-click menu" : "Removed from the right-click menu", menu.Checked ? "On Windows 11, right-click a file and choose Show more options to see it." : "", Theme.Ink); } catch (Exception x) { menu.Checked = !menu.Checked; Log.Error("Right-click menu", x); Tell("That didn't work: " + x.Message); } };
            int ay = p.Y; var ai = Check(p, "Use AI from LM Studio at this address:", settings.Ai); ai.Width = 290; ai.CheckedChanged += (s, e) => { settings.Ai = ai.Checked; settings.Save(); AiState(); };
            var at = new TextBox { Text = settings.AiServer ?? LocalAi.Default, Location = new Point(300, ay), Size = new Size(160, 26), AccessibleName = "LM Studio address" }; p.Body.Controls.Add(at); at.TextChanged += (s, e) => { settings.AiServer = at.Text.Trim() == "" ? null : at.Text.Trim(); }; at.Leave += (s, e) => settings.Save();
            SmallButton(p, "Test", 468, ay - 3, 120, async () => { string server = at.Text.Trim(); Say("Looking for LM Studio…", "", Theme.Ink); try { string m = await Task.Run(() => LocalAi.FindModel(server)); Say("LM Studio is ready", "Model: " + m, Theme.Good); } catch (Exception x) { Log.Error("LM Studio", x); Say("LM Studio isn't ready", x.Message, Theme.Danger); } });
            p.Y += 10; Head(p, "Eject a USB"); int y = p.Y; ejectDrive = Pick(p, 450);
            SmallButton(p, "Eject", 468, y, 120, () =>
            {
                var d = ejectDrive.Drive; if (d == null || running != null) return; Cursor = Cursors.WaitCursor; string why;
                Log.Click("Pressed: Eject " + d);
                try { why = drives.Eject(d); } catch (CloneException x) { why = x.Message; } finally { Cursor = Cursors.Default; }
                Say(why == null ? "You can unplug " + d.Name + " now" : "Couldn't eject it", why ?? "", why == null ? Theme.Good : Theme.Danger);
            });
            p.Y += 14; Head(p, "Log for Claude");
            var log = Check(p, "Keep a log of everything StickTwin does", !settings.NoLog);
            Add(p, new Label { Tag = "soft", Text = "If something fails, save the log and send it to Claude in your chat. It stays on this PC until you do. It lists your drives and file names, but never passwords." }, 44);
            y = p.Y; SmallButton(p, "Save log for Claude", L, y, 160, SaveLog); SmallButton(p, "Copy last log", 172, y, 120, CopyLog);
            SmallButton(p, "Open folder", 300, y, 120, () => { try { Directory.CreateDirectory(Log.Folder); System.Diagnostics.Process.Start("explorer.exe", "\"" + Log.Folder + "\""); } catch (Exception e) { Tell("The folder couldn't be opened: " + e.Message); } });
            SmallButton(p, "Delete logs", 468, y, 120, () => { if (!Yes("Delete all of StickTwin's logs?", "Delete logs?")) return; Log.DeleteAll(); Say("Logs deleted", "", Theme.Ink); });
            log.Click += (s, e) =>
            {
                if (log.Checked && !Log.Start(Program.About)) { log.Checked = false; Tell("The log couldn't be saved in this folder: " + Log.Folder); }
                if (!log.Checked) { Log.Click("Log turned off"); Log.Stop(); }
                settings.NoLog = !log.Checked; settings.Save(); Say(log.Checked ? "Log is on" : "Log is off", log.Checked ? "" : "Logs already saved are still there until you delete them.", Theme.Ink);
            };
        }
        Picker ejectDrive;

        string LogExtra()
        {
            var b = new System.Text.StringBuilder(Program.About + "\nLog is " + (Log.On ? "on" : "OFF, so the newest problem may be missing") + "\n\nHistory, newest first:");
            foreach (var h in settings.History.Take(20)) b.Append("\n  " + h.When.ToString("yyyy-MM-dd HH:mm") + "  " + (h.Ok ? "ok    " : "FAILED") + "  " + h.What + ": " + h.Detail);
            foreach (var a in settings.Auto) b.Append("\nAuto backup: " + a.Name + " to " + a.Folder + ", keeps " + a.Keep + ", last " + a.Last.ToString("yyyy-MM-dd HH:mm"));
            return b.ToString();
        }
        void SaveLog()
        {
            using (var d = new SaveFileDialog { Title = "Save the log", FileName = "StickTwin log for Claude.txt", Filter = "Text file|*.txt", InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try { File.WriteAllText(d.FileName, Log.Bundle(LogExtra(), 1500000), new System.Text.UTF8Encoding(true)); Say("Log saved", "Attach “" + Path.GetFileName(d.FileName) + "” to your chat with Claude and say what went wrong.", Theme.Good); }
                catch (Exception e) { Tell("The log couldn't be saved: " + e.Message); }
            }
        }
        void CopyLog()
        {
            try { Clipboard.SetText(Log.Bundle(LogExtra(), 60000, 1)); Say("Log copied", "Paste it into your chat with Claude and say what went wrong.", Theme.Good); }
            catch (Exception e) { Tell("The log couldn't be copied: " + e.Message); }
        }

        // ---------------------------------------------------------------- state
        void Paint_() { Theme.Apply(this); foreach (var b in pages.SelectMany(p => p.Body.Controls.OfType<Label>()).Where(x => x.Tag as string == "danger")) b.ForeColor = Theme.Danger; if (page != null) { NavColours(); ShowHistory(); Sync(); } }
        void NavColours()
        {
            for (int i = 0; i < nav.Count; i++) { bool on = pages[i] == page; nav[i].BackColor = on ? Theme.Accent : Theme.Side; nav[i].ForeColor = on ? Color.White : Theme.Ink; }
            foreach (var h in heads) { h.BackColor = Theme.Side; h.ForeColor = Theme.Soft; }
        }
        void ShowPage(Page p)
        {
            if (running != null || updating) return;
            if (page != p) Log.Click("Opened page: " + p.Name); page = p; openSection = p.Section; PlaceNav(); foreach (var x in pages) x.Body.Visible = x == p; NavColours(); if (p.Name == "Uninstall") LoadApps(); if (p.Name == "Watch folder") ShowWatch(); if (p.Name == "Ask Stix") { StixState(); if (settings.Stix == true) { ask.Focus(); if (settings.StixSpeaks && !settings.StixWindows && !test && !Voice.Ready) BeginInvoke((Action)(() => AddStix(true))); } } else Quiet();
            if (p.Name == "History") ShowHistory();
            if (p.Name == "Multi-boot") ShowMulti();
            if (p.Name == "Mount") ShowMounts();
            if (p.Name == "Auto backup") { ShowAuto(); if (startUp.Enabled) startUp.Checked = Startup.IsOn; }
            Say("", "", Theme.Ink); bar.Value = 0; Sync();
        }

        void Reload()
        {
            bool first = present == null;
            try { found = drives.List(); }
            catch (Exception e) { found = new List<UsbDrive>(); Log.Error("Couldn't list drives", e); Say("Couldn't list drives", e.Message, Theme.Danger); return; }
            Fill();
            var now = new HashSet<string>(found.Select(d => d.Key));
            foreach (var a in settings.Auto) if (now.Contains(a.Key) && (first || !present.Contains(a.Key)) && AutoRules.Due(a, first, DateTime.Now) && !due.Contains(a)) { due.Enqueue(a); Log.Info("Auto backup due for " + a.Name); }
            present = now; NextAuto();
        }

        bool filling;
        void Fill()
        {
            if (filling) return; filling = true;
            var shown = found.Where(d => d.Removable || big).ToList();
            foreach (var c in pickers)
            {
                var was = c.Drive; c.BeginUpdate(); c.Items.Clear(); foreach (var d in shown) c.Items.Add(d);
                int k = was == null ? -1 : shown.FindIndex(d => d.SameAs(was));
                // Only pre-pick where nothing gets erased. A drive to erase is always the person's own choice.
                if (k < 0 && c != diffB && c != multiDrive && c != formatDrive && c != healthDrive && c != ejectDrive && shown.Count > 0) k = 0;
                c.SelectedIndex = k; c.EndUpdate();
            }
            foreach (var l in lists)
            {
                var was = Ticked(l); l.BeginUpdate(); l.Items.Clear();
                foreach (var d in shown) if (l != cloneTo || cloneFrom.Drive == null || d.Number != cloneFrom.Drive.Number) l.Items.Add(d, was.Any(x => x.SameAs(d)));
                l.EndUpdate();
            }
            filling = false; if (page != null && page.Name == "Mount") ShowMounts(); if (page != null && page.Name == "Multi-boot") ShowMulti(); Sync();
        }

        void Sync()
        {
            if (page == null || start == null) return;
            bool busy = running != null || updating; string miss = page.Missing();
            writeFile.Text = imageIn ?? "No file chosen"; saveFile.Text = imageOut ?? "No file chosen"; openLabel.Text = openFile ?? "No file chosen"; lostFile.Text = lostImage ?? "No file chosen"; lostDrive.Enabled = lostUsb.Checked; findFolder.Text = settings.FindIn ?? "No folder chosen"; autoLabel.Text = autoFolder ?? "No folder chosen"; getLabel.Text = getFolder; mountIso.Enabled = !busy; autoAdd.Enabled = autoDrive.Drive != null && autoFolder != null;
            hint.Text = updating ? "Updating StickTwin…" : busy ? page.Section == "Files" || page.Name == "Uninstall" ? "Working…" : "Leave the drives plugged in." : page.Action == null ? "" : miss ?? "Ready.";
            page.Body.Enabled = !busy; update.Enabled = !busy; start.Visible = page.Action != null || running != null;
            start.Enabled = running != null || (!updating && miss == null); start.Text = running != null ? "Cancel" : page.Action;
            bool solid = !busy && miss == null; start.BackColor = solid ? Theme.Accent : Theme.Card; start.ForeColor = solid ? Color.White : Theme.Ink; start.FlatAppearance.BorderColor = solid ? Theme.Accent : Theme.Line;
        }
        /// <summary>Slides the button in and out of the window. A control that starts hidden wasn't always drawn when first shown.</summary>
        void OfferLog(bool on, bool failed = false)
        {
            bool ai = failed && settings.Ai && squeeze == null; explain.Left = ai ? bar.Right - explain.Width : -5000; explain.TabStop = ai; detail.Width = (ai ? explain.Left - 8 : bar.Right) - detail.Left; if (ai) { explain.BringToFront(); explain.Refresh(); }
            logLink.Left = on ? bar.Right - logLink.Width : -5000; logLink.TabStop = on; if (on) { logLink.BringToFront(); logLink.Refresh(); }
        }
        void Say(string s, string d, Color c) { OfferLog(false); status.Text = s; status.ForeColor = c; detail.Text = d; }
        void Tell(string s) { Log.Info("Told: " + s); MessageBox.Show(this, s, "StickTwin", MessageBoxButtons.OK, MessageBoxIcon.Information); }
        bool Yes(string s, string title) { bool y = MessageBox.Show(this, s, title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes; Log.Click("Asked: " + title + " -> " + (y ? "yes" : "no")); return y; }
        bool OnSameDrive(string file, IEnumerable<UsbDrive> d)
        {
            var on = drives.DisksOf(Path.GetDirectoryName(Path.GetFullPath(file))); if (!d.Any(x => on.Contains(x.Number))) return false;
            Tell("That file is on the same USB. Keep it on a different drive."); return true;
        }
        bool Erase(List<UsbDrive> d, string before = "")
        {
            string s = before + (d.Count == 1 ? "Everything on this drive will be permanently erased:\n\n" : "Everything on these " + d.Count + " drives will be permanently erased:\n\n") + string.Join("\n", d.Select(x => x.ToString()).ToArray());
            if (d.Any(x => !x.Removable)) s += "\n\nWatch out: " + (d.Count == 1 ? "this is" : "this includes") + " an external hard drive or SSD, not just small sticks.";
            return Yes(s + "\n\nErase and continue?", d.Count == 1 ? "Erase this drive?" : "Erase these drives?");
        }

        Outcome Copied(CloneResult r, JobSpec j, bool eject)
        {
            var bad = r.Dests.Where(d => d.Error != null).ToList(); int good = r.Dests.Count - bad.Count;
            var o = new Outcome { More = "Copied " + StickTwin.Text.Size(r.Bytes) + " in " + StickTwin.Text.Time(r.Elapsed) + "." };
            string many = j.To.Count > 1 ? "All " + j.To.Count + " copies are done" : "Done"; o.Head = many + (j.Options.Verify ? j.To.Count > 1 ? " and match the original." : ". The copy matches the original." : ".");
            var notes = r.Dests.Where(d => d.Error == null && d.GrowNote != null).Select(d => d.GrowNote).Distinct().ToList(); if (notes.Count > 0) o.More += " " + notes[0];
            if (j.Changes) o.More = "Saved as " + Path.GetFileName(j.File) + ". " + StickTwin.Text.Size(j.Fresh) + " was new, and " + StickTwin.Text.Size(j.Same) + " was already saved."; if (j.Mode == Mode.Save && settings.FindIn == null) { settings.FindIn = Path.GetDirectoryName(j.File); BeginInvoke((Action)Sync); }
            if (r.BadSectors > 0) { o.Ok = false; o.Head = "Finished, but part of the source couldn't be read"; o.More = r.BadSectors + " damaged sectors were filled with zeros, so some files may be broken."; }
            else if (bad.Count > 0) { o.Ok = false; o.Head = good + " of " + r.Dests.Count + " copies worked"; o.More = string.Join("\n", bad.Select(d => d.Name + ": " + d.Error).ToArray()); }
            else if (r.InUse) o.More += " The source was in use, so any file being changed may be incomplete.";
            if (eject)
            {
                int stuck = 0; for (int i = 0; i < j.To.Count; i++) if (r.Dests[i].Error == null) try { if (drives.Eject(j.To[i]) != null) stuck++; } catch (CloneException) { stuck++; }
                o.More += stuck == 0 ? " You can unplug " + (good == 1 ? "it" : "them") + " now." : " Some couldn't be ejected, so use Eject in Settings before unplugging.";
            }
            else if (j.Mode == Mode.Clone && o.Ok) o.More += " Unplug the original before using a copy on this PC.";
            return o;
        }

        async void Begin()
        {
            if (page.Action == null || page.Missing() != null) return; Log.Click("Pressed: " + page.Action + " on " + page.Name);
            Func<IProgress<Progress>, CancellationToken, Outcome> work;
            try { work = page.Prepare(); } catch (Exception e) { Log.Error("Couldn't start", e); Say("Couldn't start", e.Message, Theme.Danger); lastJob = page.Name; lastProblem = e.Message; OfferLog(Log.On, true); return; }
            if (work != null) { await RunJob(page.Name, work); if (!IsDisposed && page.Name == "Multi-boot") ShowMulti(); if (!IsDisposed && page.Name == "Uninstall") LoadApps(); }
        }

        internal async Task RunJob(string what, Func<IProgress<Progress>, CancellationToken, Outcome> work)
        {
            running = new CancellationTokenSource(); var token = running.Token; Sync(); Say("Getting ready…", "", Theme.Ink); bar.Value = 0;
            if (!Visible) tray.ShowBalloonTip(3000, "StickTwin", what + " is starting", ToolTipIcon.Info);
            var progress = new LoggedProgress(new Progress<Progress>(ShowProgress)); drives.KeepAwake(true); Outcome o; bool stopped = false;
            var began = DateTime.Now; Log.Info("----- " + what + " started -----");
            try { o = await Task.Run(() => work(progress, token)); }
            catch (OperationCanceledException) { stopped = true; o = new Outcome { Ok = false, Head = "Cancelled", More = page.Name == "Back up" || what == "Auto backup" || what == "Compress" || what == "Speed test" || what == "Open a backup" || what == "Recover files" || what == "Compare" || what == "Find in backups" || what == "Video" || what == "Uninstall" ? what == "Uninstall" ? "The program may be partly removed. Run it again to finish." : what == "Compress" ? "Your original files weren't changed." : "Nothing on the USB changed." : "A USB being erased may be blank or incomplete. Use Format to fix it, or start again." }; }
            catch (Exception e) { Log.Error(what + " failed", e); o = new Outcome { Ok = false, Head = "It didn't work", More = e.Message }; }
            Log.Info("----- " + what + " " + (stopped ? "cancelled" : o.Ok ? "finished" : "FAILED") + " after " + (int)(DateTime.Now - began).TotalSeconds + " s -----\n" + o.Head + "\n" + o.More);
            if (!o.Ok && !stopped) await Task.Run(() => Log.WindowsEvents(began));
            drives.KeepAwake(false); running.Dispose(); running = null;
            if (IsDisposed) return;
            if (!o.Quiet) settings.Note(what, o.Head + (o.More == "" ? "" : " " + o.More.Replace("\n", " ")), o.Ok);
            if (closeWhenDone) { exiting = true; Close(); return; }
            if (squeeze == null) { settle.Stop(); settle.Start(); } Sync(); bar.Value = o.Ok && !o.Quiet ? 1 : 0; Say(o.Head, o.More, o.Ok ? Theme.Good : stopped ? Theme.Ink : Theme.Danger); lastJob = what; lastProblem = o.Head + ". " + o.More; OfferLog(!o.Ok && !stopped && Log.On, !o.Ok && !stopped);
            if (!settings.Quiet && !o.Quiet && !stopped)
            {
                (o.Ok ? System.Media.SystemSounds.Asterisk : System.Media.SystemSounds.Hand).Play();
                if (ActiveForm != this) { tray.Visible = true; tray.ShowBalloonTip(5000, o.Head, o.More == "" ? " " : o.More, o.Ok ? ToolTipIcon.Info : ToolTipIcon.Warning); }
            }
            NextAuto();
        }

        void ShowProgress(Progress p)
        {
            if (!updating && (running == null || running.IsCancellationRequested)) return;
            double f = p.Total > 0 ? (double)p.Done / p.Total : 0; bar.Value = f; bool bytes = p.Total > 0 && !p.Plain && p.Phase != "Testing speed" && !p.Phase.Contains("test data") && p.Phase != "Reading it back";
            Say(p.Phase + (p.Total > 0 ? "  " + (int)(f * 100) + "%" : "…"), (bytes ? StickTwin.Text.Size(p.Done) + " of " + StickTwin.Text.Size(p.Total) + (p.BytesPerSecond > 0 ? "  ·  " + StickTwin.Text.Size((long)p.BytesPerSecond) + "/s" : "") : "")
                + (p.Left.HasValue && p.Phase != "Testing speed" ? (bytes ? "  ·  " : "") + "about " + StickTwin.Text.Time(p.Left.Value) + " left" : ""), Theme.Ink);
        }

        bool AskCancel()
        {
            if (!Yes("Stop now? If a USB is being written, it will be left blank or incomplete.", "Stop?")) return false;
            if (running != null) { running.Cancel(); Say("Stopping…", "", Theme.Ink); }
            return true;
        }

        void OnClosingForm(object s, FormClosingEventArgs e)
        {
            if (squeeze == null && (settings.Auto.Count > 0 || Watching) && !exiting && !updating && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true; Hide();
                if (!settings.ToldTray) { settings.ToldTray = true; settings.Save(); tray.ShowBalloonTip(5000, "StickTwin is still running", "It's waiting for your USB or watched folder. Right-click this icon to exit.", ToolTipIcon.Info); }
                return;
            }
            if (watchStop != null && !updating) { e.Cancel = true; exiting = closeWatch = true; watchStop.Cancel(); return; }
            if (running == null) return;
            e.Cancel = true; if (e.CloseReason == CloseReason.WindowsShutDown) { running.Cancel(); closeWhenDone = true; return; }
            if (AskCancel()) { if (running == null) BeginInvoke((Action)Close); else closeWhenDone = true; } else exiting = false;
        }

        protected override void WndProc(ref Message m) { base.WndProc(ref m); if (m.Msg == WM_DEVICECHANGE && ready && squeeze == null) { settle.Stop(); settle.Start(); } }

        // ---------------------------------------------------------------- updates
        void ShowUpdateLink()
        {
            string v = "Version " + Updater.Current + (Install.IsInstalled(exe) ? "" : " portable") + "\n", link = available != null ? "Update to " + available.version : "Check for updates";
            update.Text = v + link; update.LinkArea = new LinkArea(v.Length, link.Length);
        }
        async void CheckForUpdate(bool asked)
        {
            if (asked) Say("Checking for updates…", "", Theme.Ink); string head, more = "";
            try
            {
                available = await Task.Run(() => updater.Check()); if (IsDisposed) return; ShowUpdateLink();
                head = available == null ? "You have the newest version." : "Version " + available.version + " is ready"; if (available != null) more = "Click “Update to " + available.version + "” at the bottom left to install it.";
            }
            catch (Exception e) { Log.Error("Couldn't check for updates", e); head = "Couldn't check for updates"; more = e.Message; available = null; if (!asked) return; }
            if (IsDisposed || running != null || updating) return;
            if (asked || (available != null && status.Text == "")) Say(head, more, Theme.Ink);
        }
        async void InstallUpdate()
        {
            if (running != null || updating) return;
            string notes = string.IsNullOrEmpty(available.notes) ? "" : "What's new: " + available.notes + "\n\n";
            if (MessageBox.Show(this, notes + "StickTwin will close and reopen as version " + available.version + ".", "Install the update?", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
            Log.Click("Installing update " + available.version); string fresh = exe + ".new"; updating = true; Sync(); var progress = new Progress<Progress>(ShowProgress);
            try
            {
                await Task.Run(() => updater.Download(available, fresh, progress)); if (IsDisposed) return;
                Updater.Swap(exe, fresh); System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--updated") { UseShellExecute = false }); Close();
            }
            catch (Exception e) { Log.Error("The update didn't install", e); if (IsDisposed) return; updating = false; Sync(); bar.Value = 0; Say("The update didn't install", e.Message, Theme.Danger); }
        }

        // ---------------------------------------------------------------- for the tests
        internal static void Testing() { test = true; }
        internal string TestName(int i) { return pages[i].Name; }
        internal int PageCount { get { return pages.Count; } }
        internal void TestPage(int i) { ShowPage(pages[i]); }
        internal void TestFill(List<UsbDrive> d) { installed = new[] { "7-Zip|26.03|Igor Pavlov", "Discord|1.0.9200|Discord Inc.", "Microsoft Edge|143.0.1|Microsoft Corporation", "Steam|2.10|Valve Corporation" }.Select(x => x.Split(new[] { '|' })).Select(x => new InstalledApp { Name = x[0], Version = x[1], Publisher = x[2], Key = x[0] }).ToList(); ShowApps(); found = d; Fill(); if (cloneTo.Items.Count > 0) cloneTo.SetItemChecked(0, true); imageOut = @"D:\Backups\usb-backup.img.gz"; speedText.Text = Speed(new SpeedResult { Read = 142e6, Write = 61e6, SmallRead = 9.1e6, SmallWrite = 2.3e6 }); Sync(); }
    }
}
