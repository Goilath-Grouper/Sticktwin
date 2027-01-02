// macOS recovery USBs for Intel Macs. Apple only offers its full installer to Macs, but its recovery system can be downloaded by anyone:
// the same one a Mac fetches by itself over the internet. Started from a USB, it reinstalls macOS with files straight from Apple.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace StickTwin
{
    public static class Mac
    {
        /// <summary>A Mac model that Apple's server answers with this version.</summary>
        static OsChoice V(string name, string macs, string board, string number = "00000000000000000", bool latest = false)
        {
            var o = new OsChoice { Name = "macOS " + name, About = "Intel Macs only, " + macs, Mac = true }; o.Find = () => Ask(o.Name, board, number, latest); return o;
        }
        public static readonly OsChoice[] All =
        {
            V("Tahoe 26", "a few from 2019 and 2020", "Mac-CFF7D910A743CAAF", latest: true), V("Sequoia 15", "about 2018 to 2020", "Mac-7BA5B2D9E42DDD94"), V("Sonoma 14", "about 2018 to 2020", "Mac-827FAC58A8FDFA22"), V("Ventura 13", "about 2017 to 2020", "Mac-B4831CEBD52A0C4C"), V("Monterey 12", "about 2015 to 2020", "Mac-E43C1C25D4880AD6"),
            V("Big Sur 11", "about 2013 to 2020", "Mac-2BD1B31983FE1663"), V("Catalina 10.15", "about 2012 to 2020", "Mac-00BE6ED71E35EB86"), V("Mojave 10.14", "about 2012 to 2019", "Mac-7BA5B2DFE22DDD8C", "00000000000KXPG00"), V("High Sierra 10.13", "about 2010 to 2017", "Mac-7BA5B2D9E42DDD94", "00000000000J80300"),
        };
        public const string HowTo = "Hold Option while the Mac starts, pick the USB, then choose Reinstall macOS. It needs internet. Macs with a T2 chip (2018 to 2020) must first allow external media in Startup Security Utility.";

        // ---- asking Apple, the way a Mac does
        static string Hex(int n) { var b = new byte[n / 2]; using (var r = new RNGCryptoServiceProvider()) r.GetBytes(b); return BitConverter.ToString(b).Replace("-", ""); }
        static HttpWebRequest Web(string url, string cookie) { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; var q = (HttpWebRequest)WebRequest.Create(url); q.UserAgent = "InternetRecovery/1.0"; q.KeepAlive = false; q.Timeout = q.ReadWriteTimeout = 30000; if (cookie != null) q.Headers["Cookie"] = cookie; return q; }
        static OsFile Ask(string os, string board, string number, bool latest)
        {
            const string site = "http://osrecovery.apple.com/"; string text, session;
            try
            {
                using (var r = Web(site, null).GetResponse()) session = (r.Headers["Set-Cookie"] ?? "").Split(new[] { ';' })[0].Trim(); if (!session.StartsWith("session=")) throw new CloneException("Apple's recovery server answered in a way StickTwin doesn't know.");
                var q = Web(site + "InstallationPayload/RecoveryImage", session); q.Method = "POST"; q.ContentType = "text/plain"; q.ServicePoint.Expect100Continue = false; var b = Encoding.ASCII.GetBytes("cid=" + Hex(16) + "\nsn=" + number + "\nbid=" + board + "\nk=" + Hex(64) + "\nfg=" + Hex(64) + "\nos=" + (latest ? "latest" : "default")); using (var s = q.GetRequestStream()) s.Write(b, 0, b.Length);
                using (var r = q.GetResponse()) using (var s = new StreamReader(r.GetResponseStream(), Encoding.UTF8)) text = s.ReadToEnd();
            }
            catch (WebException e) { Log.Error("Apple's recovery server", e); throw new CloneException("Apple's recovery server couldn't be reached. Check your internet connection and try again.", e); }
            return Read(os, text);
        }
        /// <summary>Apple's answer is lines such as "AU: address". Only addresses at Apple are accepted.</summary>
        public static OsFile Read(string os, string text)
        {
            var v = new Dictionary<string, string>(); foreach (var l in text.Split(new[] { '\n' })) { int i = l.IndexOf(": "); if (i > 0) v[l.Substring(0, i).Trim()] = l.Substring(i + 2).Trim(); } string image, token, list, pass, id;
            if (!v.TryGetValue("AU", out image) || !v.TryGetValue("AT", out token) || !v.TryGetValue("CU", out list) || !v.TryGetValue("CT", out pass) || new[] { image, list }.Any(u => { Uri x; return !Uri.TryCreate(u, UriKind.Absolute, out x) || x.Scheme != "http" && x.Scheme != "https" || !x.Host.EndsWith(".apple.com"); })) throw new CloneException("Apple's recovery server answered in a way StickTwin doesn't know.");
            v.TryGetValue("AP", out id); Log.Info(os + " is Apple's product " + id);
            return new OsFile { Url = image, Name = os + " recovery.dmg", Cookie = "AssetToken=" + token, Check = (f, pr, c) => Verify(f, Fetch(list, "AssetToken=" + pass), pr, c) };
        }
        static byte[] Fetch(string url, string cookie)
        {
            try { using (var r = Web(url, cookie).GetResponse()) using (var s = r.GetResponseStream()) { var m = new MemoryStream(); var b = new byte[65536]; int n; while ((n = s.Read(b, 0, b.Length)) > 0) { m.Write(b, 0, n); if (m.Length > 8 << 20) break; } return m.ToArray(); } }
            catch (WebException e) { throw new CloneException("Apple's list of fingerprints couldn't be downloaded, so the file can't be checked. Try again.", e); }
        }

        // ---- Apple signs a list of fingerprints, one for every 10 MB or so
        const string Key = "C3E748CAD9CD384329E10E25A91E43E1A762FF529ADE578C935BDDF9B13F2179D4855E6FC89E9E29CA12517D17DFA1EDCE0BEBF0EA7B461FFE61D94E2BDF72C196F89ACD3536B644064014DAE25A15DB6BB0852ECBD120916318D1CCDEA3C84C92ED743FC176D0BACA920D3FCF3158AFF731F88CE0623182A8ED67E650515F75745909F07D415F55FC15A35654D118C55A462D37A3ACDA08612F3F3F6571761EFCCBCC299AEE99B3A4FD6212CCFFF5EF37A2C334E871191F7E1C31960E010A54E86FA3F62E6D6905E1CD57732410A3EB0C6B4DEFDABE9F59BF1618758C751CD56CEF851D1C0EAA1C558E37AC108DA9089863D20E2E7E4BF475EC66FE6B3EFDCF";
        /// <summary>The pieces named in the list, once its signature has been proven to be Apple's.</summary>
        public static List<KeyValuePair<int, byte[]>> Pieces(byte[] l, string key = Key)
        {
            var bad = new CloneException("Apple's list of fingerprints isn't signed properly, so the download wasn't used.");
            if (l.Length < 36 || Encoding.ASCII.GetString(l, 0, 4) != "CNKL" || BitConverter.ToInt32(l, 4) != 36 || l[8] != 1 || l[9] != 1 || l[10] != 1) throw bad;
            long n = BitConverter.ToInt64(l, 12), at = BitConverter.ToInt64(l, 20), sig = BitConverter.ToInt64(l, 28); if (n < 1 || n > 200000 || at != 36 || sig != 36 + n * 36 || l.Length != sig + 256) throw bad;
            var mod = new byte[256]; for (int i = 0; i < 256; i++) mod[i] = Convert.ToByte(key.Substring(i * 2, 2), 16); var s = new byte[256]; Array.Copy(l, sig, s, 0, 256); Array.Reverse(s);
            using (var rsa = new RSACryptoServiceProvider()) using (var sha = new SHA256CryptoServiceProvider()) { rsa.PersistKeyInCsp = false; rsa.ImportParameters(new RSAParameters { Modulus = mod, Exponent = new byte[] { 1, 0, 1 } }); if (!rsa.VerifyHash(sha.ComputeHash(l, 0, (int)sig), CryptoConfig.MapNameToOID("SHA256"), s)) throw bad; }
            var o = new List<KeyValuePair<int, byte[]>>(); for (int i = 0; i < n; i++) { var h = new byte[32]; Array.Copy(l, 40 + i * 36, h, 0, 32); o.Add(new KeyValuePair<int, byte[]>(BitConverter.ToInt32(l, 36 + i * 36), h)); } return o;
        }
        static bool Verify(string file, byte[] list, IProgress<Progress> pr, CancellationToken c)
        {
            var p = Pieces(list); var m = new Meter("Checking Apple's signature", pr); long done = 0;
            using (var f = File.OpenRead(file)) using (var sha = new SHA256CryptoServiceProvider())
            {
                foreach (var x in p) { c.ThrowIfCancellationRequested(); if (x.Key <= 0 || x.Key > 256 << 20) return false; var b = new byte[x.Key]; int got = 0, n; while (got < b.Length && (n = f.Read(b, got, b.Length - got)) > 0) got += n; if (got != b.Length || !sha.ComputeHash(b).SequenceEqual(x.Value)) return false; done += got; m.Report(done, f.Length); }
                return f.Position == f.Length;
            }
        }

        // ---- putting it on a stick
        /// <summary>Takes the one Mac partition out of Apple's disk image.</summary>
        public static string Unpack(string dmg, string folder, IProgress<Progress> pr, CancellationToken c)
        {
            string tool = Tool.Seven(pr, c), o, dir = Path.Combine(folder, "sticktwin-mac-" + Guid.NewGuid().ToString("N").Substring(0, 8)); pr.Report(new Progress { Phase = "Unpacking Apple's file" }); Directory.CreateDirectory(dir); bool ok = false;
            try
            {
                if (Exec.Run(tool, "x -y -tdmg -o" + Exec.Q(dir) + " " + Exec.Q(dmg), null, null, c, out o) != 0) throw new CloneException("Apple's file couldn't be unpacked. Check that there's enough free space and try again.");
                var f = new DirectoryInfo(dir).GetFiles("*", SearchOption.AllDirectories).OrderByDescending(x => x.Length).FirstOrDefault(); if (f == null || Kind(f.FullName) == null) throw new CloneException("Apple's file isn't laid out the way StickTwin expects, so nothing was written."); ok = true; return f.FullName;
            }
            finally { if (!ok) try { Directory.Delete(dir, true); } catch (Exception) { } }
        }
        /// <summary>The partition type that goes with what's inside, or null when it isn't a Mac file system.</summary>
        static string Kind(string f) { var b = new byte[2048]; using (var s = File.OpenRead(f)) if (s.Read(b, 0, 2048) != 2048) return null; if (b[1024] == 'H' && (b[1025] == '+' || b[1025] == 'X')) return "48465300-0000-11AA-AA11-00306543ECAC"; return Encoding.ASCII.GetString(b, 32, 4) == "NXSB" ? "7C3457EF-0000-11AA-AA11-00306543ECAC" : null; }

        public static void Write(ITarget t, string part, string name, bool verify, IProgress<Progress> pr, CancellationToken c)
        {
            int ss = t.SectorSize; long size = new FileInfo(part).Length, start = 1 << 20, sectors = t.Capacity / ss, want = (size + ss - 1) / ss; if (start + size + (2 << 20) > t.Capacity) throw new CloneException("This USB is too small. It needs at least " + Text.Size(start + size + (2 << 20)) + "."); string kind = Kind(part); if (kind == null) throw new CloneException("That isn't a macOS recovery partition.");
            Put.Zeros(t, 0, start); Put.Zeros(t, (sectors - (1 << 20) / ss) * ss, 1 << 20); var b = new byte[Cloner.Chunk]; var m = new Meter("Writing " + name, pr);
            using (var f = File.OpenRead(part)) using (var sha = new SHA256CryptoServiceProvider())
            {
                for (long o = 0; o < size; ) { c.ThrowIfCancellationRequested(); int n = Fill(f, b); int k = (n + ss - 1) / ss * ss; Array.Clear(b, n, k - n); t.Write(start + o, b, 0, k); sha.TransformBlock(b, 0, k, null, 0); o += n; m.Report(o, size); }
                sha.TransformFinalBlock(b, 0, 0);
                // the partition table goes on last, so a half-written stick never looks finished
                var e = new byte[16384]; new Guid(kind).ToByteArray().CopyTo(e, 0); Guid.NewGuid().ToByteArray().CopyTo(e, 16); Put.I64(e, 32, start / ss); Put.I64(e, 40, start / ss + want - 1); Encoding.Unicode.GetBytes("macOS Recovery").CopyTo(e, 56); int es = 16384 / ss; var id = Guid.NewGuid().ToByteArray();
                Func<long, long, long, byte[]> head = (me, other, table) => { var h = new byte[ss]; Encoding.ASCII.GetBytes("EFI PART").CopyTo(h, 0); Put.U32(h, 8, 0x10000); Put.U32(h, 12, 92); Put.I64(h, 24, me); Put.I64(h, 32, other); Put.I64(h, 40, 2 + es); Put.I64(h, 48, sectors - es - 2); id.CopyTo(h, 56); Put.I64(h, 72, table); Put.U32(h, 80, 128); Put.U32(h, 84, 128); Put.U32(h, 88, Gpt.Crc32(e, 0, e.Length)); Put.U32(h, 16, Gpt.Crc32(h, 0, 92)); return h; };
                t.Write((sectors - 1 - es) * ss, e, 0, e.Length); t.Write((sectors - 1) * ss, head(sectors - 1, 1, sectors - 1 - es), 0, ss); t.Write(2 * ss, e, 0, e.Length); t.Write(ss, head(1, sectors - 1, 2), 0, ss);
                var z = new byte[ss]; int q = 446; z[q + 1] = 0; z[q + 2] = 2; z[q + 4] = 0xEE; z[q + 5] = z[q + 6] = z[q + 7] = 0xFF; Put.U32(z, q + 8, 1); Put.U32(z, q + 12, Math.Min(sectors - 1, 0xFFFFFFFFL)); z[510] = 0x55; z[511] = 0xAA; t.Write(0, z, 0, ss); t.Finish();
                if (!verify) return; m = new Meter("Checking the USB", pr);
                using (var s = t.OpenForVerify(t.Capacity)) using (var again = new SHA256CryptoServiceProvider()) { for (long o = 0; o < want * ss; ) { c.ThrowIfCancellationRequested(); int n = (int)Math.Min(b.Length, want * ss - o); s.Read(start + o, b, n); again.TransformBlock(b, 0, n, null, 0); o += n; m.Report(o, want * ss); } again.TransformFinalBlock(b, 0, 0); if (!again.Hash.SequenceEqual(sha.Hash)) throw new CloneException("The USB doesn't match what was written. It may be failing, so run a health test."); }
            }
        }
        static int Fill(Stream s, byte[] b) { int got = 0, n; while (got < b.Length && (n = s.Read(b, got, b.Length - got)) > 0) got += n; return got; }
    }
}
