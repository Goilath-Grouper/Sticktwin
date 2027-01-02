// Drive health tests, the speed test, and the copy job that ties the engine to real drives.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace StickTwin
{
    public enum Mode { Clone, Save, Write }

    public class JobSpec
    {
        public Mode Mode; public UsbDrive From; public List<UsbDrive> To = new List<UsbDrive>();
        public string File, Password; public bool Compress, Changes; public long Fresh, Same; public CloneOptions Options = new CloneOptions();
    }

    public static class Job
    {
        public static CloneResult Run(IDriveProvider p, JobSpec j, IProgress<Progress> progress, CancellationToken cancel)
        {
            bool inUse = false; CloneResult r; var q = j.Options;
            Log.Info("Job: " + j.Mode + "\n  from: " + (j.From == null ? j.File : "disk " + j.From.Number + " " + j.From) + "\n  to: " + (j.Mode == Mode.Save ? j.File : string.Join("; ", j.To.Select(d => "disk " + d.Number + " " + d).ToArray()))
                + "\n  used space only: " + q.UsedOnly + ", stretch: " + q.Grow + ", check: " + q.Verify + ", smaller file: " + j.Compress + ", locked: " + (j.Password != null));
            if (j.Mode == Mode.Save)
            {
                if (!j.Changes && !j.Compress && j.Password == null && !j.Options.UsedOnly) CheckRoom(j.File, j.From.Size);
                using (var src = p.OpenSource(j.From, out inUse))
                using (ITarget dst = j.Changes ? new SetTarget(j.File) : (ITarget)new ImageTarget(j.File, j.Compress, j.Password))
                {
                    r = Cloner.Run(src, SourceInfo.Look(src, true, j.Options.UsedOnly), dst, j.Options, progress, cancel); var set = dst as SetTarget;
                    if (set != null) { set.Keep(); j.Fresh = set.Fresh; j.Same = set.Same; Log.Info("Saved " + set.Fresh + " new bytes, " + set.Same + " were already saved"); } else ((ImageTarget)dst).Keep();
                    // While the USB is still open, note which files are on it, so they can be searched for later. Locked backups keep theirs to themselves.
                    if (j.Password == null && r.Dests[0].Error == null) try { if (progress != null) progress.Report(new Progress { Phase = "Noting the file names" }); FileLists.Save(j.File, FileLists.Walk(src, cancel)); } catch (OperationCanceledException) { } catch (Exception e) { Log.Error("The file names couldn't be noted", e); }
                    r.InUse = inUse; return r;
                }
            }
            ISource from; SourceInfo info;
            if (j.Mode == Mode.Clone)
            {
                from = p.OpenSource(j.From, out inUse);
                try { info = SourceInfo.Look(from, true, j.Options.UsedOnly); } catch { from.Dispose(); throw; }
            }
            else
            {
                var kind = ImageFile.KindOf(j.File); bool raw = kind == ImageKind.Raw || kind == ImageKind.Set; int ss = j.To[0].SectorSize;
                long len = ImageFile.Measure(j.File, j.Password, progress, cancel);
                if (!raw) using (var look = ImageFile.Open(j.File, j.Password, len, ss)) info = SourceInfo.Look(look, false, false);
                else info = null;
                from = ImageFile.Open(j.File, j.Password, len, ss);
                try { info = info ?? SourceInfo.Look(from, true, j.Options.UsedOnly); } catch { from.Dispose(); throw; }
            }
            var dests = new List<Dest>();
            using (from)
            {
                try
                {
                    foreach (var d in j.To)
                    {
                        var x = new Dest(); x.Result.Name = d.ToString(); dests.Add(x);
                        try
                        {
                            if (d.SectorSize != from.SectorSize) throw new CloneException("It uses a different sector size, so a direct copy wouldn't work. Nothing was erased on it.");
                            x.Target = p.OpenTarget(d);
                        }
                        catch (CloneException e) { x.Result.Error = e.Message; Log.Error("Couldn't open the target " + d, e); }
                    }
                    r = Cloner.Run(from, info, dests, j.Options, progress, cancel); r.InUse = inUse;
                }
                finally { foreach (var x in dests) if (x.Target != null) x.Target.Dispose(); }
            }
            for (int i = 0; i < dests.Count; i++)
            {
                var x = dests[i];
                if (x.Result.Error != null || !x.Result.Grown || x.Plan.Grow.Kind != "NTFS") continue;
                try { p.StretchNtfs(j.To[i]); }
                catch (Exception e) { Log.Error("Stretching NTFS failed", e); x.Result.Grown = false; x.Result.GrowNote = "Windows couldn't stretch it yet. The copy itself is fine."; }
            }
            return r;
        }

        static void CheckRoom(string file, long size)
        {
            string root = Path.GetPathRoot(Path.GetFullPath(file)); if (root.StartsWith(@"\\")) return;
            DriveInfo d;
            try { d = new DriveInfo(root); if (!d.IsReady) return; } catch (ArgumentException) { return; }
            if (d.DriveFormat == "FAT32" && size > 4294967295L) throw new CloneException("The drive you're saving to is formatted as FAT32, which can't hold files over 4 GB. Pick another drive.");
            if (d.AvailableFreeSpace < size) throw new CloneException("Not enough room for the image. It needs " + Text.Size(size) + " and " + root + " has " + Text.Size(d.AvailableFreeSpace) + " free. Try the smaller-file option or another drive.");
        }
    }

    public enum HealthMode { Read, Quick, Full }

    public class HealthResult { public long Tested, Bad; public long RealSize; public bool Fake; public bool Passed { get { return Bad == 0; } } }

    /// <summary>Writes a different pattern to every spot and reads it all back, which is the only sure way to unmask a fake size.</summary>
    public static class HealthTest
    {
        const int Unit = 1 << 20;

        static void Pattern(byte[] b, ulong[] w, long off, ulong key)
        {
            for (int s = 0; s < b.Length / 512; s++)
            {
                ulong at = (ulong)(off + s * 512L), x = (at + 1) * 0x9E3779B97F4A7C15UL ^ key; int o = s * 64;
                for (int i = 0; i < 64; i++) { x ^= x << 13; x ^= x >> 7; x ^= x << 17; w[o + i] = x; }
            }
            Buffer.BlockCopy(w, 0, b, 0, b.Length);
        }

        public static HealthResult Read(ISource s, IProgress<Progress> progress, CancellationToken cancel)
        {
            var m = new Meter("Reading every spot", progress); var b = new byte[Cloner.Chunk]; var r = new HealthResult { RealSize = s.Length };
            for (long o = 0; o < s.Length; o += b.Length)
            {
                cancel.ThrowIfCancellationRequested();
                int n = (int)Math.Min(b.Length, s.Length - o); s.Read(o, b, n); r.Tested += n; m.Report(o + n, s.Length);
            }
            r.Bad = s.BadSectors * s.SectorSize; return r;
        }

        /// <summary>Quick mode samples evenly spaced spots plus one solid stretch at the start. Fake sticks either drop what
        /// doesn't fit or loop it back over the beginning, and that mix catches both.</summary>
        static List<long> Spots(long units, bool full)
        {
            if (full || units <= 1024) return Enumerable.Range(0, (int)units).Select(i => (long)i).ToList();
            long step = Step(units, full);
            var l = new SortedSet<long>(Enumerable.Range(0, 256).Select(i => (long)i)); for (long u = 0; u < units; u += step) l.Add(u);
            l.Add(units - 1); return l.ToList();
        }
        static long Step(long units, bool full) { long s = 1; while (!full && units / s > 1024) s *= 2; return s; }
        static long Gcd(long a, long b) { while (b != 0) { long t = a % b; a = b; b = t; } return a; }

        public static HealthResult Write(ITarget t, bool full, IProgress<Progress> progress, CancellationToken cancel)
        {
            long units = t.Capacity / Unit; ulong key = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0) | 1;
            var spots = Spots(units, full); int count = spots.Count, failed = 0;
            var b = new byte[Unit]; var w = new ulong[Unit / 8]; var owner = new Dictionary<ulong, long>();
            var m = new Meter("Writing test data", progress);
            for (int i = 0; i < count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                Pattern(b, w, spots[i] * Unit, key); owner[w[0]] = spots[i];
                try { t.Write(spots[i] * Unit, b, 0, Unit); failed = 0; }
                catch (CloneException) { if (i < 20) throw; if (++failed > 20) { count = i + 1; break; } }
                m.Report(i + 1, count);
            }
            var got = new byte[Unit]; long good = 0, loop = 0, even = 0, evenGood = 0, step = Step(units, full); m = new Meter("Reading it back", progress);
            using (var s = t.OpenForVerify(t.Capacity))
                for (int i = 0; i < count; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    Pattern(b, w, spots[i] * Unit, key);
                    try
                    {
                        s.Read(spots[i] * Unit, got, Unit);
                        for (int k = 0; k < Unit; k += 512) { bool same = true; for (int q = k; q < k + 512; q += 8) if (BitConverter.ToInt64(got, q) != BitConverter.ToInt64(b, q)) { same = false; break; } if (same) { good += 512; if (spots[i] % step == 0) evenGood += 512; } }
                        long from; if (owner.TryGetValue(BitConverter.ToUInt64(got, 0), out from) && from != spots[i]) loop = Gcd(Math.Abs(from - spots[i]), loop);
                    }
                    catch (CloneException) { if (i < 3) throw; }
                    m.Report(i + 1, count);
                }
            long asked = (long)spots.Count * Unit; even = spots.Count(x => x % step == 0) * (long)Unit;
            var r = new HealthResult { Tested = (long)count * Unit, Bad = asked - good };
            r.Fake = loop > 0 || r.Bad > asked / 20;         // a few bad spots is wear; a big missing share is a false size
            r.RealSize = loop > 0 ? loop * Unit : (long)((double)evenGood / even * t.Capacity);
            Put.Zeros(t, 0, Unit); Put.Zeros(t, (units - 1) * Unit, Unit);
            return r;
        }
    }

    public class SpeedResult
    {
        public double Read, Write, SmallRead, SmallWrite;       // bytes per second
        public static string Rate(double b) { return b >= 1e6 ? (b / 1e6).ToString(b >= 1e8 ? "0" : "0.0") + " MB/s" : (b / 1e3).ToString("0") + " KB/s"; }
        public string Verdict()
        {
            string s = Read < 5e6 ? "Very slow." : Read < 48e6 ? "USB 2.0 speed. If the stick is USB 3, try a blue or USB-C port." : Read < 200e6 ? "Normal USB 3 stick." : Read < 600e6 ? "Fast USB 3 drive." : "Very fast, like an external SSD.";
            if (Write < 10e6) s += " Writing is slow, so big copies will take a while."; if (SmallWrite < 2e5) s += " It's poor with lots of small files.";
            return s;
        }
    }

    public static class SpeedTest
    {
        /// <summary>Uses one temporary file and bypasses Windows' cache, so files already on the drive aren't touched.</summary>
        public static SpeedResult Run(string folder, long free, IProgress<Progress> progress, CancellationToken cancel, double seconds = 4)
        {
            const int Big = 1 << 20, Small = 4096;
            long size = Math.Min(256L << 20, free / 2 / Big * Big);
            if (size < 16L << 20) throw new CloneException("There isn't enough free space on this drive for a speed test. It needs at least 32 MB.");
            string file = Path.Combine(folder, "sticktwin-speed-test.tmp"); var r = new SpeedResult();
            var b = new byte[Big]; var rnd = new Random(); rnd.NextBytes(b);
            var meter = new Meter("Testing speed", progress); double total = 4 * seconds;
            Func<int, int, Func<long, long>, Action<long>, double> run = (stage, n, where, act) =>
            {
                long done = 0; var w = System.Diagnostics.Stopwatch.StartNew();
                for (long i = 0; ; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    long o = where(i); if (o < 0) break;
                    act(o); done += n;
                    double t = Math.Min(w.Elapsed.TotalSeconds, seconds); meter.Report((long)((stage * seconds + t) * 1000), (long)(total * 1000));
                    if (w.Elapsed.TotalSeconds >= seconds) break;
                }
                return done / Math.Max(w.Elapsed.TotalSeconds, 0.001);
            };
            try
            {
                File.Create(file).Dispose(); long written = 0;
                using (var d = new RawDisk(file, size, 4096, true, null))
                {
                    r.Write = run(0, Big, i => i * Big < size ? i * Big : -1, o => { d.Write(o, b, 0, Big); written = o + Big; });
                    r.Read = run(1, Big, i => i * Big < written ? i * Big : -1, o => d.Read(o, b, Big));
                    r.SmallWrite = run(2, Small, i => (long)(rnd.NextDouble() * (written / Small)) * Small, o => d.Write(o, b, 0, Small));
                    r.SmallRead = run(3, Small, i => (long)(rnd.NextDouble() * (written / Small)) * Small, o => d.Read(o, b, Small));
                }
            }
            catch (UnauthorizedAccessException) { throw new CloneException("Windows wouldn't let StickTwin write to this drive. It may be write-protected."); }
            finally { try { File.Delete(file); } catch (Exception) { } }
            return r;
        }
    }
}
