// The Compress page: smaller videos, photos and music with FFmpeg, and zip, 7z and extracting with 7-Zip.
// Both tools are downloaded unchanged from their official releases when first needed. Originals are never changed.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace StickTwin
{
    public enum SqueezeMode { Smaller, Zip, SevenZip, Extract }
    public enum Quality { High, Balanced, Small, Fit }

    public class SqueezeJob
    {
        public List<string> Files = new List<string>(); public SqueezeMode Mode; public Quality Quality = Quality.Balanced;
        public int TargetMB = 10, Height; public bool H265, Gpu; public string Password, Folder;     // Height 0: keep. Folder null: next to the original
    }
    public class SqueezeResult { public long Before, After; public int Made; public List<string> Skipped = new List<string>(), Bad = new List<string>(), Out = new List<string>(); }

    public static class Rights
    {
        public static bool Admin { get { try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); } catch (Exception) { return false; } } }
    }

    /// <summary>Runs a command-line tool, feeding its text to the caller as it arrives.</summary>
    public static class Exec
    {
        /// <summary>When Windows is set to UTF-8, .NET puts an invisible mark (a BOM) in front of whatever a tool is sent,
        /// and 7-Zip would take it as part of the password. .NET only offers a switch for this to programs with a console.</summary>
        static void NoMark()
        {
            var f = typeof(Console).GetField("_inputEncoding", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static); if (f != null) f.SetValue(null, new UTF8Encoding(false));
            if (Console.InputEncoding.GetPreamble().Length > 0) throw new CloneException("The password couldn't be passed on safely, so nothing was made.");
        }

        public static int Run(string exe, string args, string input, Action<string> text, CancellationToken cancel, out string tail, string folder = null)
        {
            Log.Info("Running " + Path.GetFileName(exe) + " " + args);
            var i = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            if (folder != null) i.WorkingDirectory = folder; if (input != null) NoMark();
            var all = new StringBuilder(); var gate = new object();
            using (var p = Process.Start(i))
            {
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }
                Action<StreamReader> pump = r => { var b = new char[4096]; int n; while ((n = r.Read(b, 0, b.Length)) > 0) { string s = new string(b, 0, n); lock (gate) { all.Append(s); if (all.Length > 60000) all.Remove(0, 30000); if (text != null) text(s); } } };
                var a = new Thread(() => pump(p.StandardOutput)) { IsBackground = true }; var e = new Thread(() => pump(p.StandardError)) { IsBackground = true }; a.Start(); e.Start();
                try { if (input != null) { var u = new UTF8Encoding(false).GetBytes(input); p.StandardInput.BaseStream.Write(u, 0, u.Length); p.StandardInput.BaseStream.Flush(); } p.StandardInput.Close(); } catch (IOException) { }
                while (!p.WaitForExit(200)) if (cancel.IsCancellationRequested) { try { p.Kill(); } catch (Exception) { } p.WaitForExit(); cancel.ThrowIfCancellationRequested(); }
                a.Join(3000); e.Join(3000); lock (gate) tail = all.ToString();
                Log.Info("Finished with code " + p.ExitCode + (p.ExitCode == 0 ? "" : ":\n" + Log.Cut(tail, 3000))); return p.ExitCode;
            }
        }
        public static string Q(string s) { return "\"" + s + (s.EndsWith("\\") ? "\\" : "") + "\""; }
    }

    public static class Tool
    {
        static readonly OsFile ffmpeg = new OsFile { Name = "ffmpeg.zip", Url = "https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip", Sha256 = "b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd" };
        static readonly OsFile sevenSmall = new OsFile { Name = "7zr.exe", Url = "https://github.com/ip7z/7zip/releases/download/26.03/7zr.exe", Sha256 = "ad4c82fadcbdf93c03b4fc440f300509c7d60c5c2f4d183e35d9d70d6957037d" };
        static readonly OsFile sevenFull = new OsFile { Name = "7z-x64.exe", Url = "https://github.com/ip7z/7zip/releases/download/26.03/7z2603-x64.exe", Sha256 = "0859c524b8a63551848f0c246abddcb1d0b7b656b0fbfe879f8d85e61a9e6edd" };

        static readonly OsFile ghost = new OsFile { Name = "gs10080w64.exe", Label = "the PDF tool (only once)", Url = "https://github.com/ArtifexSoftware/ghostpdl-downloads/releases/download/gs10080/gs10080w64.exe", Sha256 = "52a91b8bf09298788d7a57b9206127026c23eacd75405f0a131e26dc381dce50" };

        /// <summary>With administrator rights the tools live where only administrators can change them; otherwise in the person's own folder.</summary>
        internal static string Home()
        {
            if (!Rights.Admin) { string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StickTwin", "tools"); Directory.CreateDirectory(d); return d; }
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "StickTwinTools"); var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            if (Directory.Exists(dir) && ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0 || !admins.Equals(Directory.GetAccessControl(dir).GetOwner(typeof(SecurityIdentifier))))) Directory.Delete(dir, (File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0);
            if (Directory.Exists(dir)) return dir;
            var s = new DirectorySecurity(); s.SetOwner(admins); s.SetAccessRuleProtection(true, false);
            foreach (var who in new[] { admins, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) }) s.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.CreateDirectory(dir, s); return dir;
        }
        static readonly object gate = new object();
        static string Fetch(OsFile f, string dir, IProgress<Progress> pr, CancellationToken c) { return Catalog.Download(f, Catalog.SizeOf(f), dir, pr, c); }

        public static string Ffmpeg(IProgress<Progress> pr, CancellationToken c)
        {
            lock (gate)
            {
                string dir = Home(), exe = Path.Combine(dir, "ffmpeg-9.1.exe"); if (File.Exists(exe)) return exe;
                string zip = Fetch(ffmpeg, dir, pr, c); pr.Report(new Progress { Phase = "Unpacking the video tool" });
                using (var a = ZipFile.OpenRead(zip)) { var e = a.Entries.First(x => x.Name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase)); e.ExtractToFile(exe + ".new", true); }
                File.Move(exe + ".new", exe); File.Delete(zip); return exe;
            }
        }
        public static string Ghost(IProgress<Progress> pr, CancellationToken c)
        {
            string seven = Seven(pr, c);
            lock (gate)
            {
                string home = Home(), dir = Path.Combine(home, "ghostscript-10.08"), exe = Path.Combine(dir, "bin", "gswin64c.exe"), tmp = dir + ".new", o; if (File.Exists(exe)) return exe;
                string got = Fetch(ghost, home, pr, c); pr.Report(new Progress { Phase = "Unpacking the PDF tool" }); if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
                if (Exec.Run(seven, "x -y -o" + Exec.Q(tmp) + " " + Exec.Q(got), null, null, c, out o) != 0 || !File.Exists(Path.Combine(tmp, "bin", "gswin64c.exe"))) throw new CloneException("The PDF tool couldn't be unpacked."); if (Directory.Exists(dir)) Directory.Delete(dir, true); Directory.Move(tmp, dir); File.Delete(got); return exe;
            }
        }
        public static string Seven(IProgress<Progress> pr, CancellationToken c)
        {
            lock (gate)
            {
                string home = Home(), dir = Path.Combine(home, "7zip-26.03"), exe = Path.Combine(dir, "7z.exe"); if (File.Exists(exe)) return exe;
                string small = Fetch(sevenSmall, home, pr, c), full = Fetch(sevenFull, home, pr, c), o, tmp = dir + ".new"; if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
                if (Exec.Run(small, "x -y -o" + Exec.Q(tmp) + " " + Exec.Q(full) + " 7z.exe 7z.dll License.txt", null, null, c, out o) != 0) throw new CloneException("The zip tool couldn't be unpacked.");
                if (Directory.Exists(dir)) Directory.Delete(dir, true); Directory.Move(tmp, dir); File.Delete(small); File.Delete(full); return exe;
            }
        }
    }

    public static class Squeeze
    {
        static readonly string[] video = { ".mp4", ".mkv", ".mov", ".avi", ".webm", ".wmv", ".m4v", ".mpg", ".mpeg", ".ts", ".m2ts", ".flv", ".3gp" }, photo = { ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp" }, music = { ".mp3", ".wav", ".flac", ".m4a", ".aac", ".ogg", ".opus", ".wma", ".aiff" };
        public static readonly string[] Archives = { ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".cab", ".iso" };
        static bool Is(string f, string[] l) { return l.Contains(Path.GetExtension(f).ToLowerInvariant()); }
        public static bool IsArchive(string f) { return File.Exists(f) && Is(f, Archives); }
        public static bool IsPdf(string f) { return Is(f, new[] { ".pdf" }); } public static bool IsVideo(string f) { return Is(f, video); } public static bool IsSong(string f) { return Is(f, music); }
        public static bool IsMedia(string f) { return IsPdf(f) || Is(f, video) || Is(f, photo) || Is(f, music); }

        static string Inv(double d, string f = "0.###") { return d.ToString(f, CultureInfo.InvariantCulture); }
        public static string Free(string dir, string name, string ext) { string p = Path.Combine(dir, name + ext); for (int i = 2; File.Exists(p) || Directory.Exists(p); i++) p = Path.Combine(dir, name + " " + i + ext); return p; }
        static long SizeOf(string p) { try { return File.Exists(p) ? new FileInfo(p).Length : Directory.GetFiles(p, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length); } catch (Exception) { return 0; } }

        public static SqueezeResult Run(SqueezeJob j, IProgress<Progress> pr, CancellationToken c, Func<string, string> askPassword)
        {
            Log.Info("Compress: " + j.Mode + ", " + j.Quality + (j.Quality == Quality.Fit ? " " + j.TargetMB + " MB" : "") + ", height " + j.Height + ", H.265 " + j.H265 + ", graphics card " + j.Gpu + ", password " + (j.Password != null) + "\n  " + string.Join("\n  ", j.Files.Take(50).ToArray()));
            var r = new SqueezeResult(); var files = j.Files.Where(f => File.Exists(f) || Directory.Exists(f)).ToList(); if (files.Count == 0) throw new CloneException("Those files aren't there any more.");
            if (j.Folder != null) Directory.CreateDirectory(j.Folder);
            if (j.Mode == SqueezeMode.Zip || j.Mode == SqueezeMode.SevenZip) { Pack(j, files, r, pr, c); return r; }
            if (j.Mode == SqueezeMode.Extract)
            {
                foreach (var f in files) { if (Directory.Exists(f)) { r.Skipped.Add(Path.GetFileName(f) + " is a folder"); continue; } One(r, f, () => Unpack(j, f, r, pr, c, askPassword)); }
                return r;
            }
            var media = new List<string>(); foreach (var f in files) if (Directory.Exists(f)) media.AddRange(Directory.GetFiles(f, "*", SearchOption.AllDirectories).Where(IsMedia)); else if (IsMedia(f)) media.Add(f); else r.Skipped.Add(Path.GetFileName(f) + " isn't a video, photo, song or PDF. Use a zip for it");
            for (int i = 0; i < media.Count; i++)
            {
                string f = media[i], note = media.Count > 1 ? " (" + (i + 1) + " of " + media.Count + ")" : "";
                One(r, f, () =>
                {
                    string dir = j.Folder ?? Path.GetDirectoryName(f), name = Path.GetFileNameWithoutExtension(f) + " (small)", made = null;
                    string part = Path.Combine(dir, ".sticktwin-" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        string ext; if (Is(f, photo)) { pr.Report(new Progress { Phase = "Making " + Path.GetFileName(f) + " smaller" + note, Done = i, Total = media.Count, Plain = true }); ext = Photo(j, f, ref part, pr, c); } else if (IsPdf(f)) ext = Pdf.Shrink(j, f, part, pr, c); else ext = Media(j, f, ref part, note, pr, c);
                        long a = new FileInfo(f).Length, b = new FileInfo(part).Length;
                        if (b >= a * 0.97) { r.Skipped.Add(Path.GetFileName(f) + " is already about as small as it gets"); return; }
                        made = Free(dir, name, ext); File.Move(part, made); try { File.SetLastWriteTime(made, File.GetLastWriteTime(f)); } catch (Exception) { }
                        r.Before += a; r.After += b; r.Made++; r.Out.Add(made);
                    }
                    finally { try { if (File.Exists(part)) File.Delete(part); } catch (IOException) { } }
                });
            }
            return r;
        }
        static void One(SqueezeResult r, string f, Action work)
        {
            try { work(); } catch (OperationCanceledException) { throw; } catch (Exception e) { Log.Error("Couldn't do " + f, e); r.Bad.Add(Path.GetFileName(f) + ": " + e.Message); }
        }

        // ---- archives
        static Action<string> Percent(string phase, IProgress<Progress> pr) { return s => { var m = Regex.Matches(s, @"(\d{1,3})%"); if (m.Count > 0) pr.Report(new Progress { Phase = phase, Done = int.Parse(m[m.Count - 1].Groups[1].Value), Total = 100, Plain = true }); }; }

        /// <summary>Null when the password can be used. Zip files only understand plain characters.</summary>
        public static string PasswordProblem(SqueezeMode m, string pw) { return m == SqueezeMode.Zip && (pw.Any(x => x < 32 || x > 126) || pw.Length > 99) ? "Zip passwords can only use plain letters, numbers and symbols, up to 99. Pick another one, or make a 7z file instead." : null; }

        static void Pack(SqueezeJob j, List<string> files, SqueezeResult r, IProgress<Progress> pr, CancellationToken c)
        {
            if (j.Password != null && PasswordProblem(j.Mode, j.Password) != null) throw new CloneException(PasswordProblem(j.Mode, j.Password));
            string z = Tool.Seven(pr, c), first = files[0].TrimEnd(new[] { '\\' }), dir = j.Folder ?? Path.GetDirectoryName(first), ext = j.Mode == SqueezeMode.Zip ? ".zip" : ".7z", o; if (string.IsNullOrEmpty(dir)) throw new CloneException("Pick a folder to save in first.");
            string name = files.Count == 1 ? Directory.Exists(first) ? Path.GetFileName(first) : Path.GetFileNameWithoutExtension(first) : Path.GetFileName(dir.TrimEnd(new[] { '\\' })); if (string.IsNullOrEmpty(name) || name.EndsWith(":")) name = "Archive";
            string part = Path.Combine(dir, ".sticktwin-" + Guid.NewGuid().ToString("N") + ext), list = Path.GetTempFileName();
            try
            {
                File.WriteAllLines(list, files.Select(f => f.TrimEnd(new[] { '\\' })).ToArray(), new UTF8Encoding(false));
                string level = j.Quality == Quality.High ? "3" : j.Quality == Quality.Small ? "9" : "5", lockit = j.Password == null ? "" : j.Mode == SqueezeMode.Zip ? " -p -mem=AES256" : " -p -mhe=on";
                int code = Exec.Run(z, "a -t" + ext.Substring(1) + " -mx=" + level + lockit + " -y -bsp1 -bb0 -scsUTF-8 -sccUTF-8 " + Exec.Q(part) + " @" + Exec.Q(list), j.Password == null ? null : j.Password + "\n" + j.Password + "\n", Percent("Packing " + name + ext, pr), c, out o);
                if (code > 1) throw new CloneException(o.IndexOf("Duplicate", StringComparison.OrdinalIgnoreCase) >= 0 ? "Two of these have the same name. Put them in a folder and pack that." : "The files couldn't be packed. " + Reason(o));
                if (code == 1) r.Bad.Add("Some files were in use or couldn't be read, so they aren't in the archive");
                if (Exec.Run(z, "t -y -bsp1 -sccUTF-8 " + Exec.Q(part), j.Password == null ? null : j.Password + "\n", Percent("Checking " + name + ext, pr), c, out o) != 0) throw new CloneException("The new archive didn't pass its check, so it was deleted. Your files are fine.");
                string to = Free(dir, name, ext); File.Move(part, to); r.Made = 1; r.Before = files.Sum(f => SizeOf(f)); r.After = new FileInfo(to).Length; r.Out.Add(to);
            }
            finally { try { File.Delete(list); if (File.Exists(part)) File.Delete(part); } catch (IOException) { } }
        }
        static string Reason(string o) { var l = o.Split('\n').Select(x => x.Trim()).Where(x => x.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase) || x.Contains("denied") || x.Contains("space")).LastOrDefault(); return l ?? ""; }

        static void Unpack(SqueezeJob j, string f, SqueezeResult r, IProgress<Progress> pr, CancellationToken c, Func<string, string> ask)
        {
            string z = Tool.Seven(pr, c), dir = j.Folder ?? Path.GetDirectoryName(f), name = Path.GetFileNameWithoutExtension(f), to, o, pw = null; if (name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
            to = Free(dir, name, ""); bool ok = false;
            try
            {
                while (true)
                {
                    int code = Exec.Run(z, "x -y -bsp1 -sccUTF-8 -o" + Exec.Q(to) + " " + Exec.Q(f), (pw ?? "") + "\n"   /* not \r\n: 7-Zip would take the \r as part of the password */, Percent("Extracting " + Path.GetFileName(f), pr), c, out o);
                    if (code == 0) break;
                    if (!Regex.IsMatch(o, "password|encrypted", RegexOptions.IgnoreCase) || ask == null) throw new CloneException("It couldn't be extracted. It may be damaged or not a real archive.");
                    if (Directory.Exists(to)) Directory.Delete(to, true); pw = ask(Path.GetFileName(f) + (pw == null ? " is locked. Type its password." : ": that password didn't work. Try again.")); if (pw == null) throw new CloneException("Skipped, because it needs a password.");
                }
                var inside = Directory.GetFileSystemEntries(to);      // .tar.gz and friends hold one more layer
                if (inside.Length == 1 && inside[0].EndsWith(".tar", StringComparison.OrdinalIgnoreCase) && File.Exists(inside[0])) { if (Exec.Run(z, "x -y -bsp1 -sccUTF-8 -o" + Exec.Q(to) + " " + Exec.Q(inside[0]), null, null, c, out o) != 0) throw new CloneException("The inner part couldn't be extracted."); File.Delete(inside[0]); }
                ok = true; r.Made++; r.Before += SizeOf(f); r.After += SizeOf(to); r.Out.Add(to);
            }
            finally { if (!ok) try { if (Directory.Exists(to)) Directory.Delete(to, true); } catch (IOException) { } }
        }

        // ---- photos
        static string Photo(SqueezeJob j, string f, ref string part, IProgress<Progress> pr, CancellationToken c)
        {
            string from = f, tmp = null, o;
            try
            {
                if (Is(f, new[] { ".webp" })) { tmp = Path.GetTempFileName() + ".png"; if (Exec.Run(Tool.Ffmpeg(pr, c), "-hide_banner -y -i " + Exec.Q(f) + " -frames:v 1 " + Exec.Q(tmp), null, null, c, out o) != 0) throw new CloneException("This picture couldn't be read."); from = tmp; }
                using (var img = Image.FromFile(from))
                {
                    bool clear = HasHoles(img); long want = j.Quality == Quality.Fit ? j.TargetMB * 1000000L : 0; int most = j.Quality == Quality.Small ? 2560 : int.MaxValue, q = j.Quality == Quality.High ? 88 : j.Quality == Quality.Small ? 65 : 78;
                    for (; ; )
                    {
                        c.ThrowIfCancellationRequested(); SavePhoto(img, part, most, q, clear);
                        if (want == 0 || new FileInfo(part).Length <= want) return clear ? ".png" : ".jpg";
                        if (!clear && q > 45) q -= 12; else { int side = Math.Min(most, Math.Max(img.Width, img.Height)); if (side < 300) throw new CloneException("It can't be made that small."); most = side * 3 / 4; }
                    }
                }
            }
            catch (OutOfMemoryException) { throw new CloneException("This picture couldn't be read."); }
            finally { if (tmp != null) try { File.Delete(tmp); File.Delete(tmp.Substring(0, tmp.Length - 4)); } catch (IOException) { } }
        }
        static bool HasHoles(Image i)
        {
            if (!Image.IsAlphaPixelFormat(i.PixelFormat)) return false;
            using (var b = new Bitmap(i)) { var d = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb); try { var row = new byte[b.Width * 4]; for (int y = 0; y < b.Height; y++) { Marshal.Copy(new IntPtr(d.Scan0.ToInt64() + (long)y * d.Stride), row, 0, row.Length); for (int x = 3; x < row.Length; x += 4) if (row[x] < 255) return true; } return false; } finally { b.UnlockBits(d); } }
        }
        static void SavePhoto(Image img, string to, int most, int q, bool png)
        {
            double k = Math.Min(1, (double)most / Math.Max(img.Width, img.Height)); int w = Math.Max(1, (int)(img.Width * k)), h = Math.Max(1, (int)(img.Height * k));
            using (var b = new Bitmap(w, h, png ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb))
            {
                b.SetResolution(img.HorizontalResolution, img.VerticalResolution);
                using (var g = Graphics.FromImage(b)) { if (!png) g.Clear(Color.White); g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality; using (var a = new ImageAttributes()) { a.SetWrapMode(System.Drawing.Drawing2D.WrapMode.TileFlipXY); g.DrawImage(img, new Rectangle(0, 0, w, h), 0, 0, img.Width, img.Height, GraphicsUnit.Pixel, a); } }
                if (png) { b.Save(to, ImageFormat.Png); return; }
                foreach (var p in img.PropertyItems) try { b.SetPropertyItem(p); } catch (Exception) { }      // date, rotation, camera
                using (var e = new EncoderParameters(1)) { e.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)q); b.Save(to, ImageCodecInfo.GetImageEncoders().First(x => x.MimeType == "image/jpeg"), e); }
            }
        }

        // ---- video and music
        public class Info { public double Seconds; public int Width, Height; public bool Video, Audio; }
        public static Info Probe(string ff, string f, CancellationToken c)
        {
            string o; Exec.Run(ff, "-hide_banner -i " + Exec.Q(f), null, null, c, out o); var i = new Info(); var d = Regex.Match(o, @"Duration: (\d+):(\d+):(\d+(?:\.\d+)?)");
            if (d.Success) i.Seconds = int.Parse(d.Groups[1].Value) * 3600 + int.Parse(d.Groups[2].Value) * 60 + double.Parse(d.Groups[3].Value, CultureInfo.InvariantCulture);
            var v = Regex.Match(o, @"Stream #.*Video:(?!.*attached pic).*?[ ,](\d{2,5})x(\d{2,5})"); if (v.Success) { i.Video = true; i.Width = int.Parse(v.Groups[1].Value); i.Height = int.Parse(v.Groups[2].Value); } i.Audio = Regex.IsMatch(o, @"Stream #.*Audio:"); return i;
        }
        static string gpu; static bool gpuKnown;
        /// <summary>Finds a graphics card encoder that really works, by trying each one on a second of nothing.</summary>
        static string Gpu(string ff, CancellationToken c)
        {
            if (gpuKnown) return gpu; string o;
            foreach (var n in new[] { "nvenc", "amf", "qsv" }) if (Exec.Run(ff, "-hide_banner -f lavfi -i color=black:s=640x360:d=0.5 -pix_fmt yuv420p -c:v h264_" + n + " -f null -", null, null, c, out o) == 0) { gpu = n; break; }
            gpuKnown = true; Log.Info("Graphics card encoder: " + (gpu ?? "none")); return gpu;
        }

        static string Media(SqueezeJob j, string f, ref string part, string note, IProgress<Progress> pr, CancellationToken c)
        {
            string ff = Tool.Ffmpeg(pr, c), o, label = "Making " + Path.GetFileName(f) + " smaller" + note; var i = Probe(ff, f, c); if (!i.Video && !i.Audio || i.Seconds <= 0) throw new CloneException("It couldn't be read as a video or song.");
            bool song = Is(f, music) || !i.Video; string ext = song ? ".mp3" : ".mp4", to = part = part + ext, head = "-hide_banner -y -nostats -progress pipe:1 -i " + Exec.Q(f) + " ";
            Func<double, double, Action<string>> watch = (a, b) => { var keep = new StringBuilder(); return s => { keep.Append(s); var m = Regex.Matches(keep.ToString(), @"out_time_(?:us|ms)=(\d+)"); if (m.Count == 0) return; double at = double.Parse(m[m.Count - 1].Groups[1].Value, CultureInfo.InvariantCulture) / 1e6 / i.Seconds; if (keep.Length > 2000) keep.Remove(0, keep.Length - 500); pr.Report(new Progress { Phase = label, Done = (long)(1000 * (a + (b - a) * Math.Min(1, at))), Total = 1000, Plain = true }); }; };
            double size = j.TargetMB * 1e6 * 0.97, rate = size * 8 / i.Seconds;
            if (song)
            {
                int kb = j.Quality == Quality.Fit ? (int)Math.Min(320, rate / 1000) : j.Quality == Quality.High ? 192 : j.Quality == Quality.Small ? 96 : 128; if (kb < 24) throw new CloneException("It's too long to fit in " + j.TargetMB + " MB."); kb = new[] { 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 }.Last(x => x <= kb);
                if (Exec.Run(ff, head + "-map 0:a:0 -map_metadata 0 -c:a libmp3lame -b:a " + kb + "k" + (kb < 48 ? " -ac 1 -ar 22050" : "") + " " + Exec.Q(to), null, watch(0, 1), c, out o) != 0) throw new CloneException("This song couldn't be converted."); return ext;
            }
            int height = j.Height; string sound = i.Audio ? "-map 0:a:0 -c:a aac -b:a " : "";
            Func<string> scale = () => "-vf \"scale=-2:'trunc(min(" + (height == 0 ? 100000 : height) + ",ih)/2)*2'\" -pix_fmt yuv420p ";
            string tag = j.H265 ? "-tag:v hvc1 " : "", end = "-sn -dn -map_metadata 0 -movflags +faststart ";
            if (j.Quality != Quality.Fit)
            {
                int q = j.Quality == Quality.High ? 20 : j.Quality == Quality.Small ? 30 : 25; string a = sound == "" ? "" : sound + (j.Quality == Quality.Small ? "96k " : j.Quality == Quality.High ? "192k " : "128k ");
                string card = j.Gpu ? Gpu(ff, c) : null;
                if (card != null)
                {
                    string how = card == "nvenc" ? "-rc vbr -cq " + (q + 3) + " -b:v 0 -preset p5 " : card == "amf" ? "-rc cqp -qp_i " + (q + 1) + " -qp_p " + (q + 3) + " " : "-global_quality " + (q + 1) + " ";
                    if (Exec.Run(ff, head + "-map 0:v:0 " + scale() + "-c:v " + (j.H265 ? "hevc_" : "h264_") + card + " " + how + tag + a + end + Exec.Q(to), null, watch(0, 1), c, out o) == 0) return ext;
                    Log.Warn("The graphics card couldn't do it, using the processor");
                }
                if (Exec.Run(ff, head + "-map 0:v:0 " + scale() + "-c:v " + (j.H265 ? "libx265 -crf " + (q + 3) : "libx264 -crf " + q) + " -preset medium " + tag + a + end + Exec.Q(to), null, watch(0, 1), c, out o) != 0) throw new CloneException("This video couldn't be converted. " + (o.Contains("No space") ? "The drive is full." : "")); return ext;
            }
            // Fit a size: work out what each second may use, then go over the video twice to spend it well.
            int akb = !i.Audio ? 0 : rate > 1500000 ? 128 : rate > 500000 ? 96 : rate > 200000 ? 64 : 32; double v = rate - akb * 1000; if (v < 40000) throw new CloneException("It's too long to fit in " + j.TargetMB + " MB. Try a bigger size.");
            if (height == 0) height = v < 350000 ? 360 : v < 1000000 ? 480 : v < 2500000 ? 720 : v < 6000000 ? 1080 : 0; string log = Path.Combine(Path.GetTempPath(), "sticktwin-" + Guid.NewGuid().ToString("N"));
            try
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    string codec = (j.H265 ? "-c:v libx265 " : "-c:v libx264 ") + "-preset medium -b:v " + (int)v + " ", xl = Path.GetFileName(log), temp = Path.GetTempPath();
                    Func<int, string> pass = n => j.H265 ? "-x265-params \"pass=" + n + ":stats=" + xl + "\" " : "-pass " + n + " -passlogfile " + xl + " ";
                    if (Exec.Run(ff, head + "-map 0:v:0 " + scale() + codec + pass(1) + "-an -f null -", null, watch(0, 0.4), c, out o, temp) != 0 || Exec.Run(ff, head + "-map 0:v:0 " + scale() + codec + pass(2) + tag + (akb > 0 ? sound + akb + "k " : "") + end + Exec.Q(to), null, watch(0.4, 1), c, out o, temp) != 0) throw new CloneException("This video couldn't be converted.");
                    long got = new FileInfo(to).Length; if (got <= j.TargetMB * 1000000L) return ext; v *= 0.95 * j.TargetMB * 1e6 / got;
                }
                throw new CloneException("It couldn't be made to fit in " + j.TargetMB + " MB. Try a bigger size.");
            }
            finally { try { foreach (var x in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(log) + "*")) File.Delete(x); } catch (IOException) { } }
        }
    }

    /// <summary>The optional right-click entries. Only for the signed-in person, and only while switched on.</summary>
    public static class ShellMenu
    {
        const string Root = @"Software\Classes\", Name = "StickTwin", Ex = "StickTwinExtract"; static readonly string[] on = { @"*\shell\", @"Directory\shell\" };
        static string ExtKey(string x) { return @"SystemFileAssociations\" + x + @"\shell\"; }
        static void Verb(string key, string text, string exe, string args)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(Root + key)) { k.SetValue("MUIVerb", text); k.SetValue("Icon", "\"" + exe + "\""); k.SetValue("MultiSelectModel", "Player"); using (var c = k.CreateSubKey("command")) c.SetValue("", "\"" + exe + "\" " + args + " \"%1\""); }
        }
        public static bool IsOn { get { using (var k = Registry.CurrentUser.OpenSubKey(Root + on[0] + Name)) return k != null; } }
        public static void Set(string exe, bool want)
        {
            foreach (var p in on) Registry.CurrentUser.DeleteSubKeyTree(Root + p + Name, false);
            foreach (var x in Squeeze.Archives) Registry.CurrentUser.DeleteSubKeyTree(Root + ExtKey(x) + Ex, false);
            if (want)
            {
                foreach (var p in on)
                {
                    using (var k = Registry.CurrentUser.CreateSubKey(Root + p + Name)) { k.SetValue("MUIVerb", "StickTwin"); k.SetValue("Icon", "\"" + exe + "\""); k.SetValue("SubCommands", ""); k.SetValue("MultiSelectModel", "Player"); }
                    string s = p + Name + @"\shell\"; Verb(s + "1compress", "Compress…", exe, "--compress"); Verb(s + "2zip", "Make a zip", exe, "--zip"); Verb(s + "3seven", "Make a 7z (smallest)", exe, "--7z");
                }
                foreach (var x in Squeeze.Archives) Verb(ExtKey(x) + Ex, "Extract with StickTwin", exe, "--extract");
            }
            Log.Info("Right-click menu " + (want ? "on" : "off")); SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
        }
        /// <summary>If the app moved since the menu was switched on, point the menu at the new place.</summary>
        public static void Follow(string exe) { try { using (var k = Registry.CurrentUser.OpenSubKey(Root + on[0] + Name)) if (k != null && k.GetValue("Icon") as string != "\"" + exe + "\"") Set(exe, true); } catch (Exception e) { Log.Error("Right-click menu", e); } }
        [DllImport("shell32.dll")] static extern void SHChangeNotify(int e, int f, IntPtr a, IntPtr b);
    }

    public class SqueezeStart
    {
        public SqueezeMode Mode; public bool Go; public List<string> Files = new List<string>();
        static readonly string[] verbs = { "--compress", "--zip", "--7z", "--extract" };
        public static bool Wanted(string[] a) { return a.Length > 0 && verbs.Contains(a[0]); }

        /// <summary>Windows starts the app once per selected file. The first one collects the rest, so they all land in one window. Null: handed over.</summary>
        public static SqueezeStart Gather(string[] a, int quiet = 900)
        {
            var s = new SqueezeStart { Mode = a[0] == "--zip" ? SqueezeMode.Zip : a[0] == "--7z" ? SqueezeMode.SevenZip : a[0] == "--extract" ? SqueezeMode.Extract : SqueezeMode.Smaller, Go = a[0] != "--compress", Files = a.Skip(1).ToList() };
            string name = "StickTwin.Gather." + a[0].Substring(2) + "." + Process.GetCurrentProcess().SessionId + "." + Environment.UserName; bool first;
            for (int attempt = 0; attempt < 20; attempt++)
                using (var m = new Mutex(true, name, out first))
                {
                    if (first)
                    {
                        using (var p = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
                        {
                            var until = Stopwatch.StartNew();
                            while (until.ElapsedMilliseconds < 15000)
                            {
                                var w = p.BeginWaitForConnection(null, null); if (!w.AsyncWaitHandle.WaitOne(quiet)) break;
                                try { p.EndWaitForConnection(w); using (var r = new StreamReader(p, Encoding.UTF8, false, 1024, true)) foreach (var f in r.ReadToEnd().Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries)) s.Files.Add(f); } catch (IOException) { }
                                p.Disconnect();
                            }
                        }
                        m.ReleaseMutex(); s.Files = s.Files.Distinct(StringComparer.OrdinalIgnoreCase).ToList(); return s;
                    }
                    try { using (var p = new NamedPipeClientStream(".", name, PipeDirection.Out)) { p.Connect(400); var b = Encoding.UTF8.GetBytes(string.Join("\n", s.Files.ToArray())); p.Write(b, 0, b.Length); p.Flush(); p.WaitForPipeDrain(); return null; } } catch (TimeoutException) { } catch (IOException) { }
                }
            return s;
        }
    }

    /// <summary>For the small Compress window, which has nothing to do with drives and needs no administrator rights.</summary>
    public class NoUsb : IDriveProvider
    {
        static Exception No() { return new CloneException("Open StickTwin itself to work with USBs."); }
        public List<UsbDrive> List() { return new List<UsbDrive>(); } public HashSet<int> DisksOf(string p) { return new HashSet<int>(); } public ISource OpenSource(UsbDrive d, out bool u) { throw No(); } public ITarget OpenTarget(UsbDrive d) { throw No(); }
        public void KeepAwake(bool on) { Native.SetThreadExecutionState(on ? 0x80000001u : 0x80000000u); } public string Folder(UsbDrive d) { return null; } public void Format(UsbDrive d, string s, string l) { throw No(); } public void StretchNtfs(UsbDrive d) { throw No(); }
        public bool IsWindowsIso(string i) { return false; } public void MakeWindowsUsb(string i, UsbDrive d, bool v, IProgress<Progress> p, CancellationToken c) { throw No(); } public string Eject(UsbDrive d) { return ""; } public MultiInfo Multiboot(UsbDrive d) { return null; }
        public void SetUpMultiboot(UsbDrive d, bool u, IProgress<Progress> p, CancellationToken c) { throw No(); } public void AddSystem(UsbDrive d, string f, bool v, IProgress<Progress> p, CancellationToken c) { throw No(); } public string MountIso(string f) { throw No(); } public void UnmountIso(string f) { }
        public List<UsbPart> Parts(UsbDrive d) { return new List<UsbPart>(); } public void SetLetter(UsbPart p, char l) { } public void RemoveLetter(UsbPart p) { }
    }
}
