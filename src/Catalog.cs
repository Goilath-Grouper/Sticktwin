// "Get an OS": finds the newest version of each system on its own official site, downloads it and checks it.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace StickTwin
{
    public class OsFile
    {
        public string Url, Name, Sha256, Cookie, Label; public List<OsFile> Parts; public long Size;        // Parts: GitHub only takes files up to 2 GB, so a big one comes in pieces
        public Func<string, IProgress<Progress>, CancellationToken, bool> Check;                     // used instead of a fingerprint when a site signs its files another way
    }

    public class OsChoice
    {
        public string Name, About, Page; public bool Mac; public Func<OsFile> Find;      // Page: opened in the browser instead, when a site doesn't allow direct downloads
        public override string ToString() { return Name + " – " + About; }
    }

    public static class Catalog
    {
        [DataContract] class Fed { [DataMember] public string version, arch, link, variant, subvariant, sha256; }
        [DataContract] class Pop { [DataMember] public string url, sha_sum; }

        public static readonly List<OsChoice> All = new List<OsChoice>
        {
            Sums("Linux Mint", "easiest if you're coming from Windows", () => Newest("https://mirrors.edge.kernel.org/linuxmint/stable/", @"\d+(?:\.\d+)?", v => true) + "sha256sum.txt", @"linuxmint-.*cinnamon(?!.*edge).*\.iso"),
            Sums("Ubuntu Desktop", "most popular, long-term version", () => Ubuntu() + "SHA256SUMS", @"ubuntu-.*-desktop-amd64\.iso"),
            Sums("Ubuntu Server", "for servers, no desktop", () => Ubuntu() + "SHA256SUMS", @"ubuntu-.*-live-server-amd64\.iso"),
            Sums("Kubuntu", "Ubuntu with a Windows-like desktop", () => Flavour("kubuntu"), @"kubuntu-.*-desktop-amd64\.iso"),
            Sums("Lubuntu", "light, for old PCs", () => Flavour("lubuntu"), @"lubuntu-.*-desktop-amd64\.iso"),
            Fedora("Fedora Workstation", "newest features", "Workstation"),
            Fedora("Fedora KDE", "newest features, Windows-like desktop", "KDE"),
            new OsChoice { Name = "Pop!_OS", About = "good for gaming and laptops", Find = () => { var p = Json<Pop>("https://api.pop-os.org/builds/24.04/generic"); return Made(p.url, p.sha_sum); } },
            Sums("Debian", "very stable, small installer", () => "https://cdimage.debian.org/debian-cd/current/amd64/iso-cd/SHA256SUMS", @"debian-\d[\d.]*-amd64-netinst\.iso"),
            Sums("Debian Live", "try it without installing", () => "https://cdimage.debian.org/debian-cd/current-live/amd64/iso-hybrid/SHA256SUMS", @"debian-live-.*-gnome\.iso"),
            Sums("openSUSE Tumbleweed", "always up to date", () => "https://download.opensuse.org/tumbleweed/iso/openSUSE-Tumbleweed-DVD-x86_64-Current.iso.sha256", @"openSUSE-Tumbleweed-DVD-x86_64-.*\.iso"),
            Sums("Arch Linux", "for experts", () => "https://geo.mirror.pkgbuild.com/iso/latest/sha256sums.txt", @"archlinux-\d.*-x86_64\.iso"),
            Sums("Kali Linux", "security testing", () => "https://cdimage.kali.org/current/SHA256SUMS", @"kali-linux-[\d.]+\w*-installer-amd64\.iso"),
            Sums("AlmaLinux", "for servers, like Red Hat", () => "https://repo.almalinux.org/almalinux/10/isos/x86_64/CHECKSUM", @"AlmaLinux-10\.\d+-x86_64-minimal\.iso"),
            Sums("Rocky Linux", "for servers, like Red Hat", () => "https://download.rockylinux.org/pub/rocky/10/isos/x86_64/CHECKSUM", @"Rocky-10\.\d+-x86_64-minimal\.iso"),
            new OsChoice { Name = "Joyride OS", About = "your own system", Find = () => Joyride(Json<List<Post>>("https://api.github.com/repos/Goilath-Grouper/Sticktwin/releases?per_page=100")) },
            new OsChoice { Name = "Windows 11", About = "downloaded from Microsoft's page", Page = "https://www.microsoft.com/software-download/windows11" },
            new OsChoice { Name = "Windows 10", About = "for older PCs, no longer gets free security updates", Page = "https://www.microsoft.com/software-download/windows10ISO" },
        }.Concat(Mac.All).ToList();

        // ---- Joyride OS, posted beside StickTwin itself
        [DataContract] public class Post { [DataMember] public string tag_name; [DataMember] public bool draft; [DataMember] public List<Asset> assets; }
        [DataContract] public class Asset { [DataMember] public string name, digest, browser_download_url; [DataMember] public long size; }
        /// <summary>The newest Joyride that is all there: one ISO, or every numbered piece of it.</summary>
        public static OsFile Joyride(List<Post> posts)
        {
            string gap = null;
            foreach (var p in posts.Where(x => !x.draft && x.assets != null && Regex.IsMatch(x.tag_name ?? "", @"^joyride-\d+(\.\d+){1,3}$")).OrderByDescending(x => new Version(x.tag_name.Substring(8))))
            {
                string v = p.tag_name.Substring(8); Func<Asset, string, OsFile> made = (a, n) => { Uri u; string h = a.digest ?? ""; if (!Uri.TryCreate(a.browser_download_url, UriKind.Absolute, out u) || u.Scheme != "https" || u.Host != "github.com" || !Regex.IsMatch(h, "^sha256:[0-9a-fA-F]{64}$") || a.size <= 0) throw Changed(); return new OsFile { Url = a.browser_download_url, Name = n, Sha256 = h.Substring(7), Size = a.size }; };
                var iso = p.assets.FirstOrDefault(a => a.name != null && a.name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)); string name = "joyride-" + v + ".iso"; if (iso != null) return made(iso, name);
                var bits = p.assets.Select(a => new { a, m = Regex.Match(a.name ?? "", @"^joyride-part(\d{1,2})\.bin$") }).Where(x => x.m.Success).Select(x => new { x.a, n = int.Parse(x.m.Groups[1].Value) }).OrderBy(x => x.n).ToList(); if (bits.Count == 0) continue;
                int miss = Enumerable.Range(1, bits.Last().n).FirstOrDefault(i => bits.All(x => x.n != i)); if (miss > 0) { gap = gap ?? "Joyride OS " + v + " isn't all there yet: joyride-part" + miss + ".bin is missing from its page on GitHub. Upload it there and try again."; continue; }
                return new OsFile { Name = name, Url = bits[0].a.browser_download_url, Size = bits.Sum(x => x.a.size), Parts = bits.Select(x => made(x.a, name + ".part" + x.n)).ToList() };
            }
            throw new CloneException(gap ?? "Joyride OS hasn't been posted yet.");
        }
        static string Join(OsFile f, string folder, IProgress<Progress> progress, CancellationToken cancel)
        {
            string to = Path.Combine(folder, f.Name), made = to + ".joining"; if (File.Exists(to) && new FileInfo(to).Length == f.Size) { Log.Info("Already downloaded: " + to); return to; }
            var l = new List<string>(); foreach (var p in f.Parts) l.Add(Download(p, p.Size, folder, progress, cancel));
            var m = new Meter("Joining the pieces", progress); var b = new byte[1 << 20]; long done = 0; bool ok = false;
            try
            {
                using (var o = File.Create(made)) foreach (var x in l) using (var s = File.OpenRead(x)) { int n; while ((n = s.Read(b, 0, b.Length)) > 0) { cancel.ThrowIfCancellationRequested(); o.Write(b, 0, n); done += n; m.Report(done, f.Size); } }
                // the disc says how long it should be, so a missing last piece shows up here
                using (var s = File.OpenRead(made)) { s.Position = 32768; if (s.Read(b, 0, 2048) != 2048 || Encoding.ASCII.GetString(b, 1, 5) != "CD001" || BitConverter.ToUInt32(b, 80) * 2048L > s.Length) throw new CloneException("The pieces don't make a whole disc. One may be missing from the download page."); }
                File.Delete(to); File.Move(made, to); ok = true;
            }
            finally { if (!ok) try { File.Delete(made); } catch (IOException) { } }
            foreach (var x in l) try { File.Delete(x); } catch (IOException) { } return to;
        }

        static OsChoice Sums(string name, string about, Func<string> sums, string file) { return new OsChoice { Name = name, About = about, Find = () => { string u = sums(); return FromSums(Read(u), u, file); } }; }
        static OsChoice Fedora(string name, string about, string sub)
        {
            return new OsChoice { Name = name, About = about, Find = () =>
            {
                int n; var f = Json<List<Fed>>("https://fedoraproject.org/releases.json").Where(x => x.arch == "x86_64" && x.subvariant == sub && x.link != null && x.link.EndsWith(".iso") && int.TryParse(x.version, out n)).OrderBy(x => int.Parse(x.version)).LastOrDefault();
                if (f == null) throw Changed(); return Made(f.link, f.sha256);
            } };
        }
        static string Ubuntu() { return Newest("https://releases.ubuntu.com/", @"\d\d\.04(?:\.\d+)?", v => v.Major % 2 == 0); }
        static string Flavour(string f) { string v = Ubuntu().TrimEnd(new[] { '/' }); v = v.Substring(v.LastIndexOf('/') + 1); return "https://cdimage.ubuntu.com/" + f + "/releases/" + string.Join(".", v.Split(new[] { '.' }).Take(2).ToArray()) + "/release/SHA256SUMS"; }

        static CloneException Changed() { return new CloneException("The download site has changed, so StickTwin couldn't find the newest version. Download the ISO in your browser and use Restore to write it."); }

        /// <summary>The folder with the highest version number in a site's file list.</summary>
        static string Newest(string list, string folder, Func<Version, bool> ok) { return list + PickNewest(Read(list), folder, ok) + "/"; }
        public static string PickNewest(string html, string folder, Func<Version, bool> ok)
        {
            var v = Regex.Matches(html, "href=\"(?:[^\"]*/)?(" + folder + ")/\"").Cast<Match>().Select(m => m.Groups[1].Value).Distinct().Select(s => new { s, v = new Version(s.Contains(".") ? s : s + ".0") }).Where(x => ok(x.v)).OrderBy(x => x.v).LastOrDefault();
            if (v == null) throw Changed(); return v.s;
        }
        public static OsFile FromSums(string text, string url, string file)
        {
            var hits = new List<OsFile>();
            foreach (Match m in Regex.Matches(text, @"^\s*(?:([0-9a-fA-F]{64})\s+\*?(?:\./)?(\S+)|SHA256 \((\S+)\) = ([0-9a-fA-F]{64}))\s*$", RegexOptions.Multiline))
            {
                string n = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value, h = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[4].Value;
                if (Regex.IsMatch(n, "^" + file + "$", RegexOptions.IgnoreCase)) hits.Add(Made(url.Substring(0, url.LastIndexOf('/') + 1) + n, h));
            }
            if (hits.Count == 0) throw Changed();
            return hits.OrderBy(h => h.Name, StringComparer.Ordinal).Last();
        }
        static OsFile Made(string url, string sha)
        {
            Uri u; if (!Uri.TryCreate(url, UriKind.Absolute, out u) || u.Scheme != "https" || !Regex.IsMatch(sha ?? "", "^[0-9a-fA-F]{64}$")) throw Changed();
            string n = Path.GetFileName(u.AbsolutePath); if (!Regex.IsMatch(n, @"^[\w.+-]+\.iso$")) throw Changed();
            return new OsFile { Url = url, Name = n, Sha256 = sha };
        }

        /// <summary>A Windows ISO already in the folder, newest first, or null.</summary>
        public static string FindWindows(string folder, string os)
        {
            string tag = os.Replace("Windows ", "Win"); try { return new DirectoryInfo(folder).GetFiles("*.iso").Where(f => f.Name.StartsWith(tag, StringComparison.OrdinalIgnoreCase) && f.Length > 1L << 30).OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.FullName).FirstOrDefault(); } catch (IOException) { return null; }
        }
        /// <summary>Waits for the browser (or Microsoft's own tool) to finish saving a new ISO in the folder.</summary>
        public static string WaitForIso(string folder, HashSet<string> before, IProgress<Progress> progress, CancellationToken cancel, long atLeast = 1L << 30, int pause = 2000)
        {
            progress.Report(new Progress { Phase = "Waiting for your download to finish in " + Path.GetFileName(folder.TrimEnd(new[] { '\\', '/' })) }); string last = null; long size = -1; int same = 0;
            while (true)
            {
                if (cancel.WaitHandle.WaitOne(pause)) cancel.ThrowIfCancellationRequested();
                var f = new DirectoryInfo(folder).GetFiles("*.iso").Where(x => !before.Contains(x.FullName + "|" + x.Length) && x.Length >= atLeast).OrderByDescending(x => x.LastWriteTimeUtc).FirstOrDefault();
                if (f == null) { last = null; continue; }
                same = f.FullName == last && f.Length == size ? same + 1 : 0; last = f.FullName; size = f.Length; if (same < 2) continue;
                try { using (new FileStream(last, FileMode.Open, FileAccess.Read, FileShare.Read)) { Log.Info("Found download " + last + ", " + size); return last; } } catch (IOException) { same = 0; }     // still being written
            }
        }
        public static HashSet<string> IsosIn(string folder) { Directory.CreateDirectory(folder); return new HashSet<string>(new DirectoryInfo(folder).GetFiles("*.iso").Select(x => x.FullName + "|" + x.Length)); }

        // ---- web
        static HttpWebRequest Ask(string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var r = (HttpWebRequest)WebRequest.Create(url); r.UserAgent = "StickTwin/" + Updater.Current; r.Timeout = 30000; r.ReadWriteTimeout = 60000; return r;
        }
        static void Tell(HttpWebRequest q, OsFile f) { if (f.Cookie != null) { q.Headers["Cookie"] = f.Cookie; q.UserAgent = "InternetRecovery/1.0"; } }
        static bool Right(OsFile f, string file, IProgress<Progress> progress, CancellationToken cancel) { return f.Check != null ? f.Check(file, progress, cancel) : Hash(file, progress, cancel).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase); }
        static string Read(string url)
        {
            try { using (var r = Ask(url).GetResponse()) using (var s = new StreamReader(r.GetResponseStream(), Encoding.UTF8)) { string t = s.ReadToEnd(); Log.Info("Read " + url + ", " + t.Length + " characters"); return t; } }
            catch (WebException e) { Log.Error("Couldn't read " + url, e); throw new CloneException("Couldn't reach the download site. Check your internet connection and try again.", e); }
        }
        public static byte[] Bytes(string url, int most, CancellationToken cancel)
        {
            try
            {
                var q = Ask(url); using (cancel.Register(q.Abort)) using (var r = q.GetResponse()) using (var s = r.GetResponseStream()) using (var o = new MemoryStream())
                { var b = new byte[1 << 16]; int n; while ((n = s.Read(b, 0, b.Length)) > 0) { cancel.ThrowIfCancellationRequested(); o.Write(b, 0, n); if (o.Length > most) throw new CloneException("The download is bigger than expected, so it wasn't used."); } Log.Info("Downloaded " + url + ", " + o.Length + " bytes"); return o.ToArray(); }
            }
            catch (WebException e) { cancel.ThrowIfCancellationRequested(); Log.Error("Couldn't download " + url, e); throw new CloneException("Couldn't download the boot menu. Check your internet connection and try again. Nothing was erased.", e); }
        }
        static T Json<T>(string url)
        {
            try { using (var s = new MemoryStream(Encoding.UTF8.GetBytes(Read(url)))) return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(s); }
            catch (SerializationException e) { Log.Error("Unexpected answer from " + url, e); throw Changed(); }
        }
        public static long SizeOf(OsFile f)
        {
            if (f.Size > 0) return f.Size;
            try { var q = Ask(f.Url); Tell(q, f); q.AddRange(0, 0); using (var r = (HttpWebResponse)q.GetResponse()) { string c = r.Headers["Content-Range"]; long n; if (c != null && long.TryParse(c.Substring(c.LastIndexOf('/') + 1), out n)) return n; q.Abort(); return r.ContentLength; } }
            catch (WebException e) { Log.Error("Couldn't reach " + f.Url, e); throw new CloneException("The download isn't available right now. Try again later.", e); }
        }

        static string Hash(string file, IProgress<Progress> progress, CancellationToken cancel)
        {
            var m = new Meter("Checking the download", progress); var b = new byte[1 << 20]; long done = 0;
            using (var sha = new SHA256CryptoServiceProvider()) using (var f = File.OpenRead(file))
            {
                int n; while ((n = f.Read(b, 0, b.Length)) > 0) { cancel.ThrowIfCancellationRequested(); sha.TransformBlock(b, 0, n, null, 0); done += n; m.Report(done, f.Length); }
                sha.TransformFinalBlock(b, 0, 0); return BitConverter.ToString(sha.Hash).Replace("-", "");
            }
        }

        /// <summary>Downloads into a folder. Picks up where a stopped download left off, and only keeps a file whose fingerprint matches the official one.</summary>
        public static string Download(OsFile f, long size, string folder, IProgress<Progress> progress, CancellationToken cancel, int pause = 3000)
        {
            Directory.CreateDirectory(folder); if (f.Parts != null) return Join(f, folder, progress, cancel); string to = Path.Combine(folder, f.Name), part = to + ".partial";
            if (File.Exists(to)) { if (Right(f, to, progress, cancel)) { Log.Info("Already downloaded: " + to); return to; } File.Delete(to); }
            long have = File.Exists(part) ? new FileInfo(part).Length : 0; if (size > 0 && have > size) { File.Delete(part); have = 0; }
            string root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (size > 0 && !root.StartsWith(@"\\")) try { long free = new DriveInfo(root).AvailableFreeSpace; if (free < size - have + (100 << 20)) throw new CloneException("Not enough room for the download. It needs " + Text.Size(size - have) + " and " + root + " has " + Text.Size(free) + " free."); } catch (ArgumentException) { }
            var m = new Meter("Downloading " + (f.Label != null ? f.Label : f.Name == "ffmpeg.zip" ? "the video tool (only once)" : f.Name.StartsWith("7z") ? "the zip tool (only once)" : f.Name), progress); int fails = 0; Log.Info("Downloading " + f.Url + ", " + size + " bytes, " + have + " already here");
            while (size <= 0 || have < size)
            {
                cancel.ThrowIfCancellationRequested(); long before = have;
                try
                {
                    var q = Ask(f.Url); Tell(q, f); if (have > 0) q.AddRange(have);
                    using (cancel.Register(q.Abort)) using (var r = (HttpWebResponse)q.GetResponse()) using (var s = r.GetResponseStream())
                    {
                        if (have > 0 && r.StatusCode != HttpStatusCode.PartialContent) have = 0;
                        using (var o = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write))
                        {
                            var b = new byte[1 << 17]; int n; while ((n = s.Read(b, 0, b.Length)) > 0) { cancel.ThrowIfCancellationRequested(); o.Write(b, 0, n); have += n; m.Report(have, Math.Max(size, have)); }
                        }
                    }
                    if (size <= 0) break; if (have < size) throw new IOException("The connection closed early.");
                }
                catch (Exception e)
                {
                    cancel.ThrowIfCancellationRequested(); if (!(e is WebException) && !(e is IOException)) throw;
                    if (e is IOException && (e.HResult & 0xFFFF) == 112) throw new CloneException("The drive filled up during the download.");
                    have = File.Exists(part) ? new FileInfo(part).Length : 0; Log.Error("Download interrupted at " + have, e);
                    fails = have > before ? 1 : fails + 1; if (fails > 5) throw new CloneException("The download kept stopping. What's already downloaded was kept, so try again to carry on.", e);
                    if (cancel.WaitHandle.WaitOne(pause)) cancel.ThrowIfCancellationRequested();
                }
            }
            if (!Right(f, part, progress, cancel)) { File.Delete(part); throw new CloneException("The download doesn't match the official fingerprint, so it was deleted. Nothing was written. Try again."); }
            File.Move(part, to); return to;
        }
    }
}
