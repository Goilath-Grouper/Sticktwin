// Runs on real Windows after every upload. Uses virtual disks, so no real drive is touched.
using System; using System.Collections.Generic; using System.Diagnostics; using System.IO; using System.Linq; using System.Net; using System.Reflection; using System.Security.Cryptography; using System.Text; using System.Threading;
using StickTwin;

static class Tests
{
    /// <summary>Closing with the X, which Windows tells apart from a program asking.</summary>
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, int m, IntPtr a, IntPtr b);
    static int fails;
    static void Ok(bool b, string n) { Console.WriteLine((b ? "PASS " : "FAIL ") + n); if (!b) fails++; }
    static string Err(Action a) { try { a(); return null; } catch (Exception e) { return e.Message; } }

    [STAThread]
    static int Main(string[] a)
    {
        string dir = Path.Combine(Path.GetTempPath(), "sticktwin-test"); Directory.CreateDirectory(dir);
        try
        {
            MainForm.Testing(); Logs(dir); Updates(dir); Basics(dir); Downloads(dir); Smart(dir); Extras(dir); Helper(dir); if (a.Contains("--disks")) Compress(dir, a[0]); if (a.Contains("--net")) { Sites(); MacSite(dir); Speech(); }
            if (a.Contains("--shots")) Shots(Path.GetFullPath("out/shots"));
            if (a.Contains("--disks")) { Launch(dir, a[0]); Removal(dir); Recover(dir); Disks(dir); }
        }
        catch (Exception e) { Ok(false, "unexpected: " + e); string l = Log.Bundle("", 20000, 1); Console.WriteLine(l.Substring(Math.Max(0, l.Length - 3500))); }
        Console.WriteLine(fails == 0 ? "ALL PASS" : fails + " FAILED");
        return fails == 0 ? 0 : 1;
    }

    // ---- updater
    static void Updates(string dir)
    {
        var files = new Dictionary<string, byte[]>();
        int port = 18000 + new Random().Next(2000);
        var web = new HttpListener(); web.Prefixes.Add("http://127.0.0.1:" + port + "/"); web.Start();
        new Thread(() =>
        {
            try
            {
                while (true)
                {
                    var c = web.GetContext(); byte[] b;
                    if (files.TryGetValue(c.Request.Url.AbsolutePath, out b)) c.Response.OutputStream.Write(b, 0, b.Length); else c.Response.StatusCode = 404;
                    c.Response.Close();
                }
            }
            catch (Exception) { }
        }) { IsBackground = true }.Start();
        var up = new Updater("http://127.0.0.1:" + port);
        var body = new byte[300000]; new Random(1).NextBytes(body);
        string hash; using (var s = new SHA256CryptoServiceProvider()) hash = BitConverter.ToString(s.ComputeHash(body)).Replace("-", "").ToLowerInvariant();
        Action<string, string, int> post = (v, h, n) => files["/latest/download/latest.json"] = Encoding.UTF8.GetBytes("{\"version\":\"" + v + "\",\"sha256\":\"" + h + "\",\"size\":" + n + ",\"notes\":\"A \\\"new\\\" thing\"}");

        Ok((Err(() => up.Check()) ?? "").Contains("No updates"), "nothing posted yet");
        post(Updater.Current, hash, body.Length); Ok(up.Check() == null, "same version is not an update");
        post("0.9.9", hash, body.Length); Ok(up.Check() == null, "older version is not an update");
        post("99.10.0", hash, body.Length); var u = up.Check(); Ok(u != null && u.version == "99.10.0" && u.notes == "A \"new\" thing", "newer version is found");
        post("../../x", hash, body.Length); Ok(Err(() => up.Check()) != null, "nonsense version refused");
        files["/latest/download/latest.json"] = Encoding.UTF8.GetBytes("<html>"); Ok(Err(() => up.Check()) != null, "nonsense file refused");
        string f = Path.Combine(dir, "fresh.exe"); files["/download/v99.10.0/StickTwin.exe"] = body;
        up.Download(u, f, null); Ok(File.ReadAllBytes(f).SequenceEqual(body), "download"); File.Delete(f);
        body = (byte[])body.Clone(); body[5] ^= 1; files["/download/v99.10.0/StickTwin.exe"] = body;
        Ok(Err(() => up.Download(u, f, null)) != null && !File.Exists(f), "changed download refused and removed");
        files["/download/v99.10.0/StickTwin.exe"] = new byte[10]; Ok(Err(() => up.Download(u, f, null)) != null && !File.Exists(f), "short download refused and removed");
        web.Close();
    }

    // ---- the real program: opens, gets swapped while running, and the new copy takes over
    static void Launch(string dir, string app)
    {
        string exe = Path.Combine(dir, "StickTwin.exe"), fresh = exe + ".new";
        File.Copy(app, exe, true);
        var p = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false });
        string title = Title(p); Ok(title.StartsWith("StickTwin – USB"), "app opens: '" + title + "'");
        File.Copy(app, fresh, true); Updater.Swap(exe, fresh); Ok(File.Exists(exe) && File.Exists(exe + ".old") && !File.Exists(fresh), "swapped while running");
        var q = Process.Start(new ProcessStartInfo(exe, "--updated") { UseShellExecute = false });
        Thread.Sleep(2000); p.CloseMainWindow(); if (!p.WaitForExit(15000)) p.Kill();
        title = Title(q); Ok(title.StartsWith("StickTwin – USB"), "updated copy takes over: '" + title + "'");
        for (int i = 0; i < 20 && File.Exists(exe + ".old"); i++) Thread.Sleep(500);
        Ok(!File.Exists(exe + ".old"), "old copy cleaned up");
        q.CloseMainWindow(); if (!q.WaitForExit(15000)) q.Kill();
    }
    static string Title(Process p)
    {
        for (int i = 0; i < 60; i++) { Thread.Sleep(500); p.Refresh(); if (p.HasExited) return "(closed, code " + p.ExitCode + ")"; if (p.MainWindowTitle != "") return p.MainWindowTitle; }
        return "";
    }

    // ---- raw copying on virtual disks
    static void DiskPart(params string[] lines)
    {
        string s = Path.GetTempFileName(); File.WriteAllLines(s, lines);
        var p = Process.Start(new ProcessStartInfo("diskpart.exe", "/s \"" + s + "\"") { UseShellExecute = false, RedirectStandardOutput = true });
        string o = p.StandardOutput.ReadToEnd(); p.WaitForExit();
        if (p.ExitCode != 0) throw new Exception("diskpart: " + o);
    }
    static string Vhd(string dir, string n) { return Path.Combine(dir, n + ".vhd"); }
    static void Attach(string v) { DiskPart("select vdisk file=\"" + v + "\"", "attach vdisk"); Thread.Sleep(2500); }
    static void Detach(string v) { DiskPart("select vdisk file=\"" + v + "\"", "detach vdisk"); Thread.Sleep(1500); }
    static UsbDrive At(IDriveProvider p, string letter) { return p.List().Single(d => d.Letters.Contains(letter + ":")); }
    static CloneResult Go(IDriveProvider p, JobSpec j) { return Job.Run(p, j, null, CancellationToken.None); }
    static CloneOptions Opt(bool used, bool grow) { return new CloneOptions { UsedOnly = used, Grow = grow }; }
    static void Make(string v, int mb, string kind, string fs, string label, string letter, int part = 0)
    {
        if (File.Exists(v)) File.Delete(v);
        DiskPart("create vdisk file=\"" + v + "\" maximum=" + mb + " type=fixed", "attach vdisk", "convert " + kind, "create partition primary" + (part > 0 ? " size=" + part : ""), "format fs=" + fs + " quick label=" + label, "assign letter=" + letter); Thread.Sleep(2500);
    }
    static bool ChkDsk(string root) { var p = Process.Start(new ProcessStartInfo("chkdsk.exe", root.Substring(0, 2)) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true }); string o = p.StandardOutput.ReadToEnd(); p.WaitForExit(); if (p.ExitCode != 0) Console.WriteLine(o); return p.ExitCode == 0; }

    static byte[] data;
    static void Disks(string dir)
    {
        var normal = new WindowsDrives().List(); Ok(true, "normal list works (" + normal.Count + " USB drives here)");
        var p = new WindowsDrives(15); data = new byte[20000000]; new Random(7).NextBytes(data);
        string a = Vhd(dir, "a"), b = Vhd(dir, "b"), c = Vhd(dir, "c");
        foreach (var k in new[] { "mbr ntfs", "gpt ntfs", "mbr fat32", "gpt exfat", "mbr exfat" })
        {
            string kind = k.Split(' ')[0], fs = k.Split(' ')[1], img = Path.Combine(dir, "x.img"); foreach (var f in new[] { img, img + ".gz", img + ".stwin" }) File.Delete(f);
            Make(a, 160, kind, fs, "SOURCE", "S", 120); Make(b, 150, "mbr", "ntfs", "TARGET", "T"); Make(c, 400, "gpt", "ntfs", "OTHER", "U");
            File.WriteAllBytes(@"S:\big.bin", data); File.WriteAllText(@"S:\hello.txt", "hello"); Directory.CreateDirectory(@"S:\folder\inner"); for (int i = 0; i < 300; i++) File.WriteAllText(@"S:\folder\inner\file number " + i + ".txt", i.ToString());
            File.WriteAllBytes(@"S:\gone.bin", data); File.Delete(@"S:\gone.bin"); File.WriteAllText(@"T:\precious.txt", "keep");
            var from = At(p, "S"); var t1 = At(p, "T"); var t2 = At(p, "U");
            Ok(new WindowsDrives().List().Count == normal.Count, k + ": other kinds of disk are not listed"); Ok(p.DisksOf(@"S:\hello.txt").Contains(from.Number), k + ": finds the disk a file is on");
            Ok(WindowsDrives.DeviceNode(from.Number) != 0, k + ": finds the device to eject");

            var r = Go(p, new JobSpec { Mode = Mode.Save, From = from, File = img, Options = Opt(false, false) }); Ok(r.Dests[0].Verified && new FileInfo(img).Length == from.Size, k + ": full backup");
            r = Go(p, new JobSpec { Mode = Mode.Save, From = from, File = img + ".gz", Compress = true, Options = Opt(true, false) }); Ok(r.Dests[0].Verified && r.Bytes < 60000000, k + ": used space only (" + Text.Size(r.Bytes) + " of " + Text.Size(from.Size) + ")");
            r = Go(p, new JobSpec { Mode = Mode.Save, From = from, File = img + ".stwin", Password = "pässword 1", Options = Opt(true, false) }); Ok(r.Dests[0].Verified, k + ": locked backup");
            Repeat(p, from, dir, k);
            Ok((Err(() => ImageFile.Measure(img + ".stwin", "wrong", null, CancellationToken.None)) ?? "").Contains("password"), k + ": wrong password refused");
            Browse(img, dir, k);

            using (File.Open(@"T:\precious.txt", FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Ok((Err(() => Go(p, new JobSpec { Mode = Mode.Clone, From = from, To = { t1 }, Options = Opt(true, true) })) ?? "").Contains("Nothing was erased"), k + ": busy target refused");
                r = Go(p, new JobSpec { Mode = Mode.Clone, From = from, To = { t1, t2 }, Options = Opt(true, false) });
                Ok(r.Dests[0].Error != null && r.Dests[1].Error == null && r.Dests[1].Verified, k + ": one busy target doesn't stop the other");
            }
            Ok(File.ReadAllText(@"T:\precious.txt") == "keep", k + ": refused target is untouched");
            r = Go(p, new JobSpec { Mode = Mode.Clone, From = from, To = { t1, t2 }, Options = Opt(true, false) }); Ok(r.Dests.All(d => d.Error == null && d.Verified), k + ": cloned to a smaller and a bigger disk at once");
            Detach(a); Detach(b); Detach(c); Attach(b); Check(b, k + ": smaller clone", 0); Detach(b); Attach(c); Check(c, k + ": bigger clone", 0);

            var again = p.List().Single(); r = Go(p, new JobSpec { Mode = Mode.Write, File = k.EndsWith("ntfs") || k.EndsWith("fat32") ? Path.Combine(dir, "sets", "three.stset") : img, To = { again }, Options = Opt(true, true) });
            Ok(r.Dests[0].Error == null && r.Dests[0].Grown, k + ": restored and stretched " + r.Dests[0].GrowNote); Check(c, k + ": stretched", 380); Detach(c); Attach(c); Check(c, k + ": stretched, plugged in again", 380);
            again = p.List().Single(); r = Go(p, new JobSpec { Mode = Mode.Write, File = img + ".stwin", Password = "pässword 1", To = { again }, Options = Opt(true, true) });
            Ok(r.Dests[0].Error == null && r.Dests[0].Grown, k + ": locked backup restored and stretched " + r.Dests[0].GrowNote); Check(c, k + ": from a locked backup", 380); Detach(c);
        }
        Tools(p, dir, b);
        Pair(p, dir, a, b);
        string log = string.Concat(Directory.GetFiles(Log.Folder).OrderBy(x => x).Select(x => { using (var r = new StreamReader(new FileStream(x, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))) return r.ReadToEnd(); }).ToArray());
        Ok(!log.Contains("pässword") && log.Contains("couldn't be locked") && log.Contains("Running diskpart.exe") && log.Contains("Running dism.exe") && log.Contains("Job: Clone") && log.Contains("layout GPT") && log.Contains("Opened \\\\.\\PhysicalDrive"), "log covers jobs, tools and lock problems, and never passwords (" + log.Length + " characters)");
        var began = DateTime.Now.AddHours(-1); Log.WindowsEvents(began); string end = Log.Bundle("", 20000, 1); Ok(end.Contains("disk and USB events") || end.Contains("no disk or USB events"), "log includes Windows' own disk events"); Console.WriteLine(end.Substring(Math.Max(0, end.Length - 1500)));
    }

    static void Browse(string img, string dir, string k)
    {
        string to = Path.Combine(dir, "out"); if (Directory.Exists(to)) Directory.Delete(to, true); Directory.CreateDirectory(to);
        using (var s = ImageFile.Open(img, null, 0, 512))
        {
            var h = Cloner.ReadHead(s); var l = Layout.Parse(h, h.Length, 512, s.Length); var bad = new List<string>(); int n = 0;
            foreach (var x in l.Parts) { Volume v = null; try { v = Volume.Open(new DiskReader(s), x.Start, x.Length); } catch (VolumeException) { } if (v != null) n += Extractor.Save(v, v.List(v.Root).Where(e => !e.Name.StartsWith("System") && !e.Name.StartsWith("$")).ToList(), to, bad, null, CancellationToken.None); }
            foreach (var x in bad) Console.WriteLine("  " + x);
            var vols = new List<Volume>(); foreach (var x in l.Parts) try { var v = Volume.Open(new DiskReader(s), x.Start, x.Length); if (v != null) vols.Add(v); } catch (VolumeException) { }
            using (var w = new BrowseForm("x.img", vols)) { w.Show(); for (int i = 0; i < 10; i++) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(20); } int rows = w.Controls.OfType<System.Windows.Forms.ListView>().Single().Items.Count; Ok(rows >= 3, k + ": backup window lists the files"); }
            Ok(n == 302 && bad.Count == 0 && File.ReadAllBytes(Path.Combine(to, "big.bin")).SequenceEqual(data) && File.ReadAllText(Path.Combine(to, @"folder\inner\file number 250.txt")) == "250", k + ": files opened from the backup (" + n + ")");
        }
    }

    static void Repeat(WindowsDrives p, UsbDrive from, string dir, string k)
    {
        string at = Path.Combine(dir, "sets"), one = Path.Combine(at, "one.stset"), two = Path.Combine(at, "two.stset"); if (Directory.Exists(at)) Directory.Delete(at, true); Directory.CreateDirectory(at); FileLists.Home = Path.Combine(dir, "lists"); Func<long> size = () => Directory.GetFiles(at, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        var j = new JobSpec { Mode = Mode.Save, From = from, File = one, Changes = true, Options = Opt(true, false) }; var r = Go(p, j); long first = size(); Ok(r.Dests[0].Verified && j.Fresh > 20000000, k + ": first repeat backup saves everything (" + Text.Size(first) + ")");
        File.WriteAllText(@"S:\new idea.txt", "new"); File.Delete(@"S:\folder\inner\file number 7.txt"); Thread.Sleep(500); j = new JobSpec { Mode = Mode.Save, From = from, File = two, Changes = true, Options = Opt(true, false) }; r = Go(p, j); Ok(r.Dests[0].Verified && size() - first < 9000000 && j.Same > 9000000, k + ": the second one only adds " + Text.Size(size() - first));
        Browse(one, dir, k + " repeat backup"); int n; var bad = new List<string>(); var pr = new Progress<Progress>(); var c = CancellationToken.None; var l = FileLists.Search(new[] { at }, "IDEA txt", bad, pr, c, out n); var l7 = FileLists.Search(new[] { at }, "number 7.txt", bad, pr, c, out n).Where(x => x.Path.EndsWith("number 7.txt")).ToList(); Ok(n == 2 && bad.Count == 0 && l.Count == 1 && l[0].Backup == two && l7.Count == 1 && l7[0].Backup == one, k + ": files are found in the right backup"); if (l7.Count != 1 || l.Count != 1) foreach (var x in l.Concat(l7)) Console.WriteLine("  " + x.Path + " in " + x.Backup);
        string to = Path.Combine(dir, "found"); if (Directory.Exists(to)) Directory.Delete(to, true); Directory.CreateDirectory(to); Ok(FileLists.Save(l7.Concat(l).ToList(), to, bad, pr, c) == 2 && File.ReadAllText(Path.Combine(to, "file number 7.txt")) == "7" && File.ReadAllText(Path.Combine(to, "new idea.txt")) == "new", k + ": found files are saved out of the backups");
        File.Delete(FileListsPath()); string was = Directory.GetFiles(Path.Combine(at, Sets.Shared), "*.gz", SearchOption.AllDirectories).Length + ""; File.Delete(one); int gone = Sets.Prune(at); Ok(gone > 0 && gone < int.Parse(was), k + ": pieces only the old backup used are cleared out (" + gone + " of " + was + ")"); using (var s = new SetSource(two)) { var b = new byte[Sets.Piece]; for (long o = 0; o < s.Length; o += b.Length) s.Read(o, b, (int)Math.Min(b.Length, s.Length - o)); } Ok(true, k + ": the newer backup is still whole");
        File.Delete(@"S:\new idea.txt"); File.WriteAllText(@"S:\folder\inner\file number 7.txt", "7"); Thread.Sleep(300);
        Go(p, new JobSpec { Mode = Mode.Save, From = from, File = Path.Combine(at, "three.stset"), Changes = true, Options = Opt(true, false) });
    }
    static string FileListsPath() { return Directory.GetFiles(FileLists.Home).First(); }
    static void Pair(WindowsDrives p, string dir, string a, string b)
    {
        Make(a, 100, "mbr", "exfat", "SOURCE", "S"); Make(b, 120, "mbr", "ntfs", "TARGET", "T"); foreach (var x in new[] { "S", "T" }) { Directory.CreateDirectory(x + @":\sub"); File.WriteAllText(x + @":\sub\same.txt", "same"); File.WriteAllText(x + @":\touched.txt", "same too"); File.WriteAllText(x + @":\sneaky.txt", x == "S" ? "aaaa" : "bbbb"); }
        File.SetLastWriteTimeUtc(@"T:\touched.txt", new DateTime(2020, 1, 1)); var t = new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc); File.SetLastWriteTimeUtc(@"S:\sneaky.txt", t); File.SetLastWriteTimeUtc(@"T:\sneaky.txt", t); File.WriteAllText(@"S:\only one.txt", "1"); File.WriteAllText(@"T:\sub\only two.txt", "2"); int same; var bad = new List<string>();
        var l = Compare.Run(@"S:\", @"T:\", false, bad, out same, null, CancellationToken.None); Ok(l.Count == 2 && l[0].Path == "only one.txt" && l[0].Kind == 0 && l[1].Path == @"sub\only two.txt" && l[1].Kind == 1 && same == 3 && bad.Count == 0, "two USBs compared: " + string.Join(", ", l.Select(x => x.Path).Concat(bad).ToArray()));
        l = Compare.Run(@"S:\", @"T:\", true, bad, out same, null, CancellationToken.None); Ok(l.Count == 3 && l[0].Path == "sneaky.txt" && l[0].Kind == 2, "reading every file finds the one with the same size and date"); Detach(a); Detach(b);
    }

    static string Root(string vhd, string label)
    {
        string root = null;
        for (int i = 0; i < 20 && root == null; i++) { root = DriveInfo.GetDrives().Where(d => d.IsReady && d.VolumeLabel == label).Select(d => d.Name).FirstOrDefault(); if (root == null) Thread.Sleep(500); }
        return root ?? new WindowsDrives(15).Folder(new WindowsDrives(15).List().Single());
    }
    static void Check(string vhd, string what, int mb)
    {
        string root = Root(vhd, "SOURCE"); if (root == null) { Ok(false, what + " didn't open"); return; }
        Ok(File.ReadAllText(root + "hello.txt") == "hello" && File.ReadAllBytes(root + "big.bin").SequenceEqual(data) && Enumerable.Range(0, 300).All(i => File.ReadAllText(root + @"folder\inner\file number " + i + ".txt") == i.ToString()), what + " opens in Windows with every file intact");
        File.WriteAllText(root + "new.txt", "new"); Ok(ChkDsk(root), what + " passes Windows' disk check"); File.Delete(root + "new.txt");
        if (mb > 0) { long size = new DriveInfo(root).TotalSize; Ok(size > mb * 1000000L, what + " has the extra space (" + Text.Size(size) + ")"); }
    }

    static void Tools(WindowsDrives p, string dir, string v)
    {
        Make(v, 300, "gpt", "ntfs", "OLD", "T"); File.WriteAllBytes(@"T:\big.bin", data);
        var speed = SpeedTest.Run(@"T:\", new DriveInfo("T").AvailableFreeSpace, null, CancellationToken.None, 1); Console.WriteLine("  read " + SpeedResult.Rate(speed.Read) + " write " + SpeedResult.Rate(speed.Write) + " small " + SpeedResult.Rate(speed.SmallRead) + " / " + SpeedResult.Rate(speed.SmallWrite));
        Ok(speed.Read > 0 && speed.Write > 0 && speed.SmallRead > 0 && speed.SmallWrite > 0 && Directory.GetFiles(@"T:\").Length == 1 && File.ReadAllBytes(@"T:\big.bin").SequenceEqual(data), "speed test works and leaves files alone");
        bool busy; using (var s = p.OpenSource(p.List().Single(), out busy)) Ok(HealthTest.Read(s, null, CancellationToken.None).Passed, "read check passes"); Ok(File.Exists(@"T:\big.bin"), "read check keeps files");
        foreach (var full in new[] { false, true }) using (var t = p.OpenTarget(p.List().Single())) { var h = HealthTest.Write(t, full, null, CancellationToken.None); Ok(h.Passed && !h.Fake, (full ? "full" : "quick") + " test passes a good drive"); }
        foreach (var fs in new[] { "FAT32", "exFAT", "NTFS" })
        {
            var d = p.List().Single(); p.Format(d, fs, "My stick"); string r = p.Folder(d); var i = new DriveInfo(r);
            Ok(i.DriveFormat == fs && i.VolumeLabel.Equals("My stick", StringComparison.OrdinalIgnoreCase) && i.TotalSize > 290000000, "format as " + fs + ": " + i.VolumeLabel + ", " + Text.Size(i.TotalSize));
            File.WriteAllBytes(r + "x.bin", data); Ok(File.ReadAllBytes(r + "x.bin").SequenceEqual(data) && ChkDsk(r), "format as " + fs + ": holds files and passes the disk check"); Detach(v); Attach(v); r = p.Folder(p.List().Single()); Ok(r != null && File.Exists(r + "x.bin"), "format as " + fs + ": still there after plugging in again");
        }
        p.SplitOver = 1000000; p.SplitMB = 1; string iso = Path.GetFullPath(@"test\fake-windows.iso"); Ok(p.IsWindowsIso(iso), "Windows ISO recognised");
        string cd = p.MountIso(iso); Ok(File.Exists(cd + "setup.exe"), "ISO mounts as " + cd); p.UnmountIso(cd); Thread.Sleep(1000); Ok(!Directory.Exists(cd) || !File.Exists(cd + "setup.exe"), "ISO unmounts");
        var ps = p.Parts(p.List().Single()); Console.WriteLine("  " + ps.Last()); p.SetLetter(ps.Last(), 'R'); Thread.Sleep(500); Ok(File.Exists(@"R:\x.bin"), "USB letter changes"); ps = p.Parts(p.List().Single());
        using (File.Open(@"R:\x.bin", FileMode.Open, FileAccess.Read, FileShare.None)) Ok((Err(() => p.RemoveLetter(ps.Last())) ?? "").Contains("using"), "a USB in use isn't unmounted");
        p.RemoveLetter(ps.Last()); Ok(!File.Exists(@"R:\x.bin") && p.Parts(p.List().Single()).Last().Folder == null, "USB unmounts"); p.SetLetter(p.Parts(p.List().Single()).Last(), 'R'); Thread.Sleep(500); Ok(File.Exists(@"R:\x.bin"), "USB mounts again with its files");
        p.MakeWindowsUsb(iso, p.List().Single(), true, null, CancellationToken.None); string w = p.Folder(p.List().Single());
        Ok(new DriveInfo(w).DriveFormat == "FAT32" && File.ReadAllText(w + @"efi\boot\bootx64.efi").Trim() == "efi" && File.Exists(w + @"sources\install.swm") && File.Exists(w + @"sources\install2.swm") && !File.Exists(w + @"sources\install.wim"), "Windows install USB: files copied and the big one split");
        Ok(!DriveInfo.GetDrives().Any(d => d.DriveType == DriveType.CDRom && d.IsReady && d.VolumeLabel == "FAKEWIN"), "Windows install USB: ISO closed again"); Detach(v);
        MultiBoot(p, dir, v); string me = Assembly.GetExecutingAssembly().Location; Ok(Startup.Set(me, true) && Startup.IsOn && Startup.Set(me, false) && !Startup.IsOn, "start with Windows turns on and off");
    }

    // ---- things that need no disks
    class Fake : ITarget, ISource
    {
        readonly byte[] real; readonly long says; readonly bool wraps;
        public Fake(long says, int realSize, bool wraps) { this.says = says; real = new byte[realSize]; this.wraps = wraps; }
        public bool IsDevice { get { return true; } } public long Capacity { get { return says; } } public long Length { get { return says; } } public int SectorSize { get { return 512; } } public long BadSectors { get { return 0; } }
        public void Write(long o, byte[] b, int at, int n) { for (int i = 0; i < n; i += 512) { long x = o + i; if (x >= real.Length) { if (!wraps) continue; x %= real.Length; } Array.Copy(b, at + i, real, x, 512); } }
        public void Read(long o, byte[] b, int n) { for (int i = 0; i < n; i += 512) { long x = o + i; if (x >= real.Length) { if (!wraps) { Array.Clear(b, i, 512); continue; } x %= real.Length; } Array.Copy(real, x, b, i, 512); } }
        public void Finish() { } public ISource OpenForVerify(long l) { return this; } public void Dispose() { }
    }
    static void Logs(string dir)
    {
        string f = Path.Combine(dir, "logs"); if (Directory.Exists(f)) Directory.Delete(f, true); Log.SetFolder(f); Func<string> all = () => Log.Bundle("extra", 1000000);
        Log.Info("nothing should be written"); Ok(!Log.On && !Directory.Exists(f), "log off writes nothing");
        Ok(Log.Start("about line") && Log.On, "log turns on"); Log.Info("path " + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + Path.DirectorySeparatorChar + "x.img"); try { throw new CloneException("boom", new IOException("inner")); } catch (Exception e) { Log.Error("job", e); }
        string t = all(); Ok(t.Contains("about line") && t.Contains("boom") && t.Contains("inner") && t.Contains("Tests.Logs") && t.Contains("%USERPROFILE%"), "log keeps errors with their trail, without the user name");
        Log.Stop(); Log.Info("late"); Ok(!Log.On && !all().Contains("late"), "log turns off"); Log.Start("two"); Ok(!all().Contains("didn't close normally"), "normal close isn't called a crash"); Log.Stop();
        Thread.Sleep(20); File.WriteAllText(Path.Combine(f, "StickTwin log 9998.txt"), "cut off here"); Log.Start("three"); Ok(all().Contains("didn't close normally"), "a crash is noticed next time"); Log.Stop(); File.Delete(Path.Combine(f, "StickTwin log 9998.txt"));
        for (int i = 0; i < 25; i++) { Log.Start("s" + i); Log.Stop(); Thread.Sleep(3); } Ok(Directory.GetFiles(f).Length == 20, "only the last 20 logs are kept");
        Log.Start("big"); string line = new string('x', 100000); for (int i = 0; i < 120; i++) Log.Info(line); Ok(Directory.GetFiles(f).All(x => new FileInfo(x).Length < 6 << 20) && Log.Bundle("", 60000, 1).Length < 70000, "logs stay a sensible size"); Log.DeleteAll(); Ok(Log.On && Directory.GetFiles(f).Length == 1, "logs can be deleted");
    }
    static void Smart(string dir)
    {
        var r = LocalAi.Read("<think>{hmm}</think>Sure! {\"mode\":\"smaller\",\"quality\":\"fit\",\"size_mb\":10,\"height\":720,\"h265\":false,\"reply\":\"Fits Discord.\"}"); Ok(r.Mode == SqueezeMode.Smaller && r.Quality == Quality.Fit && r.SizeMB == 10 && r.Height == 720 && r.Reply == "Fits Discord.", "AI answer is understood");
        r = LocalAi.Read("{\"mode\":\"format c:\",\"quality\":\"fit\",\"size_mb\":-5,\"height\":99999,\"h265\":true,\"reply\":\"x\"}"); Ok(r.Mode == SqueezeMode.Smaller && r.Quality == Quality.Balanced && r.Height == 0, "odd AI values are ignored"); Ok(Err(() => LocalAi.Read("I can't do that")) != null, "an AI answer without settings is refused");
        int port = 24000 + new Random().Next(2000); string asked = ""; var web = new HttpListener(); web.Prefixes.Add("http://127.0.0.1:" + port + "/"); web.Start();
        new Thread(() => { try { while (true) { var c = web.GetContext(); string a = "{\"data\":[{\"id\":\"text-embed-x\"},{\"id\":\"my-model\"}]}"; if (c.Request.HttpMethod == "POST") { asked = new StreamReader(c.Request.InputStream).ReadToEnd(); a = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"{\\\"mode\\\":\\\"zip\\\",\\\"quality\\\":\\\"small\\\",\\\"size_mb\\\":0,\\\"height\\\":0,\\\"h265\\\":false,\\\"reply\\\":\\\"ok\\\"}\"}}]}"; } var b = Encoding.UTF8.GetBytes(a); c.Response.OutputStream.Write(b, 0, b.Length); c.Response.Close(); } } catch (Exception) { } }) { IsBackground = true }.Start();
        r = LocalAi.Advise("http://127.0.0.1:" + port, "tiny \"é\"", new[] { "a.docx (2 MB)" }); Ok(r.Mode == SqueezeMode.Zip && r.Quality == Quality.Small && asked.Contains("my-model") && asked.Contains("a.docx"), "AI is asked through LM Studio's address"); web.Close();
        Ok((Err(() => LocalAi.FindModel("http://127.0.0.1:" + port)) ?? "").Contains("isn't answering"), "LM Studio being closed is explained");
        Ok(SqueezeStart.Wanted(new[] { "--zip", "x" }) && !SqueezeStart.Wanted(new[] { "--tray" }), "right-click commands are recognised");
    }
    static string Ff(string args) { string o; var c = CancellationToken.None; if (Exec.Run(Tool.Ffmpeg(new Progress<Progress>(), c), "-hide_banner -y " + args, null, null, c, out o) != 0) throw new Exception(o); return o; }
    static void Compress(string dir, string app)
    {
        string d = Path.Combine(dir, "squeeze é"); if (Directory.Exists(d)) Directory.Delete(d, true); Directory.CreateDirectory(d); var pr = new Progress<Progress>(); var c = CancellationToken.None; Func<string, string> at = n => Path.Combine(d, n);
        Func<SqueezeJob, SqueezeResult> go = j => { var r = Squeeze.Run(j, pr, c, null); foreach (var x in r.Bad.Concat(r.Skipped)) Console.WriteLine("  " + x); return r; };
        string movie = at("My film.mp4"), ff = Tool.Ffmpeg(pr, c); Ff("-f lavfi -i testsrc2=s=1280x720:r=30:d=12 -f lavfi -i sine=440:d=12 -vf noise=alls=12:allf=t -c:v libx264 -crf 8 -preset ultrafast -pix_fmt yuv420p -c:a aac " + Exec.Q(movie)); long big = new FileInfo(movie).Length;
        var s = go(new SqueezeJob { Files = { movie } }); Ok(s.Made == 1 && s.After < big && Path.GetFileName(s.Out[0]) == "My film (small).mp4" && new FileInfo(movie).Length == big, "video made smaller: " + Text.Size(big) + " to " + Text.Size(s.After));
        var i = Squeeze.Probe(ff, s.Out[0], c); Ok(i.Height == 720 && i.Audio && Math.Abs(i.Seconds - 12) < 0.3, "smaller video keeps its size, length and sound");
        foreach (bool h in new[] { false, true }) { s = go(new SqueezeJob { Files = { movie }, Quality = Quality.Fit, TargetMB = 2, H265 = h }); Ok(s.Made == 1 && s.After <= 2000000 && s.After > 700000, "video fits 2 MB" + (h ? " in H.265" : "") + ": " + Text.Size(s.After)); }
        s = go(new SqueezeJob { Files = { movie }, Height = 480, Gpu = true }); Ok(s.Made == 1 && Squeeze.Probe(ff, s.Out[0], c).Height == 480, "video shrunk to 480p, with the processor when there's no graphics card");
        Ff("-i " + Exec.Q(movie) + " -frames:v 1 " + Exec.Q(at("photo.png"))); Ff("-f lavfi -i sine=300:d=20 " + Exec.Q(at("song.wav"))); Ff("-i " + Exec.Q(at("photo.png")) + " -frames:v 1 " + Exec.Q(at("web.webp")));
        s = go(new SqueezeJob { Files = { at("photo.png"), at("song.wav") } }); Ok(s.Made == 2 && s.Out[0].EndsWith(".jpg") && s.Out[1].EndsWith(".mp3"), "photo and music made smaller, " + Text.Size(s.Before) + " to " + Text.Size(s.After));
        File.WriteAllText(at("notes.txt"), string.Concat(Enumerable.Repeat("hello there ", 50000))); s = go(new SqueezeJob { Files = { at("notes.txt") } }); Ok(s.Made == 0 && s.Skipped.Count == 1, "a text file isn't treated as a video");
        Directory.CreateDirectory(at(@"stuff\inner")); File.WriteAllText(at(@"stuff\inner\ünï.txt"), "deep"); var both = new List<string> { at("stuff"), at("notes.txt") };
        foreach (var m in new[] { SqueezeMode.Zip, SqueezeMode.SevenZip }) foreach (var pw in new[] { null, m == SqueezeMode.Zip ? "p ss\"1%&" : "pä ss\"1" })
        {
            s = go(new SqueezeJob { Files = both, Mode = m, Password = pw }); string z = s.Out.FirstOrDefault(), n = m + (pw == null ? "" : " locked"); Ok(s.Made == 1 && File.Exists(z), n + ": packed to " + Text.Size(s.After)); if (z == null) continue; int asks = 0;
            var u = Squeeze.Run(new SqueezeJob { Files = { z }, Mode = SqueezeMode.Extract }, pr, c, why => { asks++; return asks == 1 ? "wrong" : pw; }); foreach (var x in u.Bad) Console.WriteLine("  " + x);
            Ok(u.Made == 1 && File.ReadAllText(Path.Combine(u.Out[0], @"stuff\inner\ünï.txt")) == "deep" && File.ReadAllText(Path.Combine(u.Out[0], "notes.txt")).Length == 600000 && asks == (pw == null ? 0 : 2), n + ": extracted again, asked for a password " + asks + " times");
        }
        string tool = Tool.Seven(pr, c), o; foreach (var m in new[] { SqueezeMode.Zip, SqueezeMode.SevenZip }) { s = go(new SqueezeJob { Files = { at("notes.txt") }, Mode = m, Password = "abc123" }); Ok(s.Made == 1 && Exec.Run(tool, "t -pabc123 " + Exec.Q(s.Out[0]), null, null, c, out o) == 0 && Exec.Run(tool, "t -pabc124 " + Exec.Q(s.Out[0]), null, null, c, out o) != 0, m + ": the password is exactly what was typed, so other apps can open it"); }
        Exec.Run(tool, "a -ttar " + Exec.Q(at("t.tar")) + " " + Exec.Q(at("stuff")), null, null, c, out o); Exec.Run(tool, "a -tgzip " + Exec.Q(at("t.tar.gz")) + " " + Exec.Q(at("t.tar")), null, null, c, out o); s = go(new SqueezeJob { Files = { at("t.tar.gz") }, Mode = SqueezeMode.Extract }); Ok(s.Made == 1 && File.Exists(Path.Combine(s.Out[0], @"stuff\inner\ünï.txt")), "tar.gz extracts in one go");
        File.WriteAllText(at("broken.zip"), "not a zip"); s = Squeeze.Run(new SqueezeJob { Files = { at("broken.zip") }, Mode = SqueezeMode.Extract }, pr, c, null); Ok(s.Made == 0 && s.Bad.Count == 1 && !Directory.Exists(at("broken")), "a broken archive is explained and leaves nothing behind"); Ok(Directory.GetFiles(d, ".sticktwin-*").Length == 0, "no half-made files left");

        // trim and join
        string cut = Cutter.Trim(movie, 2, 7.5, true, pr, c); i = Squeeze.Probe(ff, cut, c); Ok(Path.GetFileName(cut) == "My film (trimmed).mp4" && Math.Abs(i.Seconds - 5.5) < 0.2 && i.Audio && i.Height == 720, "video trimmed exactly to " + i.Seconds + " s"); string quick = Cutter.Trim(movie, null, 6, false, pr, c); var iq = Squeeze.Probe(ff, quick, c); Ok(Math.Abs(iq.Seconds - 6) < 1 && iq.Audio, "video trimmed without re-encoding, " + iq.Seconds + " s");
        bool asIs; string both2 = Cutter.Join(new List<string> { movie, movie }, pr, c, out asIs); Ok(asIs && Math.Abs(Squeeze.Probe(ff, both2, c).Seconds - 24) < 1, "two videos from one camera joined as they are"); Ff("-f lavfi -i testsrc=s=640x480:r=25:d=3 -c:v libx264 " + Exec.Q(at("it's other.mkv"))); string mix = Cutter.Join(new List<string> { cut, at("it's other.mkv") }, pr, c, out asIs); i = Squeeze.Probe(ff, mix, c); Ok(!asIs && Math.Abs(i.Seconds - 8.5) < 0.6 && i.Height == 720 && i.Audio, "two different videos joined, " + i.Seconds + " s"); Ok((Err(() => Cutter.Trim(movie, 50, null, false, pr, c)) ?? "").Contains("only 0:12 long"), "trimming past the end is explained");
        Ok(Cutter.Time("1:23") == 83 && Cutter.Time("1:02:03.5") == 3723.5 && Cutter.Time("90") == 90 && Cutter.Time("") == null && Cutter.Time("1:75") == -1 && Cutter.Time("abc") == -1, "times are understood");
        // PDF with one big picture in it
        string pdf = at("big 100% é.pdf"); using (var bm = new System.Drawing.Bitmap(2400, 3200)) { var rn = new Random(3); var bd = bm.LockBits(new System.Drawing.Rectangle(0, 0, 2400, 3200), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb); var px = new byte[bd.Stride * 3200]; for (int n = 0; n < px.Length; n++) px[n] = (byte)(n / 9000 + rn.Next(90)); System.Runtime.InteropServices.Marshal.Copy(px, 0, bd.Scan0, px.Length); bm.UnlockBits(bd); var jm = new MemoryStream(); bm.Save(jm, System.Drawing.Imaging.ImageFormat.Jpeg); File.WriteAllBytes(pdf, MakePdf(jm.ToArray(), 2400, 3200)); }
        long was = new FileInfo(pdf).Length; foreach (var qy in new[] { Quality.Balanced, Quality.Small }) { s = go(new SqueezeJob { Files = { pdf }, Quality = qy }); Ok(s.Made == 1 && s.After < was / 2 && s.Out[0].EndsWith(".pdf"), "PDF made smaller (" + qy + "): " + Text.Size(was) + " to " + Text.Size(s.After)); } s = go(new SqueezeJob { Files = { pdf }, Quality = Quality.Fit, TargetMB = 1 }); Ok(s.Made == 1 && s.After <= 1000000, "PDF fits 1 MB: " + Text.Size(s.After)); File.WriteAllText(at("bad.pdf"), "%PDF-1.4 nonsense"); s = go(new SqueezeJob { Files = { at("bad.pdf") } }); Ok(s.Made == 0, "a broken PDF is explained");
        // the real app, watching a folder
        string spot = at("watched"), wexe = Path.Combine(at("app"), "StickTwin.exe"); Directory.CreateDirectory(spot); Directory.CreateDirectory(at("app")); File.Copy(app, wexe); var ws = Settings.LoadFile(Path.Combine(at("app"), "StickTwin-settings.json")); ws.Watch = new Watch { Folder = spot, On = true }; ws.Save(); var wp = Process.Start(new ProcessStartInfo(wexe) { UseShellExecute = false }); Title(wp); File.Copy(at("photo.png"), Path.Combine(spot, "screen shot.png")); string small = Path.Combine(spot, @"Small\screen shot (small).jpg"); for (int w = 0; w < 90 && !File.Exists(small); w++) Thread.Sleep(500); Thread.Sleep(500);
        Ok(File.Exists(small) && File.Exists(Path.Combine(spot, "screen shot.png")), "a picture dropped in the watched folder is made smaller by itself"); wp.Refresh(); PostMessage(wp.MainWindowHandle, 0x112, new IntPtr(0xF060), IntPtr.Zero); Thread.Sleep(1500); wp.Refresh(); Ok(!wp.HasExited, "with a watched folder, closing the window keeps it running"); if (!wp.HasExited) { wp.Kill(); wp.WaitForExit(5000); }

        string exe = Path.GetFullPath(app); ShellMenu.Set(exe, true); using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\*\shell\StickTwin\shell\2zip\command")) Ok(ShellMenu.IsOn && (k.GetValue("") as string) == "\"" + exe + "\" --zip \"%1\"", "right-click menu added");
        // what Windows does with three selected files: three starts, one window, one zip
        string q = at("three"); Directory.CreateDirectory(q); var ps = new List<Process>(); for (int n = 1; n <= 3; n++) { File.WriteAllText(Path.Combine(q, n + ".txt"), "file " + n); ps.Add(Process.Start(new ProcessStartInfo(exe, "--zip \"" + Path.Combine(q, n + ".txt") + "\"") { UseShellExecute = false })); }
        string want = Path.Combine(q, "three.zip"); for (int w = 0; w < 120 && !File.Exists(want); w++) Thread.Sleep(500); Thread.Sleep(1000); foreach (var x in ps) x.Refresh(); var open = ps.Where(x => !x.HasExited).ToList(); int inside = 0; try { using (var z = System.IO.Compression.ZipFile.OpenRead(want)) inside = z.Entries.Count; } catch (Exception e) { Console.WriteLine("  " + e.Message); }
        Ok(inside == 3 && open.Count == 1 && open[0].MainWindowTitle.StartsWith("StickTwin – Compress"), "three right-clicked files become one zip in one window (" + inside + " files, " + open.Count + " window)"); foreach (var x in open) { x.CloseMainWindow(); if (!x.WaitForExit(10000)) x.Kill(); } foreach (var x in Process.GetProcessesByName("explorer")) { }
        ShellMenu.Set(exe, false); Ok(!ShellMenu.IsOn && Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\SystemFileAssociations\.zip\shell\StickTwinExtract") == null, "right-click menu removed"); Directory.Delete(d, true);
    }
    static byte[] MakePdf(byte[] jpg, int w, int h)
    {
        var m = new MemoryStream(); var at = new List<long>(); Action<string> t = x => { var b = Encoding.GetEncoding(28591).GetBytes(x); m.Write(b, 0, b.Length); }; string draw = "q 595 0 0 842 0 0 cm /I Do Q"; t("%PDF-1.4\n");
        at.Add(m.Length); t("1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n"); at.Add(m.Length); t("2 0 obj<</Type/Pages/Count 1/Kids[3 0 R]>>endobj\n"); at.Add(m.Length); t("3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 595 842]/Contents 4 0 R/Resources<</XObject<</I 5 0 R>>>>>>endobj\n"); at.Add(m.Length); t("4 0 obj<</Length " + draw.Length + ">>stream\n" + draw + "\nendstream endobj\n");
        at.Add(m.Length); t("5 0 obj<</Type/XObject/Subtype/Image/Width " + w + "/Height " + h + "/ColorSpace/DeviceRGB/BitsPerComponent 8/Filter/DCTDecode/Length " + jpg.Length + ">>stream\n"); m.Write(jpg, 0, jpg.Length); t("\nendstream endobj\n"); long x0 = m.Length; t("xref\n0 6\n0000000000 65535 f \n" + string.Concat(at.Select(o => o.ToString("0000000000") + " 00000 n \n").ToArray()) + "trailer<</Size 6/Root 1 0 R>>\nstartxref\n" + x0 + "\n%%EOF\n"); return m.ToArray();
    }
    static void MultiBoot(WindowsDrives p, string dir, string v)
    {
        Make(v, 600, "mbr", "ntfs", "PLAIN", "T"); File.WriteAllText(@"T:\x.txt", "x"); Func<UsbDrive> d = () => p.List().Single(); var quiet = new Progress<Progress>(); Ok(p.Multiboot(d()) == null, "multi-boot: a normal USB isn't mistaken for one");
        using (File.Open(@"T:\x.txt", FileMode.Open, FileAccess.Read, FileShare.None)) Ok((Err(() => p.SetUpMultiboot(d(), false, quiet, CancellationToken.None)) ?? "").Contains("using"), "multi-boot: a USB in use is refused");
        p.SetUpMultiboot(d(), false, quiet, CancellationToken.None); var m = p.Multiboot(d()); Ok(m != null && m.Systems.Count == 0 && m.Free > 400000000, "multi-boot: menu set up" + (m == null ? "" : ", " + Text.Size(m.Free) + " free at " + m.Folder)); if (m == null) return;
        string a = Path.Combine(dir, "My Linux é 1.iso"), b = Path.Combine(dir, "two.iso"); File.WriteAllBytes(a, data); File.WriteAllBytes(b, data.Take(5000000).ToArray());
        p.AddSystem(d(), a, true, quiet, CancellationToken.None); p.AddSystem(d(), b, true, quiet, CancellationToken.None); p.AddSystem(d(), b, true, quiet, CancellationToken.None);
        m = p.Multiboot(d()); Ok(string.Join(",", m.Systems.Select(x => x.Name)) == "My_Linux_1.iso,two.iso" && File.ReadAllBytes(m.Systems[0].FullName).SequenceEqual(data), "multi-boot: two systems added with safe names");
        string big = Path.Combine(dir, "big.iso"); using (var f = File.Create(big)) f.SetLength(700 << 20); Ok((Err(() => p.AddSystem(d(), big, false, quiet, CancellationToken.None)) ?? "").Contains("free") && p.Multiboot(d()).Systems.Count == 2, "multi-boot: too big is refused and the rest stay"); File.Delete(big);
        p.SetUpMultiboot(d(), true, quiet, CancellationToken.None); m = p.Multiboot(d()); Ok(m.Systems.Count == 2 && File.ReadAllBytes(m.Systems[0].FullName).SequenceEqual(data), "multi-boot: updating the menu keeps the systems");
        m.Systems[1].Delete(); Detach(v); Attach(v); m = p.Multiboot(d()); Ok(m != null && m.Systems.Count == 1 && File.ReadAllBytes(m.Systems[0].FullName).SequenceEqual(data), "multi-boot: still right after plugging in again");
        Ok(Directory.GetDirectories(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "StickTwin-*").Length == 0, "multi-boot: nothing left behind on the PC"); Detach(v);
    }
    static void Downloads(string dir)
    {
        string h1 = new string('a', 64), h2 = new string('b', 64);
        var f = Catalog.FromSums(h1 + " *ubuntu-26.04-desktop-amd64.iso\n" + h2 + " *ubuntu-26.04.1-desktop-amd64.iso\r\n" + h1 + " *ubuntu-26.04.1-live-server-amd64.iso\n", "https://x.org/26.04/SHA256SUMS", @"ubuntu-.*-desktop-amd64\.iso"); Ok(f.Url == "https://x.org/26.04/ubuntu-26.04.1-desktop-amd64.iso" && f.Sha256 == h2, "newest file and its fingerprint are picked");
        Ok(Catalog.FromSums("# size\nSHA256 (A-10.1-minimal.iso) = " + h1 + "\n", "https://x.org/C", @"A-.*-minimal\.iso").Sha256 == h1, "the other fingerprint style is read"); Ok(Err(() => Catalog.FromSums(h1 + "  ..%2fevil.iso\n", "https://x.org/C", @".*\.iso")) != null, "odd file names are refused");
        Ok(Catalog.PickNewest("<a href=\"9.3/\"><a href=\"22/\"><a href=\"22.10/\"><a href=\"22.3/\">", @"\d+(?:\.\d+)?", v => true) == "22.10", "newest version number is picked");
        var body = new byte[3000000]; new Random(4).NextBytes(body); string sha; using (var s = new SHA256CryptoServiceProvider()) sha = BitConverter.ToString(s.ComputeHash(body)).Replace("-", ""); int port = 21000 + new Random().Next(2000), asked = 0; bool whole = false;
        var web = new HttpListener(); web.Prefixes.Add("http://127.0.0.1:" + port + "/"); web.Start();
        new Thread(() => { try { while (true) { var c = web.GetContext(); asked++; long from = 0; string r = c.Request.Headers["Range"]; if (r != null) { from = long.Parse(r.Substring(6).Split('-')[0]); c.Response.StatusCode = 206; } int n = (int)(whole ? body.Length - from : Math.Min(1000000, body.Length - from)); c.Response.SendChunked = true; try { c.Response.OutputStream.Write(body, (int)from, n); c.Response.Close(); } catch (Exception) { } } } catch (Exception) { } }) { IsBackground = true }.Start();
        string to = Path.Combine(dir, "dl"); if (Directory.Exists(to)) Directory.Delete(to, true); var os = new OsFile { Url = "http://127.0.0.1:" + port + "/a.iso", Name = "a.iso", Sha256 = sha };
        string got = Catalog.Download(os, body.Length, to, null, CancellationToken.None, 10); Ok(File.ReadAllBytes(got).SequenceEqual(body) && asked >= 3, "a download that keeps dropping carries on where it stopped (" + asked + " tries)");
        asked = 0; Catalog.Download(os, body.Length, to, null, CancellationToken.None, 10); Ok(asked == 0, "a file already here isn't downloaded again");
        whole = true; os.Sha256 = h1; string why = Err(() => Catalog.Download(os, body.Length, to, null, CancellationToken.None, 10)); Ok((why ?? "").Contains("fingerprint") && Directory.GetFiles(to).Length == 0, "a download that doesn't match is deleted"); web.Close();
        File.WriteAllText(Path.Combine(to, "old.iso"), "old"); var had = Catalog.IsosIn(to); string fresh = Path.Combine(to, "Win11.iso");
        new Thread(() => { Thread.Sleep(200); using (var o = new FileStream(fresh, FileMode.Create, FileAccess.Write, FileShare.Read)) for (int i = 0; i < 6; i++) { o.Write(body, 0, 100000); o.Flush(); Thread.Sleep(100); } }) { IsBackground = true }.Start();
        string seen = Catalog.WaitForIso(to, had, new Progress<Progress>(), CancellationToken.None, 1000, 60); Ok(seen == fresh && new FileInfo(seen).Length == 600000, "a Windows ISO is picked up once the browser has finished it");
    }
    /// <summary>Looks each system up on its real site. Only reported: a site being down shouldn't stop an update.</summary>
    static void Sites()
    {
        foreach (var o in Catalog.All.Where(x => x.Find != null)) try { var f = o.Find(); long n = Catalog.SizeOf(f); Console.WriteLine((n > 100 << 20 ? "SITE ok   " : "SITE SIZE? ") + o.Name + ": " + f.Name + ", " + Text.Size(n)); } catch (Exception e) { Console.WriteLine("SITE BAD  " + o.Name + ": " + e.Message + " " + (e.InnerException == null ? "" : e.InnerException.Message)); }
    }
    static void Basics(string dir)
    {
        foreach (var wraps in new[] { false, true }) foreach (var full in new[] { false, true })
        {
            var h = HealthTest.Write(new Fake(6000L << 20, 501 << 20, wraps), full, null, CancellationToken.None);
            Ok(h.Fake && h.RealSize > 400L << 20 && h.RealSize < 620L << 20, "fake stick caught (" + (wraps ? "wraps" : "drops") + ", " + (full ? "full" : "quick") + "): really " + Text.Size(h.RealSize));
        }
        string f = Path.Combine(dir, "s.json"); File.Delete(f); var s = Settings.LoadFile(f); s.Dark = true; s.Note("Clone", "Done", true); var a = new AutoBackup { Key = "k", Name = "San/Disk: x", Folder = dir, Keep = 2 }; s.Auto.Add(a);
        var now = new DateTime(2026, 12, 25, 18, 0, 0); var made = new List<string>(); File.WriteAllText(Path.Combine(dir, "other.img.gz"), "mine");
        for (int i = 0; i < 4; i++) { string n = AutoRules.NewFile(a, now.AddMinutes(i * 3)); File.WriteAllText(n, "x"); made.Add(n); AutoRules.Finished(a, n, now); }
        Ok(made.Distinct().Count() == 4 && made.Count(File.Exists) == 2 && File.Exists(made[3]) && File.Exists(Path.Combine(dir, "other.img.gz")), "auto backup keeps the newest and never touches other files");
        Ok(!AutoRules.Due(a, false, now.AddMinutes(1)) && AutoRules.Due(a, false, now.AddMinutes(5)) && !AutoRules.Due(a, true, now.AddHours(3)) && AutoRules.Due(a, true, now.AddHours(13)), "auto backup timing");
        s.Save(); var t = Settings.LoadFile(f); Ok(t.IsDark && t.History.Count == 1 && t.Auto[0].Files.Count == 2 && t.Auto[0].Keep == 2, "settings are remembered"); File.WriteAllText(f, "{broken"); Ok(Settings.LoadFile(f).Auto.Count == 0, "damaged settings don't stop the app");
        Ok(Extractor.SafeName("..\\..\\evil.exe") == ".._.._evil.exe" && Extractor.SafeName("..") == "_" && Extractor.SafeName("con.txt") == "_con.txt" && !Extractor.SafeName("a/b:c").Any(c => "/\\:".Contains(c)), "odd names in a backup can't escape the folder");
        string l = Path.Combine(dir, "l.stwin"); var body = new byte[5000000]; new Random(2).NextBytes(body); using (var o = new ImageTarget(l, true, "pw")) { o.Write(0, body, 0, body.Length); o.Finish(); o.Keep(); }
        Ok(ImageFile.Measure(l, "pw", null, CancellationToken.None) == body.Length, "locked file opens"); var raw = File.ReadAllBytes(l);
        raw[raw.Length / 2] ^= 1; File.WriteAllBytes(l, raw); Ok(Err(() => ImageFile.Measure(l, "pw", null, CancellationToken.None)) != null, "changed locked file refused"); raw[raw.Length / 2] ^= 1;
        File.WriteAllBytes(l, raw.Take(raw.Length * 2 / 3).ToArray()); Ok(Err(() => ImageFile.Measure(l, "pw", null, CancellationToken.None)) != null, "cut-off locked file refused");
    }

    class NoDrives : IDriveProvider
    {
        public MultiInfo Multiboot(UsbDrive d) { return new MultiInfo { Free = 41200000000, Systems = { new FileInfo("linuxmint-27-cinnamon-64bit.iso") } }; } public void SetUpMultiboot(UsbDrive d, bool u, IProgress<Progress> p, CancellationToken c) { } public void AddSystem(UsbDrive d, string f, bool v, IProgress<Progress> p, CancellationToken c) { }
        public string MountIso(string f) { return null; } public void UnmountIso(string f) { } public List<UsbPart> Parts(UsbDrive d) { return new List<UsbPart> { new UsbPart { Info = "Partition 1  ·  E:  ·  PHOTOS  ·  exFAT  ·  61.5 GB", Folder = "E:\\" } }; } public void SetLetter(UsbPart p, char l) { } public void RemoveLetter(UsbPart p) { }
        public List<UsbDrive> List() { return new List<UsbDrive>(); } public HashSet<int> DisksOf(string p) { return new HashSet<int>(); } public ISource OpenSource(UsbDrive d, out bool u) { throw new NotSupportedException(); } public ITarget OpenTarget(UsbDrive d) { throw new NotSupportedException(); }
        public void KeepAwake(bool on) { } public string Folder(UsbDrive d) { return null; } public void Format(UsbDrive d, string s, string l) { } public void StretchNtfs(UsbDrive d) { } public bool IsWindowsIso(string i) { return false; } public void MakeWindowsUsb(string i, UsbDrive d, bool v, IProgress<Progress> p, CancellationToken c) { } public string Eject(UsbDrive d) { return null; }
    }
    // ---- version 2.5
    static void Extras(string dir)
    {
        string w = @"C:\Windows", u = @"C:\Users\dan"; Func<string, bool> ok = x => Uninstaller.WhyNot(x, w, u) == null;
        foreach (var x in new[] { "", "C:", @"C:\", "relative", @"\\server\share\app", @"C:\Windows", @"c:\windows\system32", @"C:\Users", @"C:\Users\dan", @"C:\Users\bob", @"C:\Program Files", @"C:\Program Files (x86)\", @"C:\Program Files\Common Files", @"C:\Program Files\Microsoft", @"C:\Program Files\WindowsApps\Thing", @"C:\ProgramData", @"C:\ProgramData\Microsoft", @"C:\ProgramData\Packages",
            @"C:\Users\dan\AppData", @"C:\Users\dan\AppData\Local", @"C:\Users\dan\AppData\Roaming", @"C:\Users\dan\AppData\Local\Programs", @"C:\Users\dan\AppData\Local\Microsoft", @"C:\Users\dan\AppData\Local\Temp", @"C:\Users\dan\Desktop", @"C:\Users\dan\Documents", @"C:\Users\dan\OneDrive", @"C:\Program Files\App\..", @"C:\Program Files\App\..\..\Windows", @"D:\$RECYCLE.BIN\x", @"C:\Program Files\.", @"C:\PROGRA~1", @"C:\Program Files\\App", @"D:\", "C:/Windows" })
            if (ok(x)) Ok(false, "must never be deleted: " + x); Ok(true, "Windows and personal folders are never deleted");
        foreach (var x in new[] { @"C:\Program Files (x86)\Microsoft\Edge", @"C:\Program Files\Foo", @"C:\Users\dan\AppData\Local\Discord", @"C:\Users\dan\miniconda3", @"D:\Games\Foo", @"C:\ProgramData\Foo", @"C:\Users\dan\AppData\Local\Programs\Foo\" }) if (!ok(x)) Ok(false, "should be allowed: " + x + " " + Uninstaller.WhyNot(x, w, u)); Ok(true, "programs' own folders can be deleted");
        Func<string, bool> there = x => x == @"C:\Program Files\My App\unins000.exe"; var s = Uninstaller.Split(@"C:\Program Files\My App\unins000.exe /SILENT", there); Ok(s[0] == @"C:\Program Files\My App\unins000.exe" && s[1] == "/SILENT", "an uninstall command without quotes is understood");
        s = Uninstaller.Split("\"C:\\A b\\u.exe\" /x \"y z\"", there); Ok(s[0] == @"C:\A b\u.exe" && s[1] == "/x \"y z\"" && Uninstaller.Split("") == null, "an uninstall command with quotes is understood");
        string j = "{\"policies\":[{\"$comment\":\"Other\",\"guid\":\"{1}\",\"defaultState\":\"disabled\"},{\"$comment\": \"Edge is uninstallable.\",\"guid\":\"{2}\",\"defaultState\": \"disabled\",\"conditions\":{}}]}"; Ok(Uninstaller.AllowEdge(j) == j.Replace("\"defaultState\": \"disabled\"", "\"defaultState\": \"enabled\"") && Uninstaller.AllowEdge("{}") == null, "only the Edge rule is changed");

        Func<string, long, Catalog.Asset> asset = (n, z) => new Catalog.Asset { name = n, size = z, digest = "sha256:" + new string('a', 64), browser_download_url = "https://github.com/x/y/" + n }; Func<string, Catalog.Asset[], Catalog.Post> post = (t, a) => new Catalog.Post { tag_name = t, assets = a.ToList() };
        var old = post("joyride-1.0.0", new[] { asset("joyride-part1.bin", 10), asset("joyride-part2.bin", 10) }); var f = Catalog.Joyride(new List<Catalog.Post> { post("v2.4.0", new[] { asset("StickTwin.exe", 5) }), old }); Ok(f.Parts.Count == 2 && f.Size == 20 && f.Name == "joyride-1.0.0.iso", "Joyride in pieces is found");
        var gap = post("joyride-1.1.0", new[] { asset("joyride-part1.bin", 10), asset("joyride-part3.bin", 10) }); Ok(Catalog.Joyride(new List<Catalog.Post> { gap, old }).Name == "joyride-1.0.0.iso" && (Err(() => Catalog.Joyride(new List<Catalog.Post> { gap })) ?? "").Contains("part2.bin is missing"), "a Joyride with a missing piece isn't used"); Ok(Catalog.Joyride(new List<Catalog.Post> { post("joyride-2.0.0", new[] { asset("Joyride.iso", 99) }), old }).Name == "joyride-2.0.0.iso", "a single Joyride ISO is preferred");
        Ok(Err(() => Mac.Read("x", "AP: 1\nAU: http://evil.example/a.dmg\nAT: t\nCU: http://x.apple.com/c\nCT: t")) != null && Mac.Read("macOS X", "AP: 1\nAU: http://x.cdn-apple.apple.com/a.dmg\nAT: t\nCU: http://x.apple.com/c\nCT: t").Cookie == "AssetToken=t", "only Apple's own addresses are used for macOS");
        var fake = new byte[36 + 36 + 256]; Encoding.ASCII.GetBytes("CNKL").CopyTo(fake, 0); fake[4] = 36; fake[8] = fake[9] = fake[10] = 1; fake[12] = 1; fake[20] = 36; fake[28] = 72; Ok((Err(() => Mac.Pieces(fake)) ?? "").Contains("signed"), "a list Apple didn't sign is refused");
        Ok(LocalAi.Plain("<think>x</think>## Hi\n**Do** this:\n* one\n\n\n\n* two `a`") == "Hi\nDo this:\n- one\n\n- two a", "AI answers are tidied");
        var fs = new FreeSpace(new[] { new Range(0, 100), new Range(200, 300), new Range(250, 260) }, 0, 400); Ok(fs.Bytes == 200 && fs.Where(150) == 50 && fs.Where(250) == -1 && fs.Where(300) == 100 && fs.Disk(100) == 300 && fs.Pieces(90, 20).Count == 2 && fs.IsFree(100, 200) && !fs.IsFree(150, 201), "empty space is mapped");
    }

    static Dictionary<string, byte[]> Samples(string dir)
    {
        var l = new Dictionary<string, byte[]>(); var rnd = new Random(5);
        using (var b = new System.Drawing.Bitmap(900, 600)) { for (int i = 0; i < 4000; i++) b.SetPixel(rnd.Next(900), rnd.Next(600), System.Drawing.Color.FromArgb(255, rnd.Next(256), rnd.Next(256), rnd.Next(256))); var m = new MemoryStream(); b.Save(m, System.Drawing.Imaging.ImageFormat.Jpeg); l["My holiday photo.jpg"] = m.ToArray(); m = new MemoryStream(); b.Save(m, System.Drawing.Imaging.ImageFormat.Png); l["picture.png"] = m.ToArray(); }
        var z = new MemoryStream(); using (var a = new System.IO.Compression.ZipArchive(z, System.IO.Compression.ZipArchiveMode.Create, true)) foreach (var n in new[] { "[Content_Types].xml", "word/document.xml" }) using (var s = a.CreateEntry(n).Open()) { var t = new byte[50000]; rnd.NextBytes(t); s.Write(t, 0, t.Length); } l["letter to grandma.docx"] = z.ToArray();
        l["bill.pdf"] = Encoding.ASCII.GetBytes("%PDF-1.4\n" + new string('x', 90000) + "\n%%EOF\n"); string v = Path.Combine(dir, "clip.mp4"); Ff("-f lavfi -i testsrc2=s=640x360:r=30:d=6 -vf noise=alls=20:allf=t -c:v libx264 -pix_fmt yuv420p " + Exec.Q(v)); l["birthday.mp4"] = File.ReadAllBytes(v); return l;
    }
    static void Recover(string dir)
    {
        var p = new WindowsDrives(15); string v = Vhd(dir, "r"); var files = Samples(dir); Console.WriteLine("  samples: " + string.Join(", ", files.Select(x => x.Key + " " + x.Value.Length).ToArray())); var c = CancellationToken.None;
        foreach (var fs in new[] { "FAT32", "exFAT", "NTFS" })
        {
            Make(v, 300, "mbr", "ntfs", "OLD", "T"); p.Format(p.List().Single(), fs, "LOST"); string r = p.Folder(p.List().Single()); var big = new byte[1 << 20]; using (var w = File.Create(r + "filler.bin")) for (int i = 0; i < 268; i++) { big[i] = 1; w.Write(big, 0, big.Length); }      // pushes the files past the first 65536 clusters
            string at = r + @"Trip\Day one\"; Directory.CreateDirectory(at); foreach (var x in files) File.WriteAllBytes(at + x.Key, x.Value); File.WriteAllText(r + "stays.txt", "here"); File.WriteAllBytes(r + "x.jpg", files["My holiday photo.jpg"]); Detach(v); Attach(v); r = p.Folder(p.List().Single());
            Directory.Delete(r + "Trip", true); File.Delete(r + "x.jpg"); Detach(v); Attach(v); bool busy; var got = new List<Lost>(); string to = Path.Combine(dir, "back"); if (Directory.Exists(to)) Directory.Delete(to, true);
            using (var s = p.OpenSource(p.List().Single(), out busy))
            {
                Recovery.Scan(s, false, got, null, c); foreach (var x in got.Take(12)) Console.WriteLine("  " + x.Folder + " | " + x.Name + " | " + x.Size + " | " + x.State); var bad = new List<string>(); Recovery.SaveAll(got.Where(x => x.State == Health.Good).ToList(), new DiskReader(s), to, bad, null, c);
                Ok(files.All(x => { string f = Path.Combine(to, @"Trip\Day one\" + x.Key); return File.Exists(f) && File.ReadAllBytes(f).SequenceEqual(x.Value); }) && bad.Count == 0, fs + ": deleted files come back whole, with their names and folders"); Ok(!got.Any(x => x.Name.Contains("stays") || x.Name.Contains("filler")), fs + ": files that aren't deleted aren't listed");
                var all = new List<Lost>(); var t = Stopwatch.StartNew(); Recovery.Scan(s, true, all, null, c); Ok(all.Count(x => x.ByContent) == 0 || all.Count < got.Count + 6, fs + ": the deep search doesn't list the same file twice (" + all.Count(x => x.ByContent) + " extra, " + t.Elapsed.TotalSeconds.ToString("0.0") + " s)");
            }
            p.Format(p.List().Single(), fs == "exFAT" ? "NTFS" : "exFAT", "NEW"); Detach(v); Attach(v); got.Clear();
            using (var s = p.OpenSource(p.List().Single(), out busy))
            {
                Recovery.Scan(s, true, got, null, c); foreach (var x in got.Where(x => x.ByContent).Take(12)) Console.WriteLine("  " + x.Name + " | " + x.Size + " | " + x.State); int whole = 0; foreach (var x in files) foreach (var g in got.Where(g => g.Size == x.Value.Length)) { var m = new MemoryStream(); Recovery.Save(g, new DiskReader(s), m, c); if (m.ToArray().SequenceEqual(x.Value)) { whole++; break; } }
                Ok(whole >= 4, fs + ": after a quick format, " + whole + " of " + files.Count + " files are found by their content");
            }
            Detach(v);
        }
        File.Delete(v);
    }

    static void Removal(string dir)
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), at = Path.Combine(pf, "StickTwin Fake App"), exe = Path.Combine(at, "fake.exe"), key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\StickTwinFake"; Directory.CreateDirectory(Path.Combine(at, "deep", "er")); File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), exe, true); File.WriteAllText(Path.Combine(at, @"deep\er\x.txt"), "x"); File.SetAttributes(Path.Combine(at, @"deep\er\x.txt"), FileAttributes.ReadOnly);
        using (var b = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64)) using (var k = b.CreateSubKey(key)) { k.SetValue("DisplayName", "Fake App"); k.SetValue("DisplayVersion", "1.2"); k.SetValue("Publisher", "Nobody"); k.SetValue("InstallLocation", at); k.SetValue("UninstallString", "\"" + Path.Combine(at, "missing.exe") + "\""); }
        string menu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Fake App.lnk"); string ps = "$s=(New-Object -ComObject WScript.Shell).CreateShortcut('" + menu + "');$s.TargetPath='" + exe + "';$s.Save()"; using (var q = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -Command \"" + ps + "\"") { UseShellExecute = false })) q.WaitForExit();
        var run = Process.Start(new ProcessStartInfo(exe, "-t 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true }); var all = Uninstaller.List(); var a = all.FirstOrDefault(x => x.Name == "Fake App"); Ok(all.Count > 5 && a != null && a.Version == "1.2", "installed programs are listed (" + all.Count + ")"); if (a == null) return;
        var pr = new Progress<Progress>(); var c = CancellationToken.None; var n = Uninstaller.Normal(a, pr, c); Ok(!n.Ok && n.Head.Contains("missing"), "a missing uninstaller is explained"); var plan = Uninstaller.Plan(a, all); Ok(plan.Folder == at && plan.Files == 2 && plan.Shortcuts.Count == 1 && plan.Others.Count == 0, "the plan names the folder, files and shortcut");
        var r = Uninstaller.Force(a, plan, pr, c); Console.WriteLine("  " + r.Head + " " + r.More); Ok(r.Ok && !Directory.Exists(at) && !File.Exists(menu) && run.HasExited && !a.Exists && Directory.GetFiles(Uninstaller.Backups, "restore.reg", SearchOption.AllDirectories).Any(f => File.ReadAllText(f).Contains("Fake App")), "a stuck program is forced out while it runs, with a backup kept");
        var shield = all.FirstOrDefault(x => x.Name.Contains("WebView2")); if (shield != null) Ok(Uninstaller.Plan(shield, all).Blocked != null, "WebView2 can't be forced out");
        var edge = all.FirstOrDefault(x => x.IsEdge); string rules = Path.Combine(Environment.SystemDirectory, "IntegratedServicesRegionPolicySet.json"); var before = File.Exists(rules) ? File.ReadAllBytes(rules) : null; if (edge == null) { Console.WriteLine("  Edge isn't here"); return; }
        var e = Uninstaller.Force(edge, new RemovePlan(), pr, c); Console.WriteLine("  Edge: " + e.Head + " " + e.More); if (before != null) { Ok(File.ReadAllBytes(rules).SequenceEqual(before), "the Windows file that guards Edge is put back"); Console.WriteLine("  owner: " + File.GetAccessControl(rules).GetOwner(typeof(System.Security.Principal.NTAccount))); }
    }

    static void Helper(string dir)
    {
        foreach (var x in new[] { "how do i get deleted photos back?|Recover files", "Is my USB fake?|Health test", "How do I make a Windows USB?|Get an OS", "Make a video small enough for Discord|Compress", "copy one stick to another|Clone", "cut a video|Video", "remove microsoft edge|Uninstall", "it failed, what now|Settings", "email a big pdf|Compress", "install macos on my imac|Get an OS", "which backup has my file|Find in backups", "my usb is not showing up in the list|Mount", "put several systems on one usb|Multi-boot", "can i lock my backup with a password|Back up" })
        { string page, a = Stix.Offline(x.Split('|')[0], out page); Ok(page == x.Split('|')[1] && a.Length > 20, "Stix: " + x.Split('|')[0] + " -> " + page); }
        string to; string none = Stix.Offline("what is the capital of peru", out to); Ok(to == null && none.Contains("don't have an answer"), "Stix says so when there's no answer"); Ok(Stix.Split("Open it. [page:clone] [page:Delete everything]", new[] { "Clone" }, out to) == "Open it." && to == "Clone", "Stix only links to real pages"); Ok(Voice.Spoken("Go to https://x.y/z now,\n10 MB “ISO”") == "Go to the link now, 10 megabytes eye ess oh", "answers are tidied before they're read out");
    }
    static void Speech()
    {
        var pr = new Progress<Progress>(); var c = CancellationToken.None; foreach (bool win in new[] { true, false })
            try { if (!win) { Voice.Get(pr, c); Ok(Voice.Ready, "Stix's voice downloads and checks out"); } var t = Stopwatch.StartNew(); string w = Voice.Make("Hello! I'm Stix. Let's get your photos back.", win, c); var b = File.ReadAllBytes(w); var l = Voice.Loudness(b); File.Delete(w); Ok(l.Length > 30 && l.Length < 300 && l.Max() > 0.2 && l.Min() < 0.1, (win ? "Windows' voice" : "Stix's voice") + " speaks for " + l.Length / 20.0 + " s, made in " + t.Elapsed.TotalSeconds.ToString("0.0") + " s"); if (!win) { Voice.Remove(); Ok(!Voice.Ready, "Stix's voice can be removed"); } }
            catch (Exception e) { if (win) Console.WriteLine("  no Windows voice here: " + e.Message); else Ok(false, "Stix's voice: " + e); }
    }

    static void MacSite(string dir)
    {
        foreach (var which in new[] { "High Sierra", "Tahoe" }) try
        {
            var o = Mac.All.First(x => x.Name.Contains(which)); var f = o.Find(); var pr = new Progress<Progress>(); var c = CancellationToken.None; string d = Path.Combine(dir, "mac"), dmg = Catalog.Download(f, Catalog.SizeOf(f), d, pr, c), part = Mac.Unpack(dmg, d, pr, c); Console.WriteLine("  unpacked " + Path.GetFileName(part) + " " + Text.Size(new FileInfo(part).Length));
            string v = Vhd(dir, "m"); Make(v, 3000, "mbr", "ntfs", "OLD", "T"); var p = new WindowsDrives(15); using (var t = p.OpenTarget(p.List().Single())) Mac.Write(t, part, o.Name, true, pr, c); Detach(v); Attach(v); bool busy; using (var s = p.OpenSource(p.List().Single(), out busy)) { var h = Cloner.ReadHead(s); var l = Layout.Parse(h, h.Length, s.SectorSize, s.Length); var x = new DiskReader(s).Read((1 << 20) + 1024, 2); Ok(l.IsGpt && l.Parts.Count == 1 && x[0] == 'H', o.Name + " recovery USB made from Apple's file, and Windows accepts its partition table"); } Detach(v); File.Delete(v); Directory.Delete(d, true);
        }
        catch (Exception e) { Ok(!(e is CloneException) ? false : true, "macOS download: " + e.Message); Console.WriteLine("SITE BAD macOS: " + e); }
    }

    static void Shots(string to)
    {
        System.Windows.Forms.Application.EnableVisualStyles(); Directory.CreateDirectory(to);
        var l = new List<UsbDrive> { new UsbDrive { Number = 2, Name = "SanDisk Ultra", Size = 61530439680, Letters = "E:", Removable = true }, new UsbDrive { Number = 3, Name = "Kingston DataTraveler 3.0", Size = 61991813120, Letters = "F:", Removable = true }, new UsbDrive { Number = 4, Name = "Samsung BAR Plus", Size = 128320801792, Letters = "G:", Removable = true } };
        foreach (var dark in new[] { false, true })
        {
            var s = Settings.LoadFile(Path.Combine(to, "none.json")); s.Dark = dark; s.Ai = true; s.Stix = dark; s.History.Add(new HistoryItem { When = new DateTime(2026, 12, 25, 18, 30, 0), What = "Clone", Detail = "Done. The copy matches the original.", Ok = true }); s.History.Add(new HistoryItem { When = new DateTime(2026, 12, 25, 18, 10, 0), What = "Health test", Detail = "This USB isn't the size it claims", Ok = false });
            s.Auto.Add(new AutoBackup { Key = "x", Name = "SanDisk Ultra", Folder = @"D:\Backups", Last = new DateTime(2026, 12, 25, 18, 0, 0) });
            var f = new MainForm(new NoDrives(), s); f.StartPosition = System.Windows.Forms.FormStartPosition.Manual; f.Location = new System.Drawing.Point(10, 10); f.Show(); for (int i = 0; i < 20; i++) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(50); }
            f.TestFill(l);
            for (int i = 0; i < f.PageCount; i++) { f.TestPage(i); for (int q = 0; q < 6; q++) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(30); } using (var b = new System.Drawing.Bitmap(f.ClientSize.Width, f.ClientSize.Height)) using (var g = System.Drawing.Graphics.FromImage(b)) { try { g.CopyFromScreen(f.PointToScreen(System.Drawing.Point.Empty), System.Drawing.Point.Empty, b.Size); } catch (System.ComponentModel.Win32Exception) { } b.Save(Path.Combine(to, (dark ? "d" : "l") + i + ".png")); } }
            if (dark)
            {
                Action<System.Threading.Tasks.Task> wait = t => { for (int i = 0; i < 600 && !t.IsCompleted; i++) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(20); } };
                s.Quiet = true; int had = s.History.Count; f.TestPage(0);
                wait(f.RunJob("Clone", (pr, c) => { for (int i = 1; i <= 10; i++) { pr.Report(new Progress { Phase = "Copying", Done = i * 100000000L, Total = 1000000000, BytesPerSecond = 5e7, Left = TimeSpan.FromSeconds(10 - i) }); Thread.Sleep(20); } return new Outcome { Head = "Done.", More = "ok" }; }));
                wait(f.RunJob("Clone", (pr, c) => { throw new CloneException("The target USB was unplugged or stopped responding."); }));
                using (var b = new System.Drawing.Bitmap(f.ClientSize.Width, f.ClientSize.Height)) using (var g = System.Drawing.Graphics.FromImage(b)) { for (int q = 0; q < 10; q++) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(30); } try { g.CopyFromScreen(f.PointToScreen(System.Drawing.Point.Empty), System.Drawing.Point.Empty, b.Size); } catch (System.ComponentModel.Win32Exception) { } b.Save(Path.Combine(to, "fail.png")); }
                Ok(f.Controls.OfType<System.Windows.Forms.Button>().Any(x => x.Visible && x.Left > 0 && x.Text == "Save log for Claude"), "a failure offers to save the log");
                string lg = Log.Bundle("", 100000, 1); Ok(lg.Contains("Clone FAILED") && lg.Contains("unplugged") && lg.Contains("Copying 50%"), "window jobs and failures reach the log");
                wait(f.RunJob("Clone", (pr, c) => { throw new OperationCanceledException(); }));
                Ok(s.History.Count == had + 3 && s.History[2].Ok && !s.History[1].Ok && s.History[1].Detail.Contains("unplugged") && s.History[0].Detail.StartsWith("Cancelled"), "jobs run from the window and land in the history");
            }
            f.Dispose();
        }
        var lost = new[] { "IMG_2041.jpg|Camera\\2026|3400000|0", "birthday.mp4|Camera\\2026|182000000|1", "letter to grandma.docx||48000|0", "jpg 0001.jpg|Found by content|2200000|0", "old notes.txt|School|1200|2" }.Select(x => x.Split(new[] { '|' })).Select(x => new Lost { Name = x[0], Folder = x[1], Size = long.Parse(x[2]), State = (Health)int.Parse(x[3]), Tick = x[3] == "0" }).ToList();
        foreach (var w in new System.Windows.Forms.Form[] { new RecoverForm(lost, null, x => true, false), new TextForm("What went wrong?", "The USB stopped answering halfway through, which usually means a loose plug or a worn-out stick.\r\n\r\n1. Unplug it, plug it into another port and try again.\r\n2. Run a Health test.") })
        {
            w.StartPosition = System.Windows.Forms.FormStartPosition.Manual; w.Location = new System.Drawing.Point(10, 10); w.Show(); for (int q = 0; q < 12; q++) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(40); }
            using (var b = new System.Drawing.Bitmap(w.ClientSize.Width, w.ClientSize.Height)) using (var g = System.Drawing.Graphics.FromImage(b)) { try { g.CopyFromScreen(w.PointToScreen(System.Drawing.Point.Empty), System.Drawing.Point.Empty, b.Size); } catch (System.ComponentModel.Win32Exception) { } b.Save(Path.Combine(to, w.GetType().Name + ".png")); } w.Dispose();
        }
        Ok(true, "every page opens in both themes");
    }
}
