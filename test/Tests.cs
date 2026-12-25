// Runs on real Windows after every upload. Uses virtual disks, so no real drive is touched.
using System; using System.Collections.Generic; using System.Diagnostics; using System.IO; using System.Linq; using System.Net; using System.Reflection; using System.Security.Cryptography; using System.Text; using System.Threading;
using StickTwin;

static class Tests
{
    static int fails;
    static void Ok(bool b, string n) { Console.WriteLine((b ? "PASS " : "FAIL ") + n); if (!b) fails++; }
    static string Err(Action a) { try { a(); return null; } catch (Exception e) { return e.Message; } }

    static int Main(string[] a)
    {
        string dir = Path.Combine(Path.GetTempPath(), "sticktwin-test"); Directory.CreateDirectory(dir);
        try
        {
            Updates(dir);
            if (a.Contains("--disks")) { Launch(dir, a[0]); Disks(dir); }
        }
        catch (Exception e) { Ok(false, "unexpected: " + e); }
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
    static CloneResult Go(IDriveProvider p, Mode m, UsbDrive from, UsbDrive to, string file, bool gz, bool skip)
    {
        bool busy; return Job.Run(p, m, from, to, file, gz, new CloneOptions { SkipEmptyEnd = skip }, null, CancellationToken.None, out busy);
    }

    static void Disks(string dir)
    {
        var normal = new WindowsDrives().List();
        Ok(true, "normal list works (" + normal.Count + " USB drives here)");
        var p = new WindowsDrives(15);
        foreach (var kind in new[] { "mbr", "gpt" })
        {
            string a = Vhd(dir, kind + "a"), b = Vhd(dir, kind + "b"), c = Vhd(dir, kind + "c"), img = Path.Combine(dir, kind + ".img");
            foreach (var v in new[] { a, b, c }) if (File.Exists(v)) File.Delete(v);
            DiskPart("create vdisk file=\"" + a + "\" maximum=100 type=fixed", "attach vdisk", "convert " + kind, "create partition primary size=60", "format fs=ntfs quick label=SOURCE", "assign letter=S");
            DiskPart("create vdisk file=\"" + b + "\" maximum=90 type=fixed", "attach vdisk", "convert mbr", "create partition primary", "format fs=ntfs quick label=TARGET", "assign letter=T");
            Thread.Sleep(3000);
            var data = new byte[20000000]; new Random(7).NextBytes(data); File.WriteAllBytes(@"S:\big.bin", data); File.WriteAllText(@"S:\hello.txt", "hello"); File.WriteAllText(@"T:\precious.txt", "keep");

            var from = At(p, "S"); var to = At(p, "T");
            Console.WriteLine("  " + from + "   ->   " + to);
            Ok(new WindowsDrives().List().Count == normal.Count, kind + ": other kinds of disk are not listed");
            Ok(p.DisksOf(@"S:\hello.txt").Contains(from.Number), kind + ": finds the disk a file is on");

            using (File.Open(@"T:\precious.txt", FileMode.Open, FileAccess.Read, FileShare.None))
            {
                string e = Err(() => Go(p, Mode.Clone, from, to, null, false, false));
                Ok(e != null && e.Contains("Nothing was erased"), kind + ": busy target refused");
            }
            Ok(File.ReadAllText(@"T:\precious.txt") == "keep", kind + ": refused target is untouched");

            var r = Go(p, Mode.Save, from, null, img + ".gz", true, true); Ok(r.Verified && File.Exists(img + ".gz"), kind + ": saved to a compressed file");
            r = Go(p, Mode.Save, from, null, img, false, false); Ok(r.Verified && new FileInfo(img).Length == from.Size, kind + ": saved to a full file");
            r = Go(p, Mode.Clone, from, to, null, false, false); Ok(r.Verified && r.Trimmed, kind + ": cloned to a smaller disk");
            Detach(a); Detach(b); Attach(b); Check(b, data, kind + ": clone");

            DiskPart("create vdisk file=\"" + c + "\" maximum=130 type=fixed", "attach vdisk", "convert gpt", "create partition primary", "format fs=ntfs quick label=OTHER", "assign letter=T"); Thread.Sleep(3000);
            r = Go(p, Mode.Write, null, At(p, "T"), img + ".gz", false, false); Ok(r.Verified, kind + ": wrote the file to a larger disk");
            Detach(b); Detach(c); Attach(c); Check(c, data, kind + ": restored"); Detach(c);
        }
    }
    static void Check(string vhd, byte[] data, string what)
    {
        DiskPart("select vdisk file=\"" + vhd + "\"", "select partition 1");
        string root = null;
        for (int i = 0; i < 20 && root == null; i++) { root = DriveInfo.GetDrives().Where(d => d.IsReady && d.VolumeLabel == "SOURCE").Select(d => d.Name).FirstOrDefault(); if (root == null) Thread.Sleep(500); }
        if (root == null) { DiskPart("select vdisk file=\"" + vhd + "\"", "select partition 1", "assign letter=V"); Thread.Sleep(1500); root = @"V:\"; }
        Ok(File.ReadAllText(root + "hello.txt") == "hello" && File.ReadAllBytes(root + "big.bin").SequenceEqual(data), what + " opens in Windows with every file intact");
    }
}
