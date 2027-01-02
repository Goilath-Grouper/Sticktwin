// Stix, the optional helper: answers questions about StickTwin, with a face and a voice. It can open the right page but never starts a job or picks a drive.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace StickTwin
{
    public static class Stix
    {
        class Know { public string Words, Page, Answer; }
        static Know K(string words, string page, string answer) { return new Know { Words = words, Page = page, Answer = answer }; }
        /// <summary>Answers that work without any AI. Words in capitals count double.</summary>
        static readonly Know[] all =
        {
            K("CLONE copy duplicate another stick identical twin", "Clone", "To copy one USB onto another, open Clone. Pick the USB to copy from, tick one or more to copy to, and press Clone. Everything on the ones you copy to is erased."),
            K("BACKUP back save file image usb", "Back up", "To save a whole USB as one file, open Back up, pick the USB and choose where to save. If you back up the same USB often, tick “Only save what changed”, so repeat backups take hardly any space."),
            K("RESTORE write put image iso backup onto flash burn", "Restore", "To put a backup or an ISO onto a USB, open Restore, choose the file, tick the USB and press Write. That USB is erased first."),
            K("OPEN look inside browse single file backup extract", "Open a backup", "You can take single files out of a backup without restoring it. Open a backup, choose the file, then pick what you want and save it."),
            K("AUTO automatic automatically schedule plugged every time", "Auto backup", "Auto backup saves a USB every time you plug it in. Pick the USB and a folder once, and turn it on. StickTwin has to be running, but it can wait near the clock."),
            K("FORMAT erase wipe repair broken empty raw unreadable fix", "Format", "If a USB is broken, full of start-up files or Windows asks to format it, open Format. exFAT suits most sticks, and FAT32 suits TVs, cars and consoles. Formatting erases everything, so try Recover files first if something on it matters."),
            K("RECOVER deleted lost undelete undo photos gone missing accidentally back", "Recover files", "Stop using the USB right away, so nothing lands on top of the deleted files. Then open Recover files, pick the USB and press Search. Save what it finds to a different drive."),
            K("HEALTH FAKE size real counterfeit bad spots worn dying failing test damaged", "Health test", "To find out if a stick is fake or wearing out, open Health test. The read check keeps your files. The quick size check catches fakes in a few minutes, but it erases the stick."),
            K("SPEED slow fast benchmark mb second", "Speed test", "Speed test shows how fast a USB reads and writes, without touching your files. If a USB 3 stick is slow, try a blue or USB-C port."),
            K("COMPARE difference different same two missing", "Compare", "Compare lists which files are missing from one of two USBs, or aren't the same. Tick “Read every file” if you want to be completely sure."),
            K("MOUNT unmount letter drive iso disc eject open", "Mount", "On the Mount page you can open an ISO like a disc, and give a USB a drive letter or take it away."),
            K("WINDOWS install reinstall 10 11 usb installer setup", "Get an OS", "To make a Windows install USB, open Get an OS and pick Windows 11 or 10. Microsoft's page opens for the download, and StickTwin does the rest. The USB is erased, so copy off anything you need."),
            K("LINUX ubuntu mint fedora debian distro try", "Get an OS", "Open Get an OS, pick a Linux and a USB, and press Download and write. Linux Mint is the easiest if you're used to Windows. You can try it from the USB before installing."),
            K("MAC macos apple macbook imac recovery", "Get an OS", "Get an OS has macOS recovery USBs for Intel Macs. Hold Option while the Mac starts and pick the USB. They don't work on Macs with an Apple chip, such as M1, or on a PC."),
            K("JOYRIDE", "Get an OS", "Joyride OS is in the Get an OS list. Pick it and a USB, and press Download and write. It only works once every part is uploaded to its page on GitHub."),
            K("BOOT start menu f12 startup bios uefi won't", "Get an OS", "To start a PC from a USB, plug it in, restart, and tap the boot menu key. It's often F12, F11, F8 or Esc. If the USB isn't listed, try another port, or turn off Fast Startup in Windows."),
            K("MULTI multiboot several many systems one ventoy menu", "Multi-boot", "Multi-boot puts several systems on one USB with a menu to choose from. The USB is erased once to set it up. After that you can add and remove systems freely."),
            K("COMPRESS smaller shrink video photo discord email size reduce", "Compress", "Open Compress, add your files and press Compress. To get under a limit, such as 10 MB for Discord, choose “Fit a size”. Your originals are kept."),
            K("PDF email big shrink", "Compress", "Compress makes PDFs smaller too. Add the PDF, keep the first choice, and pick “Balanced” or “Fit a size”. Most email allows about 20 MB."),
            K("ZIP 7z rar extract unpack archive unzip", "Compress", "Compress can make zip and 7z files, and extract zip, 7z, rar and more. Pick what you want in the first list."),
            K("TRIM cut join merge combine video clip", "Video", "Open Video and add your clips. To trim, type the times to keep, like 1:23. To join, put the clips in order and choose Join them all."),
            K("WATCH folder recordings automatically dashcam holeshot screen", "Watch folder", "Watch folder makes anything new in a folder smaller by itself. Pick the folder your recordings go to and press Start watching. Your originals stay."),
            K("FIND SEARCH WHICH backup where file name", "Find in backups", "Find in backups searches every backup in a folder by file name, and can save the file straight out of it."),
            K("UNINSTALL remove program app force edge stubborn delete", "Uninstall", "Open Uninstall, pick the program and press Uninstall. If it won't go, choose Force remove. You see exactly what gets deleted before anything happens."),
            K("PASSWORD lock encrypt private secret forgot", "Back up", "You can lock a backup with a password on the Back up page. If you forget it, nobody can open the backup, so keep it somewhere safe."),
            K("RIGHT click menu explorer", "Settings", "Settings has a switch that adds StickTwin to the right-click menu. On Windows 11, choose “Show more options” to see it."),
            K("AI lm studio smart model connect", "Settings", "Turn on “Use AI from LM Studio” in Settings, and start the server in LM Studio. Then I can answer almost anything, the Compress page takes requests in your own words, and failures get explained."),
            K("FAIL failed error didn't work wrong problem log stuck", "Settings", "When a job fails, press Save log for Claude and send the file in your chat. With LM Studio on, Explain with AI tells you what to try right away. Often it's enough to plug the USB into another port and try again."),
            K("LIST show see detect appear recognised usb not drive external hard", "Mount", "If your USB isn't in the list, unplug it and try another port. For an external hard drive or SSD, tick “Also show external hard drives and SSDs”."),
            K("UPDATE version new newest upgrade", "Settings", "StickTwin looks for a new version each time it opens. The link is at the bottom left."),
            K("DARK theme light colour color mode", "Settings", "You can switch the dark theme on or off in Settings."),
            K("SAFE erase wrong drive computer pc hard danger", "Clone", "StickTwin never lists the drive Windows is on. Before it erases a USB, it shows the name and size and asks you first."),
            K("WHO are you stix name help can do hello hi hey", null, "I'm Stix, StickTwin's helper. Ask me how to do something, like “how do I get deleted photos back?”, and I'll tell you and open the right page."),
            K("THANKS thank thx cheers great", null, "Happy to help!"),
        };
        public static readonly string[] Starters = { "How do I get deleted photos back?", "Is my USB fake?", "How do I make a Windows USB?", "Make a video small enough for Discord" };

        static string Root(string w) { foreach (var e in new[] { "ing", "ed", "es", "s" }) if (w.Length > e.Length + 2 && w.EndsWith(e)) { w = w.Substring(0, w.Length - e.Length); break; } return w.Length > 3 && w.EndsWith("e") ? w.Substring(0, w.Length - 1) : w; }
        static IEnumerable<string> Words(string s) { return Regex.Matches(s.ToLowerInvariant().Replace('’', '\''), @"[a-z0-9']+").Cast<Match>().Select(m => Root(m.Value)); }
        /// <summary>The best built-in answer. <paramref name="page"/> is the page it's about, or null.</summary>
        public static string Offline(string ask, out string page)
        {
            var said = new HashSet<string>(Words(ask)); var best = all.Select(k => new { k, n = k.Words.Split(new[] { ' ' }).Sum(w => said.Contains(Root(w.ToLowerInvariant())) ? w == w.ToUpperInvariant() && !char.IsDigit(w[0]) ? 3 : 1 : 0) }).OrderByDescending(x => x.n).First();
            page = best.n >= 2 ? best.k.Page : null; return best.n >= 2 ? best.k.Answer : "I don't have an answer for that one. Try other words, like “clone a USB” or “recover photos”. If you turn on LM Studio in Settings, I can answer a lot more.";
        }

        public static string Rules(IEnumerable<string> pages, string state)
        {
            return "You are Stix, the friendly helper inside StickTwin, a Windows app for USB drives and files. You look like a little USB stick with a face. Answer in plain, short sentences, at most 80 words, because your answers are read aloud. No markdown, lists or emoji. " +
                "You can't press buttons, start jobs, see files or pick drives; the person does that. When one of the app's pages fits, end with a tag like [page:Clone], using only these names: " + string.Join(", ", pages.ToArray()) + ". " +
                "Be honest when you don't know. Warn when something erases files. Never tell anyone to turn off antivirus or security. Questions about other things are fine too, kept short. What you know about the app:\n" + string.Join("\n", all.Where(k => k.Page != null).Select(k => "- " + k.Page + ": " + k.Answer).ToArray()) + (state == "" ? "" : "\nRight now: " + state);
        }
        /// <summary>Takes the page tag out of an answer. Only real pages count.</summary>
        public static string Split(string answer, IEnumerable<string> pages, out string page)
        {
            string hit = null; foreach (Match m in Regex.Matches(answer, @"\[\s*page\s*:\s*([^\]]+?)\s*\]", RegexOptions.IgnoreCase)) hit = pages.FirstOrDefault(p => p.Equals(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase)) ?? hit; page = hit; return Regex.Replace(answer, @"\s*\[\s*page\s*:[^\]]*\]", "", RegexOptions.IgnoreCase).Trim();
        }
    }

    // ---------------------------------------------------------------- voice
    /// <summary>Turns text into speech on this PC: with Piper and its public-domain “John” voice, or with the voice that comes with Windows.</summary>
    public static class Voice
    {
        const string From = "https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_US/john/medium/en_US-john-medium.onnx";
        static readonly OsFile engine = new OsFile { Name = "piper.zip", Label = "Stix's voice, part 1 of 2", Url = "https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip", Sha256 = "f3c58906402b24f3a96d92145f58acba6d86c9b5db896d207f78dc80811efcea" };
        static readonly OsFile model = new OsFile { Name = "john.onnx", Label = "Stix's voice, part 2 of 2", Url = From, Sha256 = "789c6c875726e627ddee93d51d8727859abe9c091c3d141591f4b83c2072e988" };
        static readonly OsFile notes = new OsFile { Name = "john.onnx.json", Label = "Stix's voice", Url = From + ".json", Check = (f, p, c) => Blob(f) == "dc2a9b58e311033bb24d6cee2d8ec5be2e8c3c9d" };
        /// <summary>The fingerprint the voice library publishes for small files: Git's own kind.</summary>
        static string Blob(string f) { var b = File.ReadAllBytes(f); var h = Encoding.ASCII.GetBytes("blob " + b.Length + "\0"); using (var s = new SHA1CryptoServiceProvider()) return BitConverter.ToString(s.ComputeHash(h.Concat(b).ToArray())).Replace("-", "").ToLowerInvariant(); }

        static string Dir { get { return Path.Combine(Tool.Home(), "stix-voice"); } } static string Exe { get { return Path.Combine(Dir, "piper", "piper.exe"); } }
        public static bool Ready { get { try { return File.Exists(Path.Combine(Dir, "ready.txt")); } catch (Exception) { return false; } } }
        public static void Get(IProgress<Progress> pr, CancellationToken c)
        {
            if (Ready) return; string d = Dir; Directory.CreateDirectory(d); string zip = Catalog.Download(engine, Catalog.SizeOf(engine), d, pr, c); Catalog.Download(notes, Catalog.SizeOf(notes), d, pr, c); Catalog.Download(model, Catalog.SizeOf(model), d, pr, c);
            pr.Report(new Progress { Phase = "Setting up the voice" }); string at = Path.Combine(d, "piper"); if (Directory.Exists(at)) Directory.Delete(at, true); ZipFile.ExtractToDirectory(zip, d); File.Delete(zip); if (!File.Exists(Exe)) throw new CloneException("The voice couldn't be set up."); File.WriteAllText(Path.Combine(d, "ready.txt"), "Piper (MIT license) with the public-domain voice John, from github.com/rhasspy/piper");
        }
        public static void Remove() { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); }

        /// <summary>What's read out: no web addresses, quotes or line breaks.</summary>
        public static string Spoken(string s) { s = Regex.Replace(s, @"https?://\S+", "the link"); s = Regex.Replace(s, "[“”\"*_#\\[\\]]", ""); s = Regex.Replace(s, @"\bMB\b", "megabytes"); s = Regex.Replace(s, @"\bGB\b", "gigabytes"); s = Regex.Replace(s, @"\bISOs?\b", "eye ess oh"); s = Regex.Replace(s, @"\bexFAT\b", "ex fat"); s = Regex.Replace(s, @"\bFAT32\b", "fat thirty-two"); return Regex.Replace(s, @"\s+", " ").Trim(); }
        /// <summary>Makes a sound file. Returns null when there's nothing to say.</summary>
        public static string Make(string text, bool windows, CancellationToken c)
        {
            text = Spoken(text); if (text == "") return null; if (text.Length > 1500) text = text.Substring(0, 1500); string wav = Path.Combine(Path.GetTempPath(), "sticktwin-voice-" + Guid.NewGuid().ToString("N") + ".wav"), o; bool ok = false;
            try
            {
                if (!windows && Ready) { if (Exec.Run(Exe, "--model " + Exec.Q(Path.Combine(Dir, "john.onnx")) + " --output_file " + Exec.Q(wav) + " --sentence_silence 0.25 --quiet", text + "\n", null, c, out o, Path.GetDirectoryName(Exe)) != 0 || !File.Exists(wav)) throw new CloneException("The voice didn't start."); }
                else Sapi(text, wav); ok = new FileInfo(wav).Length > 1000; if (!ok) throw new CloneException("The voice stayed silent."); return wav;
            }
            finally { if (!ok) try { File.Delete(wav); } catch (IOException) { } }
        }
        static object Call(object o, string name, BindingFlags how, params object[] a) { return o.GetType().InvokeMember(name, how, null, o, a); }
        static void Sapi(string text, string wav)
        {
            var tv = Type.GetTypeFromProgID("SAPI.SpVoice"); var tf = Type.GetTypeFromProgID("SAPI.SpFileStream"); if (tv == null || tf == null) throw new CloneException("Windows has no voice installed."); object v = Activator.CreateInstance(tv), f = Activator.CreateInstance(tf);
            try { Call(f, "Open", BindingFlags.InvokeMethod, wav, 3, false); Call(v, "AudioOutputStream", BindingFlags.SetProperty, f); Call(v, "Speak", BindingFlags.InvokeMethod, text, 0); Call(f, "Close", BindingFlags.InvokeMethod); } catch (TargetInvocationException e) { throw new CloneException("Windows' voice didn't work.", e); } finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(v); System.Runtime.InteropServices.Marshal.FinalReleaseComObject(f); }
        }
        /// <summary>How loud each twentieth of a second is, from 0 to 1, so the mouth can follow.</summary>
        public static float[] Loudness(byte[] w)
        {
            int p = 12, rate = 22050, block = 2, at = -1, len = 0; while (p + 8 <= w.Length) { string id = Encoding.ASCII.GetString(w, p, 4); int n = BitConverter.ToInt32(w, p + 4); if (id == "fmt ") { rate = BitConverter.ToInt32(w, p + 12); block = BitConverter.ToInt16(w, p + 20); if (BitConverter.ToInt16(w, p + 22) != 16) return new float[0]; } if (id == "data") { at = p + 8; len = n < 0 || n > w.Length - at ? w.Length - at : n; break; } if (n < 0) break; p += 8 + n + (n & 1); }
            if (at < 0 || block < 2) return new float[0]; int step = rate / 20 * block; var l = new List<float>(); for (int i = at; i + block <= at + len; i += step) { double s = 0; int k = 0; for (int j = i; j + 1 < Math.Min(i + step, at + len); j += block) { double x = BitConverter.ToInt16(w, j) / 32768.0; s += x * x; k++; } l.Add((float)Math.Min(1, Math.Sqrt(s / Math.Max(1, k)) * 5)); } return l.ToArray();
        }
    }

    // ---------------------------------------------------------------- face
    /// <summary>Stix: a small USB stick with eyes and a mouth. Blinks, looks up while thinking, and talks along with the voice.</summary>
    class Face : Control
    {
        readonly System.Windows.Forms.Timer t = new System.Windows.Forms.Timer { Interval = 50 }; int tick, blinkAt = 40; readonly Random rnd = new Random(); public bool Thinking; float mouth; float[] loud; System.Diagnostics.Stopwatch said;
        public Face() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true); AccessibleName = "Stix"; t.Tick += (s, e) => { tick++; if (tick > blinkAt + 3) blinkAt = tick + 50 + rnd.Next(70); if (said != null) { int i = (int)(said.ElapsedMilliseconds / 50); if (i >= loud.Length) { said = null; mouth = 0; } else mouth = mouth * 0.35f + loud[i] * 0.65f; } Invalidate(); }; }
        protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); t.Enabled = Visible; }
        protected override void Dispose(bool d) { if (d) t.Dispose(); base.Dispose(d); }
        public void Talk(float[] l) { loud = l; said = l == null || l.Length == 0 ? null : System.Diagnostics.Stopwatch.StartNew(); mouth = 0; }
        public void Hush() { said = null; mouth = 0; Invalidate(); }
        static GraphicsPath Round(RectangleF r, float d) { var p = new GraphicsPath(); p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90); p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90); p.CloseFigure(); return p; }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; g.Clear(Parent == null ? BackColor : Theme.Back); g.SmoothingMode = SmoothingMode.AntiAlias; float u = Math.Min(Width / 120f, Height / 160f), bob = (float)Math.Sin(tick / 14.0) * 1.6f; g.ScaleTransform(u, u); g.TranslateTransform((Width / u - 120) / 2, bob + 3);
            Color shell = Color.FromArgb(23, 138, 150), dark = Color.FromArgb(12, 92, 102), metal = Color.FromArgb(196, 205, 212), ink = Color.FromArgb(18, 34, 40);
            using (var b = new SolidBrush(Color.FromArgb(Theme.Dark ? 70 : 28, 0, 0, 0))) g.FillEllipse(b, 30, 143 - bob, 60, 8);
            using (var b = new SolidBrush(metal)) using (var p = Round(new RectangleF(40, 4, 40, 34), 5)) g.FillPath(b, p); using (var b = new SolidBrush(Color.FromArgb(92, 104, 112))) { g.FillRectangle(b, 48, 13, 8, 8); g.FillRectangle(b, 64, 13, 8, 8); }
            using (var pen = new Pen(dark, 6) { StartCap = LineCap.Round, EndCap = LineCap.Round }) { float wave = said != null ? (float)Math.Sin(tick / 3.0) * 7 : 0; g.DrawLine(pen, 24, 92, 10, 104 - wave); g.DrawLine(pen, 96, 92, 110, 104 + wave); }
            using (var b = new LinearGradientBrush(new RectangleF(20, 30, 80, 114), Color.FromArgb(40, 168, 180), shell, 90f)) using (var p = Round(new RectangleF(22, 32, 76, 108), 26)) g.FillPath(b, p); using (var b = new SolidBrush(Color.FromArgb(238, 247, 248))) using (var p = Round(new RectangleF(31, 50, 58, 62), 22)) g.FillPath(b, p);
            bool shut = tick >= blinkAt && tick <= blinkAt + 2; float lx = Thinking ? 2 : 0, ly = Thinking ? -4 : 0; foreach (float x in new[] { 47f, 73f })
            {
                if (shut) { using (var pen = new Pen(ink, 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(pen, x - 5, 74, x + 5, 74); continue; } using (var b = new SolidBrush(ink)) g.FillEllipse(b, x - 5 + lx, 67 + ly, 10, 13); g.FillEllipse(Brushes.White, x - 1 + lx, 69 + ly, 4, 4);
            }
            if (mouth > 0.06f) using (var b = new SolidBrush(ink)) { float h = 3 + mouth * 13; g.FillEllipse(b, 52, 95 - h / 2, 16, h); } else if (Thinking) using (var pen = new Pen(ink, 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(pen, 54, 96, 66, 96); else using (var pen = new Pen(ink, 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(pen, 50, 84, 20, 14, 25, 130);
            using (var b = new SolidBrush(Thinking ? tick / 5 % 2 == 0 ? Color.FromArgb(255, 205, 92) : dark : Color.FromArgb(123, 226, 160))) g.FillEllipse(b, 56, 121, 8, 8);
        }
    }

    // ---------------------------------------------------------------- page
    public partial class MainForm
    {
        Face face; RichTextBox talk; TextBox ask; Button askSend, askOpen, stixAdd; CheckBox stixSpeak; ComboBox stixWho; readonly List<Control> stixOn = new List<Control>(), stixOff = new List<Control>(); readonly List<KeyValuePair<string, string>> turns = new List<KeyValuePair<string, string>>();
        CheckBox stixVoice; CancellationTokenSource askStop; System.Media.SoundPlayer player; MemoryStream playing; string askPage; List<Button> starters = new List<Button>();
        void BuildStix()
        {
            var p = NewPage("Ask Stix", "Ask Stix", "Stix answers questions about StickTwin out loud and opens the right page. Stix can't start jobs or touch your files.", null); int top = p.Y; face = new Face { Location = new Point(L, top), Size = new Size(126, 176) }; p.Body.Controls.Add(face);
            // before it's added
            Action<Control, int, int, int, int> off = (c, x, y, w, h) => { c.Location = new Point(x, y); c.Size = new Size(w, h); p.Body.Controls.Add(c); stixOff.Add(c); };
            off(new Label { Text = "Stix is an optional extra. Adding the voice downloads about 86 MB once. After that, everything runs on this PC.\n\nStix knows StickTwin by heart. With LM Studio turned on in Settings, Stix can answer nearly anything else too." }, 148, top + 4, 438, 112); stixVoice = new Chk { Text = "Add the voice too", Checked = true }; off(stixVoice, 150, top + 120, 300, 26); stixAdd = new Btn { Text = "Add Stix" }; stixAdd.Click += (s, e) => AddStix(stixVoice.Checked); off(stixAdd, 150, top + 152, 150, 36);
            // once it's there
            Action<Control, int, int, int, int> on = (c, x, y, w, h) => { c.Location = new Point(x, y); c.Size = new Size(w, h); p.Body.Controls.Add(c); stixOn.Add(c); };
            talk = new RichTextBox { ReadOnly = true, BorderStyle = BorderStyle.FixedSingle, AccessibleName = "Conversation", DetectUrls = false, TabStop = false }; on(talk, 144, top, 444, 234); stixSpeak = new Chk { Text = "Speak", Checked = settings.StixSpeaks }; stixSpeak.CheckedChanged += (s, e) => { settings.StixSpeaks = stixSpeak.Checked; settings.Save(); if (!stixSpeak.Checked) Quiet(); }; on(stixSpeak, 8, top + 180, 120, 26);
            stixWho = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, AccessibleName = "Voice" }; stixWho.Items.AddRange(new object[] { "Stix's voice", "Windows' voice" }); stixWho.SelectedIndex = settings.StixWindows ? 1 : 0; stixWho.SelectedIndexChanged += (s, e) => { settings.StixWindows = stixWho.SelectedIndex == 1; settings.Save(); if (stixWho.SelectedIndex == 0 && !test && !Voice.Ready) AddStix(true); }; on(stixWho, 4, top + 208, 126, 28);
            ask = new TextBox { MaxLength = 500, AccessibleName = "Your question" }; ask.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter && askSend.Enabled) { e.SuppressKeyPress = true; AskStix(ask.Text); } }; on(ask, 4, top + 250, 454, 28); askSend = new Btn { Text = "Ask" }; askSend.Click += (s, e) => { if (askStop != null) askStop.Cancel(); else AskStix(ask.Text); }; on(askSend, 468, top + 248, 120, 32);
            askOpen = new Btn { Text = "Open" }; askOpen.Click += (s, e) => { var x = pages.FirstOrDefault(q => q.Name == askPage); if (x != null) ShowPage(x); }; on(askOpen, 4, top + 290, 200, 32);
            for (int i = 0; i < 4; i++) { string q = Stix.Starters[i]; var b = new Btn { Text = q, UseMnemonic = false }; b.Click += (s, e) => AskStix(q); on(b, L + i % 2 * 296, top + 290 + i / 2 * 38, 288, 32); starters.Add(b); }
            var gone = new LinkLabel { Text = "Remove Stix", LinkBehavior = LinkBehavior.HoverUnderline, TextAlign = ContentAlignment.MiddleRight }; gone.LinkClicked += (s, e) => { if (!Yes("Remove Stix and the voice? You can add them again later.", "Remove Stix?")) return; Quiet(); settings.Stix = false; settings.Save(); try { Voice.Remove(); } catch (Exception x) { Log.Error("The voice couldn't be removed", x); } turns.Clear(); talk.Clear(); StixState(); }; on(gone, 468, top + 362, 120, 28);
        }
        void StixState()
        {
            bool has = settings.Stix == true; foreach (var c in stixOn) c.Visible = has; foreach (var c in stixOff) c.Visible = !has; bool fresh = turns.Count == 0; foreach (var b in starters) b.Visible = has && fresh; askOpen.Visible = has && !fresh && askPage != null; if (askPage != null) askOpen.Text = "Open " + askPage;
            if (has && talk.TextLength == 0) Write("Stix", Stix.Offline("who are you", out askPage)); askSend.Text = askStop != null ? "Stop" : "Ask"; ask.Enabled = askStop == null;
        }
        void Write(string who, string text)
        {
            talk.SelectionStart = talk.TextLength; talk.SelectionFont = new Font(talk.Font, FontStyle.Bold); talk.SelectionColor = who == "Stix" ? Theme.Link : Theme.Soft; talk.AppendText((talk.TextLength > 0 ? "\n\n" : "") + who + "\n"); talk.SelectionFont = talk.Font; talk.SelectionColor = Theme.Ink; talk.AppendText(text); talk.SelectionStart = talk.TextLength; talk.ScrollToCaret();
        }
        async void AddStix(bool voice)
        {
            if (running != null) return; if (voice && !Voice.Ready) { bool got = false; await RunJob("Stix", (pr, c) => { Voice.Get(pr, c); got = true; return new Outcome { Head = "Stix's voice is ready", Quiet = true }; }); if (IsDisposed) return; if (!got) { if (settings.Stix == true) stixWho.SelectedIndex = 1; return; } }
            bool first = settings.Stix != true; settings.Stix = true; if (first) { settings.StixSpeaks = voice; stixSpeak.Checked = voice; stixWho.SelectedIndex = voice ? 0 : 1; } settings.Save(); StixState(); if (first && voice) { string p; Speak(Stix.Offline("who are you", out p)); }
        }
        void Quiet() { if (player != null) { player.Stop(); player.Dispose(); player = null; } if (playing != null) { playing.Dispose(); playing = null; } if (face != null) face.Hush(); }
        async void Speak(string text)
        {
            Quiet(); if (!settings.StixSpeaks || test) return; bool win = settings.StixWindows || !Voice.Ready; var token = askStop == null ? CancellationToken.None : askStop.Token;
            try { string wav = await Task.Run(() => Voice.Make(text, win, token)); if (wav == null) return; byte[] b = File.ReadAllBytes(wav); File.Delete(wav); if (IsDisposed || page.Name != "Ask Stix" || !settings.StixSpeaks) return; Quiet(); playing = new MemoryStream(b); player = new System.Media.SoundPlayer(playing); player.Play(); face.Talk(Voice.Loudness(b)); } catch (OperationCanceledException) { } catch (Exception e) { Log.Error("Stix's voice", e); }
        }
        async void AskStix(string q)
        {
            q = q.Trim(); if (q == "" || askStop != null || running != null) return; Quiet(); ask.Text = ""; Write("You", q); turns.Add(new KeyValuePair<string, string>("user", q)); askStop = new CancellationTokenSource(); var token = askStop.Token; face.Thinking = true; askPage = null; StixState(); string a = null, to = null; var names = pages.Select(x => x.Name).Where(x => x != "Ask Stix").ToList();
            if (settings.Ai)
            {
                string server = settings.AiServer ?? LocalAi.Default, state = (found.Count == 0 ? "no USB is plugged in." : "plugged in: " + string.Join("; ", found.Where(d => d.Removable || big).Select(d => d.Name + " " + StickTwin.Text.Size(d.Size)).ToArray()) + ".") + (lastProblem == null ? "" : " The last job that failed was " + lastJob + ": " + lastProblem); var said = turns.Skip(Math.Max(0, turns.Count - 9)).ToList(); while (said.Count > 0 && said[0].Key != "user") said.RemoveAt(0);
                try { var work = Task.Run(() => LocalAi.Chat(server, Stix.Rules(names, state), said, 350)); await Task.WhenAny(work, Task.Delay(-1, token)); if (!token.IsCancellationRequested) a = Stix.Split(await work, names, out to); else { var ignore = work.ContinueWith(x => x.Exception); } } catch (Exception e) { Log.Error("Stix asking the AI", e); a = Stix.Offline(q, out to); if (to == null) a = e.Message + " Until then I can only answer questions about StickTwin."; }
            }
            else { a = Stix.Offline(q, out to); await Task.Delay(350); }
            bool stopped = token.IsCancellationRequested; if (IsDisposed) return; askStop.Dispose(); askStop = null; face.Thinking = false; if (stopped || a == null) { turns.RemoveAt(turns.Count - 1); Write("Stix", "Okay, never mind."); StixState(); return; }
            turns.Add(new KeyValuePair<string, string>("assistant", a)); askPage = to; Log.Info("Asked Stix: " + q + "\n" + a); Write("Stix", a); StixState(); if (page.Name == "Ask Stix") ask.Focus(); Speak(a);
        }
    }
}
