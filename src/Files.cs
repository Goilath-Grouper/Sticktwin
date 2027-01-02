// Pages for comparing two USBs, finding files in backups, trimming and joining videos, and the watched folder.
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
        ListView Table(Page p, string name, int h, params object[] columns)
        {
            var l = Add(p, new ListView { View = View.Details, FullRowSelect = true, HideSelection = false, BorderStyle = BorderStyle.FixedSingle, ShowItemToolTips = true, AccessibleName = name }, h, 10); for (int i = 0; i < columns.Length; i += 2) l.Columns.Add((string)columns[i], (int)columns[i + 1]); return l;
        }

        // ---------------------------------------------------------------- compare
        Picker diffA, diffB; ListView diffs;
        void BuildCompare()
        {
            var p = NewPage("Compare", "Compare two USBs", "Lists the files that are missing from one of them or aren't the same. Nothing is changed.", "Compare"); p.Y = 82;
            Head(p, "First USB"); diffA = Pick(p); Head(p, "Second USB"); diffB = Pick(p); var all = Check(p, "Read every file to be sure (slower)"); External(p); p.Y += 4;
            diffs = Table(p, "Differences", 168, "File", 300, "Difference", 180, "Size", 80); diffB.SelectedIndexChanged += (s, e) => Sync();
            p.Missing = () => diffA.Items.Count < 2 ? "Plug in both USBs." : diffA.Drive == null || diffB.Drive == null ? "Pick both USBs." : diffA.Drive.Number == diffB.Drive.Number ? "Pick two different USBs." : null;
            p.Prepare = () =>
            {
                UsbDrive a = diffA.Drive, b = diffB.Drive; bool read = all.Checked; diffs.Items.Clear();
                return (pr, c) =>
                {
                    string x = drives.Folder(a), y = drives.Folder(b); if (x == null || y == null) throw new CloneException("Windows can't open " + (x == null ? a : b) + ", so its files can't be compared."); int same; var bad = new List<string>(); var l = Compare.Run(x, y, read, bad, out same, pr, c);
                    BeginInvoke((Action)(() => { diffs.BeginUpdate(); diffs.Items.AddRange(l.Take(10000).Select(d => new ListViewItem(new[] { d.Path, d.Kind == 0 ? "Only on the first" : d.Kind == 1 ? "Only on the second" : "Different: " + d.What, StickTwin.Text.Size(d.Size) }) { ToolTipText = d.Path + (d.What == null ? "" : "\n" + d.What) }).ToArray()); diffs.EndUpdate(); }));
                    foreach (var d in l.Take(200)) Log.Info("Difference: " + d.Path + " (" + d.Kind + " " + d.What + ")"); string more = bad.Count == 0 ? "" : " " + bad.Count + " files or folders couldn't be read.";
                    if (l.Count == 0) return new Outcome { Ok = bad.Count == 0, Head = "They hold the same files", More = same.ToString("N0") + " files match" + (read ? ", down to the last byte." : " in name, size and date.") + more };
                    return new Outcome { Head = l.Count.ToString("N0") + (l.Count == 1 ? " difference" : " differences"), More = l.Count(d => d.Kind == 0) + " only on the first, " + l.Count(d => d.Kind == 1) + " only on the second, " + l.Count(d => d.Kind == 2) + " not the same. " + same.ToString("N0") + " files match." + more };
                };
            };
        }

        // ---------------------------------------------------------------- find in backups
        Label findFolder; TextBox findText; ListView hits; Button hitSave;
        void BuildFind()
        {
            var p = NewPage("Find in backups", "Find files in your backups", "Searches every backup in a folder by file name. Compressed backups made before this version are opened once, which takes a while. After that it's quick.", "Search");
            Head(p, "Look in"); findFolder = FileRow(p, "Choose folder", () => { using (var d = new FolderBrowserDialog { Description = "Which folder are your backups in?", SelectedPath = settings.FindIn ?? "" }) if (d.ShowDialog(this) == DialogResult.OK) { settings.FindIn = d.SelectedPath; settings.Save(); Sync(); } });
            Head(p, "Part of the name"); findText = Add(p, new TextBox { AccessibleName = "Part of the file's name" }, 28, 10); findText.TextChanged += (s, e) => Sync(); findText.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter && start.Enabled) { e.SuppressKeyPress = true; Begin(); } };
            hits = Table(p, "Files found", 186, "File", 250, "Size", 70, "Changed", 100, "Backup", 140); hitSave = SmallButton(p, "Save selected files…", L, p.Y, 170, SaveHits); hits.SelectedIndexChanged += (s, e) => hitSave.Enabled = hits.SelectedItems.Count > 0; hitSave.Enabled = false;
            p.Missing = () => settings.FindIn == null ? "Choose the folder your backups are in." : findText.Text.Trim() == "" ? "Type part of the file's name." : null;
            p.Prepare = () =>
            {
                string at = settings.FindIn, what = findText.Text.Trim(); hits.Items.Clear(); hitSave.Enabled = false;
                return (pr, c) =>
                {
                    if (!Directory.Exists(at)) throw new CloneException("That folder isn't there. If it's on a drive, plug it in."); int n; var bad = new List<string>(); var l = FileLists.Search(new[] { at }, what, bad, pr, c, out n); string more = bad.Count == 0 ? "" : " " + string.Join(". ", bad.Take(3).ToArray()) + ".";
                    BeginInvoke((Action)(() => { hits.BeginUpdate(); hits.Items.AddRange(l.Take(5000).Select(x => new ListViewItem(new[] { x.Path, StickTwin.Text.Size(x.Size), x.When.HasValue ? x.When.Value.ToString("d") : "", Path.GetFileName(x.Backup) }) { Tag = x, ToolTipText = x.Path + "\n" + x.Backup }).ToArray()); hits.EndUpdate(); }));
                    if (n == 0) return new Outcome { Ok = false, Head = "There are no backups in that folder", More = more.Trim() }; return new Outcome { Quiet = l.Count > 0, Head = l.Count == 0 ? "Nothing with that name" : "Found " + l.Count.ToString("N0") + (l.Count == 1 ? " file" : " files"), More = "Looked through " + n + (n == 1 ? " backup." : " backups.") + (l.Count > 5000 ? " The first 5,000 are shown." : "") + more };
                };
            };
        }
        async void SaveHits()
        {
            var l = hits.SelectedItems.Cast<ListViewItem>().Select(i => (Listed)i.Tag).ToList(); string to; if (l.Count == 0 || running != null) return; using (var d = new FolderBrowserDialog { Description = "Where should the files go?" }) { if (d.ShowDialog(this) != DialogResult.OK) return; to = d.SelectedPath; }
            await RunJob("Find in backups", (pr, c) => { var bad = new List<string>(); int n = FileLists.Save(l, to, bad, pr, c); return new Outcome { Ok = bad.Count == 0, Head = n + (n == 1 ? " file saved" : " files saved"), More = bad.Count == 0 ? "Saved in " + to + "." : string.Join("\n", bad.Take(5).ToArray()) }; });
        }

        // ---------------------------------------------------------------- video
        ListBox clips; RadioButton clipTrim; TextBox clipFrom, clipTo; CheckBox clipExact; Label clipNote;
        void BuildVideo()
        {
            var p = NewPage("Video", "Trim and join videos", "Cuts out the part you want, or puts videos one after the other. Your originals are never changed.", "Trim"); p.Y = 82;
            Head(p, "Videos"); int y = p.Y; clips = Add(p, new ListBox { IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle, HorizontalScrollbar = true, AccessibleName = "Videos" }, 146, 10, L, 450);
            SmallButton(p, "Add videos", 468, y, 120, () => { using (var d = new OpenFileDialog { Title = "Choose videos", Multiselect = true, Filter = "Videos and music|*.mp4;*.mkv;*.mov;*.avi;*.webm;*.wmv;*.m4v;*.mpg;*.mpeg;*.ts;*.m2ts;*.flv;*.3gp;*.mp3;*.m4a;*.wav;*.flac|All files|*.*" }) if (d.ShowDialog(this) == DialogResult.OK) AddClips(d.FileNames); });
            SmallButton(p, "Remove", 468, y + 38, 120, () => { int i = clips.SelectedIndex; if (i >= 0) clips.Items.RemoveAt(i); ClipState(); }); Action<int> move = by => { int i = clips.SelectedIndex, k = i + by; if (i < 0 || k < 0 || k >= clips.Items.Count) return; object x = clips.Items[i]; clips.Items.RemoveAt(i); clips.Items.Insert(k, x); clips.SelectedIndex = k; };
            SmallButton(p, "Up", 468, y + 76, 57, () => move(-1)); SmallButton(p, "Down", 531, y + 76, 57, () => move(1)); SmallButton(p, "Play", 468, y + 114, 120, () => { string f = Clip(); if (f != null) try { System.Diagnostics.Process.Start(f); } catch (Exception e) { Tell("It couldn't be played: " + e.Message); } });
            Head(p, "What to do"); clipTrim = Radio(p, "Trim the selected one", true); y = p.Y; Func<string, int, int, TextBox> time = (t, x, w) => { p.Body.Controls.Add(new Label { Text = t, Location = new Point(x, y + 4), Size = new Size(w, 24) }); var b = new TextBox { Location = new Point(x + w, y + 1), Size = new Size(90, 26), AccessibleName = t }; b.TextChanged += (s, e) => Sync(); p.Body.Controls.Add(b); return b; };
            clipFrom = time("Keep from", 24, 78); clipTo = time("to", 206, 24); clipNote = new Label { Tag = "soft", Location = new Point(334, y + 4), Size = new Size(254, 24), AutoEllipsis = true }; p.Body.Controls.Add(clipNote); p.Y += 36; clipExact = Add(p, (CheckBox)new Chk { Text = "Cut exactly there (slower, makes the video again)" }, 26, 6, 24, 560);
            var join = Radio(p, "Join them all, from top to bottom"); Add(p, new Label { Tag = "soft", Text = "Type times like 1:23 or 1:02:03. Leave one empty for the very start or end. Without the exact cut it's done in seconds, but may start a moment early. New videos go next to the first one." }, 44);
            clips.SelectedIndexChanged += (s, e) => ClipState(); clipTrim.CheckedChanged += (s, e) => ClipState();
            p.Missing = () =>
            {
                p.Action = clipTrim.Checked ? "Trim" : "Join"; if (clips.Items.Count == 0) return "Add a video first."; if (!clipTrim.Checked) return clips.Items.Count < 2 ? "Add the videos to join." : null; if (Clip() == null) return "Pick the video to trim.";
                double? a = Cutter.Time(clipFrom.Text), b = Cutter.Time(clipTo.Text); return a < 0 || b < 0 ? "Type the times like 1:23." : a == null && b == null ? "Type where to start or end." : a != null && b != null && b <= a ? "The end has to be after the start." : null;
            };
            p.Prepare = () =>
            {
                string f = Clip(); var l = clips.Items.Cast<string>().ToList(); double? a = Cutter.Time(clipFrom.Text), b = Cutter.Time(clipTo.Text); bool exact = clipExact.Checked;
                if (clipTrim.Checked) return (pr, c) => { string made = Cutter.Trim(f, a, b, exact, pr, c); return new Outcome { Head = "Trimmed", More = "Saved as " + Path.GetFileName(made) + " next to the original." }; };
                return (pr, c) => { bool asIs; string made = Cutter.Join(l, pr, c, out asIs); return new Outcome { Head = "Joined " + l.Count + " videos", More = "Saved as " + Path.GetFileName(made) + "." + (asIs ? " Nothing was lost in quality." : " They weren't alike, so they were made to match the first one.") }; };
            };
        }
        string Clip() { return clips.SelectedItem as string ?? (clips.Items.Count == 1 ? (string)clips.Items[0] : null); }
        void AddClips(IEnumerable<string> f) { foreach (var x in f) if (File.Exists(x) && (Squeeze.IsVideo(x) || Squeeze.IsSong(x))) clips.Items.Add(x); if (clips.SelectedIndex < 0 && clips.Items.Count > 0) clips.SelectedIndex = 0; ClipState(); }
        void ClipState() { clipFrom.Enabled = clipTo.Enabled = clipExact.Enabled = clipTrim.Checked; clipNote.Text = clipTrim.Checked && Clip() != null ? Path.GetFileName(Clip()) : ""; Sync(); }

        // ---------------------------------------------------------------- watched folder
        readonly System.Windows.Forms.Timer look = new System.Windows.Forms.Timer { Interval = 8000 }; CancellationTokenSource watchStop; bool closeWatch; readonly Dictionary<string, string> seenSize = new Dictionary<string, string>(); readonly HashSet<string> watchFailed = new HashSet<string>();
        Label watchIn, watchOut, watchNow; ComboBox watchHow, watchHeight; CheckBox watchGpu, watchH265; Button watchSwitch; string watchTo, watchFrom; bool Watching { get { return settings.Watch != null && settings.Watch.On; } }
        void BuildWatch()
        {
            var p = NewPage("Watch folder", "Watch a folder", "Anything new in the folder is made smaller by itself: videos, photos, music and PDFs. Good for screen recordings. Your originals stay.", null);
            Head(p, "Folder to watch"); watchIn = FileRow(p, "Choose folder", () => { using (var d = new FolderBrowserDialog { Description = "Which folder should be watched?" }) if (d.ShowDialog(this) == DialogResult.OK) { watchFrom = d.SelectedPath; ShowWatch(); } });
            Head(p, "Save the small copies in"); watchOut = FileRow(p, "Change folder", () => { using (var d = new FolderBrowserDialog { Description = "Where should the small copies go?" }) if (d.ShowDialog(this) == DialogResult.OK) { watchTo = d.SelectedPath; ShowWatch(); } });
            Head(p, "How small"); int y = p.Y; Func<int, int, string, object[], ComboBox> combo = (x, w, n, items) => { var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, Location = new Point(x, y), Size = new Size(w, 30), AccessibleName = n }; c.Items.AddRange(items); p.Body.Controls.Add(c); return c; };
            watchHow = combo(L, 190, "How small", new object[] { "High quality", "Balanced", "Smallest" }); watchHeight = combo(204, 190, "Video size", new object[] { "Keep video size", "1080p at most", "720p at most", "480p at most" }); p.Y += 40; watchH265 = Check(p, "Smaller video format (H.265, slower to make)"); watchGpu = Check(p, "Use the graphics card when it can");
            var w0 = settings.Watch; watchHow.SelectedIndex = w0 == null ? 1 : Math.Max(0, Math.Min(2, w0.Quality)); watchHeight.SelectedIndex = w0 == null ? 0 : Math.Max(0, Array.IndexOf(new[] { 0, 1080, 720, 480 }, w0.Height)); watchH265.Checked = w0 != null && w0.H265; watchGpu.Checked = w0 == null || w0.Gpu; if (w0 != null) { watchFrom = w0.Folder; watchTo = w0.Out; }
            p.Y += 8; watchSwitch = SmallButton(p, "Start watching", L, p.Y, 170, SwitchWatch); p.Y += 42; watchNow = Add(p, new Label { AutoEllipsis = true }, 44, 4, 2, 586); Add(p, new Label { Tag = "soft", Text = "StickTwin has to be running. It can wait near the clock, and Auto backup has a switch to start it with Windows." }, 24);
            look.Tick += (s, e) => Look();
        }
        void ShowWatch()
        {
            if (watchNow == null) return; watchIn.Text = watchFrom ?? "No folder chosen"; watchOut.Text = watchTo ?? (watchFrom == null ? "A “Small” folder inside it" : Path.Combine(watchFrom, "Small")); bool on = Watching; watchSwitch.Text = on ? "Stop watching" : "Start watching"; watchSwitch.Enabled = on || watchFrom != null; foreach (Control c in new Control[] { watchHow, watchHeight, watchH265, watchGpu }) c.Enabled = !on; if (watchStop == null) watchNow.Text = on ? "Watching. Waiting for new files." : "";
        }
        static string Mark(FileInfo f) { return f.Name + "|" + f.Length + "|" + f.LastWriteTimeUtc.Ticks; }
        static bool Made(string f) { return System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileNameWithoutExtension(f), @" \(small\)( \d+)?$"); }
        static List<FileInfo> Media(string folder) { return new DirectoryInfo(folder).GetFiles().Where(f => Squeeze.IsMedia(f.Name) && !f.Name.StartsWith(".") && !Made(f.Name) && f.Length > 0).ToList(); }
        void SwitchWatch()
        {
            if (Watching) { settings.Watch.On = false; settings.Save(); if (watchStop != null) watchStop.Cancel(); look.Stop(); TrayState(); ShowWatch(); Log.Info("Stopped watching"); return; } if (watchFrom == null) return;
            List<FileInfo> now; try { now = Media(watchFrom); } catch (Exception e) { Tell("That folder can't be opened: " + e.Message); return; } var w = new Watch { Folder = watchFrom, Out = watchTo, On = true, Quality = watchHow.SelectedIndex, Height = new[] { 0, 1080, 720, 480 }[watchHeight.SelectedIndex], H265 = watchH265.Checked, Gpu = watchGpu.Checked };
            if (now.Count > 0 && MessageBox.Show(this, now.Count + (now.Count == 1 ? " file is" : " files are") + " already in the folder. Make " + (now.Count == 1 ? "it" : "those") + " smaller too?", "Files already there", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) w.Done = now.Select(Mark).ToList();
            settings.Watch = w; settings.Save(); Log.Info("Watching " + w.Folder); StartWatch(); ShowWatch();
        }
        void StartWatch() { seenSize.Clear(); watchFailed.Clear(); if (Watching && squeeze == null) look.Start(); TrayState(); }
        /// <summary>A file counts as finished once its size hasn't changed between two looks and nothing is writing to it.</summary>
        static bool Ready(FileInfo f, Dictionary<string, string> seen)
        {
            string m = Mark(f), was; bool still = seen.TryGetValue(f.FullName, out was) && was == m; seen[f.FullName] = m; if (!still) return false; try { using (new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.Read)) return true; } catch (Exception) { return false; }
        }
        async void Look()
        {
            if (!Watching || watchStop != null || updating) return; var w = settings.Watch; FileInfo f; try { f = Media(w.Folder).Where(x => !w.Done.Contains(Mark(x)) && !watchFailed.Contains(Mark(x))).OrderBy(x => x.LastWriteTimeUtc).FirstOrDefault(x => Ready(x, seenSize)); } catch (Exception) { watchNow.Text = "The folder can't be opened right now. Still trying."; return; } if (f == null) { if (watchNow.Text.StartsWith("The folder")) ShowWatch(); return; }
            watchStop = new CancellationTokenSource(); var token = watchStop.Token; string mark = Mark(f), to = w.Out ?? Path.Combine(w.Folder, "Small"); watchNow.Text = "Making " + f.Name + " smaller…"; Log.Info("Watched folder: " + f.Name); var p = new Progress<Progress>(x => { if (watchStop != null && !IsDisposed) watchNow.Text = x.Phase + (x.Total > 0 ? "  " + (int)(100.0 * x.Done / x.Total) + "%" : "…"); }); string say = "", head = ""; bool ok = false;
            var j = new SqueezeJob { Files = { f.FullName }, Quality = (Quality)w.Quality, Height = w.Height, H265 = w.H265, Gpu = w.Gpu, Folder = to };
            try { var r = await Task.Run(() => Squeeze.Run(j, p, token, null)); ok = r.Bad.Count == 0; head = ok ? "Made " + f.Name + " smaller" : "Couldn't make " + f.Name + " smaller"; say = !ok ? r.Bad[0] : r.Made > 0 ? StickTwin.Text.Size(r.Before) + " became " + StickTwin.Text.Size(r.After) + "." : r.Skipped.FirstOrDefault() ?? ""; }
            catch (OperationCanceledException) { head = null; } catch (Exception e) { Log.Error("Watched folder", e); head = "Couldn't make " + f.Name + " smaller"; say = e.Message; }
            watchStop.Dispose(); watchStop = null; if (IsDisposed) return; if (closeWatch) { Close(); return; } if (head != null) { if (ok) { w.Done.Add(mark); if (w.Done.Count > 5000) w.Done.RemoveRange(0, 1000); } else watchFailed.Add(mark); settings.Note("Watch folder", head + ". " + say, ok); if (!settings.Quiet && !ok) { tray.Visible = true; tray.ShowBalloonTip(4000, head, say == "" ? " " : say, ToolTipIcon.Warning); } }
            ShowWatch(); if (head != null) watchNow.Text = head + ". " + say; if (Watching) Look();
        }
    }
}
